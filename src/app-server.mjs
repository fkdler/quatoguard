import { spawn } from 'node:child_process';
import { extname } from 'node:path';
import { createInterface } from 'node:readline';
import { candidates } from './codex.mjs';
import { key } from './storage.mjs';
import { normalizeLimits } from './quota.mjs';

// Only surface known categories. RPC messages can contain account details and URLs.
function rpcFailure(method, { code, message }) {
  const expectedUnit = code === -32600 && /invalid type: map, expected unit/i.test(message);
  let reason = 'request rejected';
  let category;
  if (/workspace routing discovery (failed|timed out)/i.test(message)) {
    reason = 'workspace routing discovery failed or timed out';
    category = 'workspaceRouting';
  } else if (/error sending request for url/i.test(message)) {
    reason = 'network request failed';
    category = 'network';
  } else if (expectedUnit || code === -32602 || code === -32601) {
    reason = 'incompatible request parameters';
    category = 'parameters';
  } else if (/auth|login|sign.in/i.test(message)) {
    reason = 'authentication required';
    category = 'authentication';
  }
  const error = new Error(`${method}: ${reason}.`);
  error.category = category;
  error.expectedUnit = expectedUnit;
  return error;
}

export async function readQuota({ codexHome, executable = null, timeout = 15_000, signal }) {
  const seen = new Set();
  let lastError;
  for await (const { source, path } of candidates(executable)) {
    signal?.throwIfAborted();
    const id = process.platform === 'win32' ? path.toLowerCase() : path;
    if (seen.has(id)) continue;
    seen.add(id);
    try {
      const result = await queryServer(path, codexHome, timeout, signal);
      return { ...result, codexSource: source };
    } catch (error) {
      signal?.throwIfAborted();
      error.codexSource = source;
      // All candidates use the same CODEX_HOME. Never replay account or network failures.
      if (!error.retryCandidate) throw error;
      lastError = error;
    }
  }
  if (lastError) throw lastError;
  const error = new Error('No Codex installation found. Check CLI, VS Code or desktop installation, or set codexExecutable.');
  error.category = 'missingCodex';
  throw error;
}

async function queryServer(path, codexHome, timeout, signal) {
  const env = { ...process.env, CODEX_HOME: codexHome };
  const [program, ...prefix] = extname(path).toLowerCase() === '.js' ? [process.execPath, path] : [path];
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
      pending.reject(rpcFailure(pending.method, message.error));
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

  let initialized = false;
  try {
    const server = await request('initialize', {
      clientInfo: { name: 'codex-quota-guard', version: '0.2.0' },
    });
    initialized = true;
    child.stdin.write('{"method":"initialized"}\n');
    const result = await request('account/read', { refreshToken: false });
    const account = result?.account;
    const userAgent = typeof server?.userAgent === 'string' ? server.userAgent.split(' ')[0] : null;
    if (account?.type !== 'chatgpt') {
      return { state: 'unavailable', reason: 'Sign in to Codex with ChatGPT to read subscription quotas.', userAgent };
    }
    const method = 'account/rateLimits/read';
    let limits;
    try {
      limits = await request(method, { excludeResetCreditDetails: true });
    } catch (error) {
      // Codex CLI 0.153.4 expects unit (JSON null) for this RPC.
      if (!error.expectedUnit) throw error;
      limits = await request(method, null);
    }
    const buckets = normalizeLimits(limits);
    if (!buckets.some(bucket => bucket.windows.length)) {
      return { state: 'unavailable', reason: 'The account returned no readable quota windows.', userAgent };
    }
    return {
      state: 'ok', buckets, userAgent,
      plan: account.planType ?? null,
      accountKey: account.email ? key(account.email, account.planType ?? null) : null,
    };
  } catch (error) {
    error.retryCandidate = (!initialized && !error.category) || error.category === 'parameters';
    throw error;
  } finally {
    reader.close();
    child.stdin.end();
    child.kill();
    await closed;
  }
}
