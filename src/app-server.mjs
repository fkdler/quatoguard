import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { delimiter, extname, isAbsolute, join } from 'node:path';
import { createInterface } from 'node:readline';
import { key } from './storage.mjs';
import { normalizeLimits } from './quota.mjs';

function codexCommand(executable, env) {
  if (executable !== null) {
    if (typeof executable !== 'string' || !isAbsolute(executable)
      || ['.cmd', '.bat', '.ps1'].includes(extname(executable).toLowerCase())) {
      throw new Error('codexExecutable must be an absolute path to the Codex executable or npm entry script.');
    }
    return extname(executable).toLowerCase() === '.js'
      ? [process.execPath, executable] : [executable];
  }
  if (process.platform !== 'win32') return ['codex'];
  for (const folder of (env.PATH ?? '').split(delimiter)) {
    if (!isAbsolute(folder)) continue;
    const binary = join(folder, 'codex.exe');
    if (existsSync(binary)) return [binary];
    const entry = join(folder, 'node_modules', '@openai', 'codex', 'bin', 'codex.js');
    if (existsSync(entry) && existsSync(join(folder, 'codex.cmd'))) return [process.execPath, entry];
  }
  throw new Error('Codex was not found on PATH. Set codexExecutable in settings.json.');
}

export async function readQuota({ codexHome, executable = null, timeout = 15_000, signal }) {
  const env = { ...process.env, CODEX_HOME: codexHome };
  const [program, ...prefix] = codexCommand(executable, env);
  const child = spawn(program, [...prefix, 'app-server', '--listen', 'stdio://'], {
    cwd: codexHome,
    env,
    stdio: ['pipe', 'pipe', 'ignore'],
    windowsHide: true,
    signal,
  });
  const closed = new Promise(resolve => child.once('close', resolve));
  const reader = createInterface({ input: child.stdout });
  let pending;
  let failure;
  let nextId = 0;
  function fail(message) {
    failure ??= new Error(message);
    pending?.reject(failure);
  }
  child.on('error', () => fail('Could not start or continue the Codex App Server process.'));
  child.stdin.on('error', () => fail('The Codex App Server input closed.'));
  reader.on('error', () => fail('Could not read from Codex App Server.'));
  reader.on('close', () => fail('Codex App Server closed its output.'));
  reader.on('line', line => {
    let message;
    try { message = JSON.parse(line); } catch { return; }
    if (!pending || message?.id !== pending.id) return;
    if (message.error) {
      const reason = /auth|login|sign.in/i.test(String(message.error.message)) ? 'authentication required' : 'request rejected';
      pending.reject(new Error(`${pending.method}: ${reason}.`));
    } else {
      pending.resolve(message.result);
    }
  });

  async function request(method, params) {
    if (failure) throw failure;
    const id = ++nextId;
    let timer;
    try {
      return await new Promise((resolve, reject) => {
        pending = { id, method, resolve, reject };
        timer = setTimeout(() => reject(new Error(`${method} timed out.`)), timeout);
        child.stdin.write(`${JSON.stringify({ id, method, params })}\n`);
      });
    } finally {
      clearTimeout(timer);
      pending = undefined;
    }
  }

  try {
    const server = await request('initialize', {
      clientInfo: { name: 'codex-quota-guard', version: '0.2.0' },
    });
    child.stdin.write('{"method":"initialized"}\n');
    const result = await request('account/read', { refreshToken: false });
    const account = result?.account;
    const userAgent = typeof server?.userAgent === 'string' ? server.userAgent.split(' ')[0] : null;
    if (account?.type !== 'chatgpt') {
      return { state: 'unavailable', reason: 'Sign in to Codex with ChatGPT to read subscription quotas.', userAgent };
    }
    const limits = await request('account/rateLimits/read', { excludeResetCreditDetails: true });
    const buckets = normalizeLimits(limits);
    if (!buckets.some(bucket => bucket.windows.length)) {
      return { state: 'unavailable', reason: 'The account returned no readable quota windows.', userAgent };
    }
    return {
      state: 'ok', buckets, userAgent,
      plan: account.planType ?? null,
      accountKey: account.email ? key(account.email, account.planType ?? null) : null,
    };
  } finally {
    reader.close();
    child.stdin.end();
    child.kill();
    await closed;
  }
}
