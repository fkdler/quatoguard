import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, delimiter, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { windowsCandidates } from '../src/codex.mjs';
import { statePaths, writeJson } from '../src/storage.mjs';

function sandbox(t) {
  const home = mkdtempSync(join(tmpdir(), 'quota discovery '));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  return home;
}

function put(file, content = '') {
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, content);
}

function npmEntry(prefix) {
  put(join(prefix, 'codex.cmd'));
  return join(prefix, 'node_modules', '@openai', 'codex', 'bin', 'codex.js');
}

test('discovers every subset of CLI, VS Code and desktop without PATH', async t => {
  const home = sandbox(t);
  for (let mask = 0; mask <= 7; mask++) {
    const root = join(home, String(mask));
    const expected = [];
    if (mask & 1) {
      put(npmEntry(join(root, 'npm')));
      expected.push('npm');
    }
    if (mask & 2) {
      put(join(root, '.vscode', 'extensions', 'openai.chatgpt-26.12.9-win32-x64', 'bin', 'windows-x86_64', 'codex.exe'));
      expected.push('vscode');
    }
    if (mask & 4) {
      put(join(root, 'app', 'resources', 'codex.exe'));
      expected.push('desktop');
    }
    const found = [];
    for await (const item of windowsCandidates({
      searchPath: '', profile: root, roaming: root, arch: 'x64', findDesktop: async () => root,
    })) found.push(item.source);
    assert.deepEqual(found, expected);
  }
});

test('orders extension versions numerically and defers desktop discovery', async t => {
  const home = sandbox(t);
  const bin = version => join(home, '.vscode', 'extensions', 'openai.chatgpt-' + version, 'bin', 'windows-x86_64', 'codex.exe');
  put(bin('1.2.9'));
  put(bin('1.2.10'));
  put(bin('1.2.11-unrelated'));
  const items = windowsCandidates({ searchPath: '', profile: home, roaming: home, arch: 'x64',
    findDesktop: () => assert.fail('unnecessary desktop lookup') });
  assert.equal((await items.next()).value.path, bin('1.2.10'));
  assert.equal((await items.next()).value.path, bin('1.2.9'));
  await items.return();
});

test('Windows probe falls back only for startup or protocol failures and honors a pin', {
  skip: process.platform !== 'win32',
}, t => {
  const home = sandbox(t);
  const first = npmEntry(join(home, 'first'));
  const second = npmEntry(join(home, 'second'));
  const env = { ...process.env, APPDATA: home, USERPROFILE: home };
  for (const name of Object.keys(env)) if (name.toLowerCase() === 'path') delete env[name];
  env.Path = [join(home, 'first'), join(home, 'second')].join(delimiter);
  const cli = fileURLToPath(new URL('../src/cli.mjs', import.meta.url));
  function probe() {
    const result = spawnSync(process.execPath, [cli, 'probe', home], { env, encoding: 'utf8', timeout: 12000 });
    assert.ifError(result.error);
    return JSON.parse(result.stdout);
  }
  const fake = `
    require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
      const { id, method } = JSON.parse(line);
      if (method === 'initialized') return;
      const reply = { id, result: {} };
      if (method === 'account/read') reply.result.account = { type: 'chatgpt' };
      if (method === 'account/rateLimits/read') {
        reply.result.rateLimits = { primary: { usedPercent: 30, windowDurationMins: 300 } };
      }
      console.log(JSON.stringify(reply));
    });
  `;
  put(first, 'process.exit(1)');
  put(second, fake);
  assert.equal(probe().codexSource, 'npm');
  for (const [code, message, expected] of [
    [-32601, 'method not found', 'ok'],
    [-32603, 'error sending request for url', 'error'],
    [-32603, 'authentication required', 'error'],
  ]) {
    put(first, fake.replace('console.log', `
      if (method === 'account/rateLimits/read') {
        delete reply.result;
        reply.error = { code: ${code}, message: '${message}' };
      }
      console.log`));
    assert.equal(probe().state, expected);
  }
  writeJson(statePaths(home).settings, { codexExecutable: first });
  put(first, 'process.exit(1)');
  const pinned = probe();
  assert.equal(pinned.state, 'error');
  assert.equal(pinned.codexSource, 'configured');
});
