import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';
import { defaults, assess, advisory, alertDecision, isAlertMuted, isGuardPaused, isMuted, muteId, observeUsage, quotaSummary, readSettings } from '../src/quota.mjs';
import { handleHook } from '../src/hooks.mjs';
import { runMonitor, sample, shouldNotify } from '../src/monitor.mjs';
import { readJson, statePaths, writeJson } from '../src/storage.mjs';

const entry = fileURLToPath(new URL('../src/cli.mjs', import.meta.url));

const baseTime = Date.UTC(2026, 11, 25, 14, 0);
function snapshot(minutes, remaining, accountKey = 'account', reset = baseTime + 3_600_000) {
  const sampledAt = baseTime + minutes * 60_000;
  return {
    state: 'ok', accountKey, plan: 'plus', sampledAt, validUntil: sampledAt + 8 * 60_000,
    buckets: [{ id: 'codex', windows: [
      { minutes: 300, remaining, resetsAt: reset },
      { minutes: 10080, remaining: 65, resetsAt: baseTime + 86_400_000 },
    ] }],
  };
}

test('quota context reports both windows and distinguishes facts from tiered wrap-up guidance', () => {
  const warn = assess(snapshot(0, 18), defaults, baseTime);
  assert.equal(advisory(warn, 'PostToolUse'), quotaSummary(warn) + ' Recent usage trend unknown.');
  const status = snapshot(0, 8);
  const decision = assess(status, defaults, baseTime);
  const summary = quotaSummary(decision);
  assert.match(summary, /plus.*14:00:00.*5-hour window: 8%.*15:00:00.*weekly window: 65%.*2026-12-26/);
  assert.equal(advisory(decision, 'UserPromptSubmit'), summary + ' Recent usage trend unknown.');
  assert.match(advisory(decision, 'PostToolUse'), /\[Quota Guard - Low Quota\].*avoid starting new major phases.*recoverable checkpoint.*progress update.*Quota Guard alert.*wrap up/is);
  const critical = assess(snapshot(0, 4), defaults, baseTime);
  assert.match(advisory(critical, 'PostToolUse'), /\[Quota Guard - Critical Quota\].*prioritize wrapping up.*avoid starting new steps.*pause cleanly.*Quota Guard alert/is);
  const afterReset = assess({ ...status, validUntil: baseTime + 4_000_000 }, defaults, baseTime + 3_600_001);
  assert.doesNotMatch(quotaSummary(afterReset), /5-hour/);
  assert.equal(afterReset.level, 'normal');
});

test('account trends need continuous comparable samples and never forecast a deadline', () => {
  const history = [];
  const initial = snapshot(0, 16);
  const second = snapshot(6, 13);
  const third = snapshot(12, 10);
  for (const reading of [initial, second, third]) observeUsage(history, reading);
  assert.equal(second.buckets[0].windows[0].trend, undefined);
  const text = advisory(assess(third, defaults, third.sampledAt), 'PostToolUse');
  assert.match(text, /Account-wide.*5-hour: down 6 percentage points over ~12 min/);
  for (const next of [snapshot(13, 8, 'other'), snapshot(13, 8, 'account', baseTime + 7_200_000),
    snapshot(21, 8), snapshot(13, 20), snapshot(13, 8, null)]) {
    observeUsage([...history], next);
    assert.equal(next.buckets[0].windows[0].trend, undefined);
  }
  observeUsage(history, { state: 'error' });
  assert.equal(history.length, 0);
});

test('a single turn escalates from low to critical milestones without swallowing PostToolUse guidance', t => {
  const { paths } = sandbox(t);
  const input = { hook_event_name: 'PostToolUse', session_id: 'session', turn_id: 'long-task' };
  for (const remaining of [20, 10, 5, 3, 1, 0]) {
    writeJson(paths.status, snapshot(0, remaining));
    const output = handleHook(paths, input, baseTime);
    const message = output.hookSpecificOutput.additionalContext;
    assert.match(message, new RegExp(`window: ${remaining}% remaining`));
    assert.doesNotMatch(message, /end this turn|stop starting|unless the user|the user prefers/i);
    if (remaining === 20) assert.doesNotMatch(message, /Quota Guard -|wrap-up|handoff/i);
    if (remaining === 10) {
      assert.match(message, /\[Quota Guard - Low Quota\]/);
      assert.match(message, /progress update/i);
      assert.doesNotMatch(message, /end this turn/i);
    }
    if (remaining <= 5) assert.match(message, /\[Quota Guard - Critical Quota\]/);
    assert.equal(handleHook(paths, input, baseTime), undefined);
    if (remaining === 5) {
      writeJson(paths.status, snapshot(0, 4));
      assert.equal(handleHook(paths, input, baseTime), undefined);
    }
    if (remaining === 3) {
      writeJson(paths.status, snapshot(0, 2));
      assert.equal(handleHook(paths, input, baseTime), undefined);
    }
  }
  // A turn starting in warn deduplicates identical facts-only notices across events.
  writeJson(paths.status, snapshot(0, 18));
  const warnStart = handleHook(paths, { ...input, turn_id: 'warn-turn', hook_event_name: 'UserPromptSubmit' }, baseTime);
  assert.match(warnStart.hookSpecificOutput.additionalContext, /18% remaining/);
  assert.equal(handleHook(paths, { ...input, turn_id: 'warn-turn', hook_event_name: 'PostToolUse' }, baseTime), undefined);

  // A turn starting in low or critical keeps UserPromptSubmit concise and still delivers PostToolUse guidance.
  for (const [turnId, remaining, label] of [['low-turn', 8, 'Low Quota'], ['critical-turn', 4, 'Critical Quota']]) {
    writeJson(paths.status, snapshot(0, remaining));
    const promptNotice = handleHook(paths, { ...input, turn_id: turnId, hook_event_name: 'UserPromptSubmit' }, baseTime);
    assert.doesNotMatch(promptNotice.hookSpecificOutput.additionalContext, /pause|checkpoint|stop|end this turn|wrap-up|handoff/i);
    const toolNotice = handleHook(paths, { ...input, turn_id: turnId, hook_event_name: 'PostToolUse' }, baseTime);
    assert.match(toolNotice.hookSpecificOutput.additionalContext, new RegExp(`\\[Quota Guard - ${label}\\]`));
    assert.equal(handleHook(paths, { ...input, turn_id: turnId, hook_event_name: 'PostToolUse' }, baseTime), undefined);
  }
});

test('advisory modes switch cleanly and hot-reload mid-turn via settings.json', t => {
  const { home, paths } = sandbox(t);
  const lowDecision = assess(snapshot(0, 8), defaults, baseTime);
  const criticalDecision = assess(snapshot(0, 4), defaults, baseTime);

  // remind mode: facts-only at low, minimal heads-up at critical without telling the model to pause or mention QG.
  assert.equal(advisory(lowDecision, 'PostToolUse', 'remind'), quotaSummary(lowDecision) + ' Recent usage trend unknown.');
  const remindCritical = advisory(criticalDecision, 'PostToolUse', 'remind');
  assert.match(remindCritical, /\[Quota Guard - Critical Quota\].*recoverable state/i);
  assert.doesNotMatch(remindCritical, /pause|end this turn|tell the user/i);

  // default mode: avoids new major phases at low, prioritizes safe wrap-up at critical, and reports QG alert when wrapping up/pausing.
  const defaultLow = advisory(lowDecision, 'PostToolUse', 'default');
  assert.match(defaultLow, /avoid starting new major phases.*recoverable checkpoint.*begin wrapping up.*Quota Guard alert/i);
  assert.doesNotMatch(defaultLow, /end this turn|stop starting|while continuing normally/i);
  const defaultCritical = advisory(criticalDecision, 'PostToolUse', 'default');
  assert.match(defaultCritical, /prioritize wrapping up.*avoid starting new steps.*pause cleanly.*Quota Guard alert/i);
  assert.doesNotMatch(defaultCritical, /end this turn|stop starting/i);

  // block mode: strong wrap-up instruction at low and attempt-to-stop at critical.
  const blockLow = advisory(lowDecision, 'PostToolUse', 'block');
  assert.match(blockLow, /the user prefers landing at a clean.*finish only the current small.*Quota Guard alert/i);
  const blockCritical = advisory(criticalDecision, 'PostToolUse', 'block');
  assert.match(blockCritical, /stop starting new work.*end this turn now.*Quota Guard alert/i);

  // Invalid mode is rejected by readSettings.
  writeJson(paths.settings, { advisoryMode: 'invalid' });
  assert.throws(() => readSettings(paths.settings), /advisoryMode/);

  // Hot-reload mid-turn: switching settings.json from remind -> default -> block delivers updated guidance on next PostToolUse.
  const input = { hook_event_name: 'PostToolUse', session_id: 'session', turn_id: 'hot-switch' };
  writeJson(paths.status, snapshot(0, 8));
  writeJson(paths.settings, { advisoryMode: 'remind' });
  const r1 = handleHook(paths, input, baseTime).hookSpecificOutput.additionalContext;
  assert.doesNotMatch(r1, /\[Quota Guard -/);
  assert.equal(handleHook(paths, input, baseTime), undefined);

  writeJson(paths.settings, { advisoryMode: 'default' });
  const r2 = handleHook(paths, input, baseTime).hookSpecificOutput.additionalContext;
  assert.match(r2, /\[Quota Guard - Low Quota\].*focus on landing the current work/i);
  assert.equal(handleHook(paths, input, baseTime), undefined);

  writeJson(paths.settings, { advisoryMode: 'block' });
  const r3 = handleHook(paths, input, baseTime).hookSpecificOutput.additionalContext;
  assert.match(r3, /\[Quota Guard - Low Quota\].*the user prefers landing at a clean/i);
  assert.equal(handleHook(paths, input, baseTime), undefined);

  // status command reports the active advisoryMode.
  const statusNow = snapshot(0, 8);
  statusNow.sampledAt = Date.now();
  statusNow.validUntil = statusNow.sampledAt + 60_000;
  writeJson(paths.status, statusNow);
  assert.equal(JSON.parse(command(home, 'status')).advisoryMode, 'block');
});

test('window mute silences advisories until reset, unmute, account switch, or another window limits', t => {
  const { paths } = sandbox(t);
  const low = snapshot(0, 10);
  const lowDecision = assess(low, defaults, baseTime);
  const id = muteId(low.accountKey, lowDecision.limiting);
  writeJson(paths.status, low);
  writeJson(paths.mute, { id, mutedAt: baseTime });
  assert.equal(isMuted(readJson(paths.mute), low.accountKey, lowDecision.limiting, baseTime), true);

  const promptInput = { hook_event_name: 'UserPromptSubmit', session_id: 'session', turn_id: 'muted-turn' };
  const toolInput = { hook_event_name: 'PostToolUse', session_id: 'session', turn_id: 'muted-turn' };
  assert.equal(handleHook(paths, promptInput, baseTime), undefined);
  assert.equal(handleHook(paths, toolInput, baseTime), undefined);
  // Activity and recovery events still record while muted.
  assert.equal(readJson(paths.activity).at, baseTime);

  // Unmuting delivers immediately because muted calls did not consume notice dedupe slots.
  rmSync(paths.mute);
  assert.match(handleHook(paths, toolInput, baseTime).hookSpecificOutput.additionalContext, /\[Quota Guard - Low Quota\]/);

  // Re-mute for this 5-hour window, then verify reset / account switch / weekly limiting all bypass it.
  writeJson(paths.mute, { id, mutedAt: baseTime });
  writeJson(paths.status, snapshot(0, 4, 'account', baseTime + 7_200_000));
  assert.match(handleHook(paths, { ...toolInput, turn_id: 'after-reset' }, baseTime).hookSpecificOutput.additionalContext, /4% remaining/);

  writeJson(paths.status, snapshot(0, 4, 'other-account'));
  assert.match(handleHook(paths, { ...toolInput, turn_id: 'other-account' }, baseTime).hookSpecificOutput.additionalContext, /4% remaining/);

  const weeklyLimited = snapshot(0, 40);
  weeklyLimited.buckets[0].windows[1].remaining = 8;
  writeJson(paths.status, weeklyLimited);
  assert.match(handleHook(paths, { ...toolInput, turn_id: 'weekly-limited' }, baseTime).hookSpecificOutput.additionalContext, /weekly window: 8% remaining/);
});

test('muted windows cannot hide other low or tied windows', t => {
  const { paths } = sandbox(t);
  const status = snapshot(0, 3);
  const [short, weekly] = status.buckets[0].windows;
  const windows = { [muteId(status.accountKey, short)]: short.resetsAt };
  writeJson(paths.mute, { windows });
  const input = { hook_event_name: 'PostToolUse', session_id: 's' };
  for (const remaining of [4, 3, 2, 8, 18]) {
    weekly.remaining = remaining;
    writeJson(paths.status, status);
    const output = handleHook(paths, { ...input, turn_id: String(remaining) }, baseTime);
    const message = output.hookSpecificOutput.additionalContext;
    assert.match(message, /weekly window/);
    assert.doesNotMatch(message, /5-hour/);
    assert.equal(message.includes('Critical Quota'), remaining <= 5);
  }
  windows[muteId(status.accountKey, weekly)] = weekly.resetsAt;
  writeJson(paths.mute, { windows });
  assert.equal(handleHook(paths, { ...input, turn_id: 'both' }, baseTime), undefined);
});

test('missing identity or reset and broken preferences leave reminders enabled', t => {
  const { home, paths } = sandbox(t);
  const status = snapshot(0, 2, 'account', null);
  assert.equal(muteId('account', status.buckets[0].windows[0]), null);
  assert.equal(muteId(null, status.buckets[0].windows[1]), null);
  status.sampledAt = Date.now();
  status.validUntil = status.sampledAt + 60000;
  writeJson(paths.status, status);
  writeFileSync(paths.mute, '{');
  assert.equal(JSON.parse(command(home, 'status')).muted, false);
  const input = { hook_event_name: 'PostToolUse', session_id: 's', turn_id: 'damaged' };
  assert.match(command(home, 'hook', input), /Critical Quota/);
});

test('desktop alerts persist across restarts, survive sample errors and tolerate reset timestamp jitter', t => {
  const { paths } = sandbox(t);
  const status5 = snapshot(0, 5);
  const decision5 = assess(status5, defaults, baseTime);

  // First critical reading alerts once.
  assert.equal(shouldNotify(paths, status5, decision5, decision5, defaults, baseTime), true);
  // Same level after a simulated monitor restart stays silent (persisted on disk).
  assert.equal(shouldNotify(paths, status5, decision5, decision5, defaults, baseTime + 22_000), false);
  // A transient sampling error must not clear the persisted alert state.
  assert.equal(shouldNotify(paths, { state: 'error', reason: 'timeout' }, null, null, defaults, baseTime + 44_000), false);
  assert.equal(shouldNotify(paths, status5, decision5, decision5, defaults, baseTime + 66_000), false);
  // Minor resetsAt clock drift (+/- seconds) from the server must not re-trigger.
  const drifted = snapshot(1, 5, 'account', baseTime + 3_600_000 + 3000);
  const driftedDecision = assess(drifted, defaults, drifted.sampledAt);
  assert.equal(shouldNotify(paths, drifted, driftedDecision, driftedDecision, defaults, drifted.sampledAt), false);
  // Hook dedupe also tolerates minor resetsAt drift in the same turn.
  const hookInput = { hook_event_name: 'PostToolUse', session_id: 's', turn_id: 'drift' };
  writeJson(paths.status, status5);
  assert.match(handleHook(paths, hookInput, baseTime).hookSpecificOutput.additionalContext, /5% remaining/);
  writeJson(paths.status, drifted);
  assert.equal(handleHook(paths, hookInput, drifted.sampledAt), undefined);
  // A genuinely new reset window alerts again.
  const nextWindow = snapshot(2, 5, 'account', baseTime + 5 * 3_600_000);
  const nextDecision = assess(nextWindow, defaults, nextWindow.sampledAt);
  assert.equal(shouldNotify(paths, nextWindow, nextDecision, nextDecision, defaults, nextWindow.sampledAt), true);
  // Genuine recovery to normal resets alert history so a later drop alerts again.
  const recovered = snapshot(3, 80, 'account', baseTime + 5 * 3_600_000);
  const recoveredDecision = assess(recovered, defaults, recovered.sampledAt);
  assert.equal(shouldNotify(paths, recovered, recoveredDecision, recoveredDecision, defaults, recovered.sampledAt), false);
  assert.equal(shouldNotify(paths, nextWindow, nextDecision, nextDecision, defaults, nextWindow.sampledAt + 120_000), true);
});

test('alert-only mute keeps Codex hooks active while guard pause silences both and auto-resumes on expiry', t => {
  const { paths } = sandbox(t);
  const status = snapshot(0, 8);
  const decision = assess(status, defaults, baseTime);
  const shortWindow = status.buckets[0].windows[0];
  const id = muteId(status.accountKey, shortWindow);
  writeJson(paths.status, status);

  // 1) 免打扰 (alerts-only) for 30 minutes: silences desktop alerts, keeps Codex hook active.
  writeJson(paths.mute, { alerts: { [id]: { until: baseTime + 30 * 60_000, reset: shortWindow.resetsAt } } });
  assert.equal(isAlertMuted(readJson(paths.mute), status.accountKey, shortWindow, baseTime), true);
  assert.equal(isGuardPaused(readJson(paths.mute), status.accountKey, shortWindow, baseTime), false);
  const desktopMuted = alertDecision(decision, defaults, status.accountKey, paths.mute, baseTime, 'desktop');
  assert.equal(desktopMuted.level, 'normal');
  assert.equal(shouldNotify(paths, status, decision, desktopMuted, defaults, baseTime), false);
  const hookDuringAlertMute = handleHook(paths, { hook_event_name: 'PostToolUse', session_id: 's', turn_id: 't1' }, baseTime);
  assert.match(hookDuringAlertMute.hookSpecificOutput.additionalContext, /\[Quota Guard - Low Quota\]/);

  // Auto-resumes desktop alerts once the 30-minute timer expires (even before window reset).
  const after30m = baseTime + 31 * 60_000;
  const statusLater = snapshot(31, 8);
  const decisionLater = assess(statusLater, defaults, after30m);
  const desktopResumed = alertDecision(decisionLater, defaults, statusLater.accountKey, paths.mute, after30m, 'desktop');
  assert.equal(desktopResumed.level, 'low');
  assert.equal(shouldNotify(paths, statusLater, decisionLater, desktopResumed, defaults, after30m), true);

  // 2) 暂不工作 (paused) for 30 minutes: silences BOTH desktop alerts and Codex hooks, then auto-resumes.
  writeJson(paths.mute, { paused: { [id]: { until: baseTime + 30 * 60_000, reset: shortWindow.resetsAt } } });
  assert.equal(isAlertMuted(readJson(paths.mute), status.accountKey, shortWindow, baseTime), true);
  assert.equal(isGuardPaused(readJson(paths.mute), status.accountKey, shortWindow, baseTime), true);
  assert.equal(handleHook(paths, { hook_event_name: 'PostToolUse', session_id: 's', turn_id: 't2' }, baseTime), undefined);
  // After 30m, hook auto-resumes immediately (did not burn dedupe slot).
  writeJson(paths.status, statusLater);
  const hookResumed = handleHook(paths, { hook_event_name: 'PostToolUse', session_id: 's', turn_id: 't2' }, after30m);
  assert.match(hookResumed.hookSpecificOutput.additionalContext, /\[Quota Guard - Low Quota\]/);
});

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

test('Windows probe finds npm Codex with mixed-case Path and spaces', { skip: process.platform !== 'win32' }, t => {
  const { home } = sandbox(t);
  const bin = join(home, 'node_modules', '@openai', 'codex', 'bin');
  mkdirSync(bin, { recursive: true });
  writeFileSync(join(home, 'codex.cmd'), '');
  writeFileSync(join(bin, 'codex.js'), `
    require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
      const { id, method } = JSON.parse(line);
      if (method === 'initialize') console.log(JSON.stringify({ id, result: { userAgent: 'npm-test' } }));
      if (method === 'account/read') console.log(JSON.stringify({ id, result: { account: null } }));
    });
  `);
  const env = { ...process.env };
  for (const name of Object.keys(env)) {
    if (name.toLowerCase() === 'path') delete env[name];
  }
  env.Path = home;
  const result = spawnSync(process.execPath, [entry, 'probe', home], { env, encoding: 'utf8', timeout: 10000 });
  assert.ifError(result.error);
  const status = JSON.parse(result.stdout);
  assert.equal(status.userAgent, 'npm-test', status.reason);
});

test('distinguishes workspace routing and quota transport failures without exposing RPC details', async t => {
  const { home, paths } = sandbox(t);
  for (const [method, message, category] of [
    ['account/read', 'workspace routing discovery failed', 'workspaceRouting'],
    ['account/read', 'workspace routing discovery timed out', 'workspaceRouting'],
    ['account/rateLimits/read', 'error sending request for url', 'network'],
  ]) {
    const fake = join(home, 'rpc-error.js');
    writeFileSync(fake, `
      require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
        const { id, method } = JSON.parse(line);
        if (method === 'initialized') return;
        if (method === '${method}') {
          const error = { code: -32603, message: '${message} https://private.invalid' };
          console.log(JSON.stringify({ id, error }));
          return;
        }
        console.log(JSON.stringify({ id, result: { account: { type: 'chatgpt' } } }));
      });
    `);
    const { status } = await sample(home, paths, { ...defaults, codexExecutable: fake });
    assert.equal(status.category, category);
    assert.ok(status.reason.startsWith(method));
    assert.doesNotMatch(JSON.stringify(status), /private/);
  }
});

test('retries the quota request with null params when Codex expects unit', async t => {
  const { home, paths } = sandbox(t);
  const fake = join(home, 'unit-params.js');
  writeFileSync(fake, `
    let attempts = 0;
    require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
      const { id, method, params } = JSON.parse(line);
      if (method === 'initialized') return;
      const reply = { id, result: {} };
      if (method === 'account/read') reply.result.account = { type: 'chatgpt' };
      if (method === 'account/rateLimits/read') {
        if (++attempts === 1 && params?.excludeResetCreditDetails === true) {
          console.log(JSON.stringify({ id, error: {
            code: -32600, message: 'Invalid request: invalid type: map, expected unit'
          } }));
          return;
        }
        if (attempts !== 2 || params !== null) process.exit(2);
        reply.result.rateLimits = { primary: { usedPercent: 25, windowDurationMins: 300 } };
      }
      console.log(JSON.stringify(reply));
    });
  `);
  const { status } = await sample(home, paths, { ...defaults, codexExecutable: fake });
  assert.equal(status.state, 'ok', status.reason);
  assert.equal(status.buckets[0].windows[0].remaining, 75);
});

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
  assert.equal(update.decision.level, 'low');
  assert.equal(update.delay, defaults.nearLimitSeconds);
  assert.equal(update.decision.limiting.minutes, 10080);
  assert.equal(update.decision.limiting.resetsAt, reset * 1000);
  const notice = advisory(update.decision, 'UserPromptSubmit');
  assert.match(notice, /pro.*weekly window: 8%/);
  assert.doesNotMatch(notice, /5-hour|another-model|checkpoint/i);
  assert.doesNotMatch(JSON.stringify(update), /private@example/);
  assert.equal(readJson(paths.status), null);
});

test('critical level shortens polling interval without dropping below 15 seconds', async t => {
  const { home, paths } = sandbox(t);
  const fake = join(home, 'fake-critical-app-server.js');
  const reset = Math.floor(Date.now() / 1000) + 3600;
  writeFileSync(fake, `
    const { createInterface } = require('node:readline');
    createInterface({ input: process.stdin }).on('line', line => {
      const { id, method } = JSON.parse(line);
      if (method === 'initialized') return;
      const result = {
        initialize: {},
        'account/read': { account: { type: 'chatgpt', planType: 'plus' } },
        'account/rateLimits/read': { rateLimits: {
          primary: { usedPercent: 96, windowDurationMins: 300, resetsAt: ${reset} },
        } },
      }[method];
      console.log(JSON.stringify({ id, result }));
    });
  `);
  const update = await sample(home, paths, { ...defaults, codexExecutable: fake });
  assert.equal(update.decision.level, 'critical');
  assert.equal(update.delay, 22);
  const floor = await sample(home, paths, { ...defaults, nearLimitSeconds: 20, codexExecutable: fake });
  assert.equal(floor.delay, 15);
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

test('Windows monitor publishes an advisory to the hook and excludes a second instance', { skip: process.platform !== 'win32' }, async t => {
  const { home, paths } = sandbox(t);
  const fake = join(home, 'test-app-server.js');
  writeFileSync(fake, `
    const { createInterface } = require('node:readline');
    createInterface({ input: process.stdin }).on('line', line => {
      const { id, method } = JSON.parse(line);
      if (method === 'initialized') return;
      const signedOut = require('node:fs').existsSync('simulate-logout');
      const result = {
        initialize: {},
        'account/read': { account: signedOut ? null : { type: 'chatgpt', planType: 'plus', email: 'fixture@example.test' } },
        'account/rateLimits/read': { rateLimits: {
          primary: { usedPercent: 97, windowDurationMins: 300, resetsAt: 2100000000 },
          secondary: { usedPercent: 40, windowDurationMins: 10080 },
        } },
      }[method];
      console.log(JSON.stringify({ id, result }));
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
    assert.equal(status?.state, 'ok');
    const hook = { hook_event_name: 'UserPromptSubmit', session_id: 'session', turn_id: 'new-question' };
    const output = JSON.parse(command(home, 'hook', hook)).hookSpecificOutput.additionalContext;
    assert.match(output, /5-hour window: 3%.*weekly window: 60%/);
    assert.doesNotMatch(output, /pause|end this turn|stop|checkpoint/i);
    await assert.rejects(runMonitor(home, paths, controller.signal), /already running/);
    writeFileSync(join(home, 'simulate-logout'), '');
    const loggedOut = await sample(home, paths, { ...defaults, codexExecutable: fake });
    assert.equal(loggedOut.status.state, 'unavailable');
    assert.match(loggedOut.status.reason, /Sign in/);
    assert.equal(loggedOut.decision, null);
  } finally {
    controller.abort();
    await running;
  }

  // The tray owns stdin, so its exit must release the worker's single-instance lock.
  rmSync(join(home, 'simulate-logout'));
  const child = spawn(process.execPath, [entry, 'run', home, '--tray'], { windowsHide: true });
  const closed = once(child, 'close');
  const output = createInterface({ input: child.stdout });
  const timeout = setTimeout(() => child.kill(), 8000);
  try {
    const [line] = await Promise.race([once(output, 'line'), closed]);
    const update = JSON.parse(line);
    assert.equal(update.state, 'ok');
    assert.match(update.windows[0].label, /5 小时剩余 3%/);
    assert.match(update.windows[1].label, /60%/);
    assert.equal(update.alert, false);
    assert.match(update.muteId, /^[a-f0-9]{64}$/);
    assert.equal(update.windows[0].name, '5 小时');
    assert.equal(update.limiting.remaining, 3);
    assert.equal(update.wrapUp, defaults.wrapUpRemaining);
    assert.doesNotMatch(line, /accountKey|sessionId|email/);
    child.stdin.end();
    assert.equal((await closed)[0], 0);
  } finally {
    clearTimeout(timeout);
    if (child.exitCode === null && child.signalCode === null) child.kill();
    await closed;
  }

  // Muting the active window also suppresses monitor alerts even when notifications are enabled.
  writeJson(paths.settings, { codexExecutable: fake, notifications: true });
  const initialStatus = readJson(paths.status);
  const initialDecision = assess(initialStatus, defaults, initialStatus.sampledAt);
  writeJson(paths.mute, { id: muteId(initialStatus.accountKey, initialDecision.limiting), mutedAt: Date.now() });
  const mutedChild = spawn(process.execPath, [entry, 'run', home, '--tray'], { windowsHide: true });
  const mutedClosed = once(mutedChild, 'close');
  const mutedOutput = createInterface({ input: mutedChild.stdout });
  const mutedTimeout = setTimeout(() => mutedChild.kill(), 8000);
  try {
    const [line] = await Promise.race([once(mutedOutput, 'line'), mutedClosed]);
    const update = JSON.parse(line);
    assert.equal(update.alert, false);
    mutedChild.stdin.end();
    assert.equal((await mutedClosed)[0], 0);
  } finally {
    clearTimeout(mutedTimeout);
    if (mutedChild.exitCode === null && mutedChild.signalCode === null) mutedChild.kill();
    await mutedClosed;
  }
});
