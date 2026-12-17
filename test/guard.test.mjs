import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';
import { defaults, assess } from '../src/quota.mjs';
import { runMonitor, sample } from '../src/monitor.mjs';
import { readJson, statePaths, writeJson } from '../src/storage.mjs';

const entry = fileURLToPath(new URL('../src/cli.mjs', import.meta.url));

function sandbox(t) {
  const home = mkdtempSync(join(tmpdir(), 'quota guard test '));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  return { home, paths: statePaths(home) };
}

function command(home, name, input, args = []) {
  return execFileSync(process.execPath, [entry, name, home, ...args], {
    encoding: 'utf8', input: input === undefined ? undefined : JSON.stringify(input),
  });
}

test('reads only account RPCs and recognizes a Pro weekly window in the primary slot', async t => {
  const { home, paths } = sandbox(t);
  const fake = join(home, 'fake-app-server.js');
  const reset = Math.floor(Date.now() / 1000) + 3600;
  writeFileSync(fake, `
    const { createInterface } = require('node:readline');
    const replies = [
      ['initialize', { userAgent: 'codex-test/1' }],
      ['initialized'],
      ['account/read', { account: { type: 'chatgpt', planType: 'pro', email: 'private@example.invalid' } }],
      ['account/rateLimits/read', { rateLimitsByLimitId: {
        codex: { primary: { usedPercent: 92, windowDurationMins: 10080, resetsAt: ${reset} } },
        'another-model': { primary: { usedPercent: 100, windowDurationMins: 300 } },
      } }],
    ];
    createInterface({ input: process.stdin }).on('line', line => {
      const message = JSON.parse(line);
      const [method, result] = replies.shift() ?? [];
      if (message.method !== method) process.exit(2);
      if (result) console.log(JSON.stringify({ id: message.id, result }));
    });
  `);
  const update = await sample(home, paths, { ...defaults, codexExecutable: fake });
  assert.equal(update.status.state, 'ok');
  assert.equal(update.status.plan, 'pro');
  assert.equal(update.decision.level, 'wrap-up');
  assert.equal(update.decision.limiting.minutes, 10080);
  assert.equal(update.decision.limiting.resetsAt, reset * 1000);
  assert.doesNotMatch(JSON.stringify(update), /private@example/);
  assert.equal(readJson(paths.status), null);
});

test('hook delivery is quiet at 25%, advises once at 8%, and keeps independent records at 0%', t => {
  const { home, paths } = sandbox(t);
  const now = Date.now();
  const window = { minutes: 300, remaining: 25, resetsAt: now + 60_000 };
  const status = { state: 'ok', sampledAt: now, validUntil: now + 60_000, accountKey: 'account',
    buckets: [{ id: 'codex', windows: [window] }] };
  const input = { hook_event_name: 'PostToolUse', session_id: 'session', turn_id: 'turn',
    cwd: home, tool_name: 'Bash', tool_response: { exit_code: 0, output: 'private output' } };
  writeJson(paths.status, status);
  assert.equal(command(home, 'hook', input), '');
  window.remaining = 8;
  writeJson(paths.status, status);
  assert.match(JSON.parse(command(home, 'hook', input)).hookSpecificOutput.additionalContext, /8%/);
  assert.equal(command(home, 'hook', input), '');
  assert.equal(command(home, 'hook', { ...input, hook_event_name: 'SubagentStart', agent_id: 'child' }), '');
  window.remaining = 0;
  writeJson(paths.status, status);
  assert.match(command(home, 'hook', { ...input, session_id: 'another' }), /0%/);
  assert.equal(command(home, 'hook', { ...input, hook_event_name: 'Interrupt' }), '');
  const recovery = command(home, 'recover', undefined, ['session']);
  assert.equal(JSON.parse(recovery).events.length, 5);
  assert.doesNotMatch(recovery, /another|private output/);
  assert.equal(assess(status, defaults, now + 60_001), null);
  assert.equal(assess({ ...status, validUntil: now + 120_000 }, defaults, now + 60_001), null);
  assert.equal(command(home, 'hook', null), '');
});

test('hook installation is idempotent and uninstall preserves other hooks', t => {
  const { home } = sandbox(t);
  const file = join(home, 'hooks.json');
  const original = { description: 'existing hooks', hooks: { Stop: [{ hooks: [{ type: 'command', command: 'existing' }] }] } };
  writeJson(file, original);
  command(home, 'install-hooks');
  const installed = readJson(file);
  assert.equal(installed.hooks.Stop.length, 2);
  assert.match(installed.hooks.Stop[1].hooks[0].commandWindows, /^& /);
  if (process.platform === 'win32') {
    const hook = installed.hooks.Stop[1].hooks[0].commandWindows;
    execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', hook], {
      input: JSON.stringify({ hook_event_name: 'Stop', session_id: 'shell-smoke' }), windowsHide: true,
    });
    assert.equal(JSON.parse(command(home, 'recover'))[0].sessionId, 'shell-smoke');
  }
  command(home, 'install-hooks');
  assert.deepEqual(readJson(file), installed);
  command(home, 'uninstall-hooks');
  assert.deepEqual(readJson(file), original);
});

test('Windows monitor publishes a sample and excludes a second instance', { skip: process.platform !== 'win32' }, async t => {
  const { home, paths } = sandbox(t);
  const fake = join(home, 'unsigned-app-server.js');
  writeFileSync(fake, `
    const { createInterface } = require('node:readline');
    createInterface({ input: process.stdin }).on('line', line => {
      const { id, method } = JSON.parse(line);
      if (method === 'initialized') return;
      console.log(JSON.stringify({ id, result: method === 'initialize' ? {} : { account: null } }));
    });
  `);
  writeJson(paths.settings, { codexExecutable: fake, notifications: false });
  const controller = new AbortController();
  const running = runMonitor(home, paths, controller.signal);
  try {
    const status = await Promise.race([running.then(() => null), (async () => {
      for (let attempt = 0; attempt < 50; attempt++) {
        await sleep(100);
        const current = readJson(paths.status);
        if (current) return current;
      }
      return null;
    })()]);
    assert.equal(status?.state, 'unavailable');
    assert.match(status.reason, /Sign in/);
    await assert.rejects(runMonitor(home, paths, controller.signal), /already running/);
  } finally {
    controller.abort();
    await running;
  }
});
