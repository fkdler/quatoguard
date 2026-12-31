import { execFileSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { homedir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { configureHooks } from './configure.mjs';
import { handleHook, recoveryEvents, wakeMonitor } from './hooks.mjs';
import { runMonitor, sample } from './monitor.mjs';
import { alertDecision, assess, muteId, readSettings } from './quota.mjs';
import { readJson, statePaths } from './storage.mjs';

const [command, explicitHome, sessionId] = process.argv.slice(2);
const print = value => process.stdout.write(`${JSON.stringify(value, null, 2)}\n`);

function gitState(cwd) {
  if (!cwd) return null;
  const git = (...args) => {
    try {
      return execFileSync('git', ['--no-optional-locks', '-c', 'core.fsmonitor=false', '-C', cwd, ...args], {
        encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true, timeout: 2500,
      }).trimEnd();
    } catch {
      return null;
    }
  };
  const root = git('rev-parse', '--show-toplevel');
  if (!root) return null;
  return {
    root,
    branch: git('branch', '--show-current') || null,
    head: git('rev-parse', '--verify', 'HEAD'),
    changes: git('status', '--porcelain=v1'),
    scope: 'Current worktree; changes may belong to other sessions.',
  };
}

async function main() {
  if (!command || ['--help', '-h'].includes(command)) {
    process.stdout.write('Usage: node src/cli.mjs <run|probe|status|install-hooks|uninstall-hooks|recover> [codex-home]\n'
      + 'For recovery: node src/cli.mjs recover <codex-home> [session-id]\n');
    return;
  }
  const codexHome = resolve(explicitHome || process.env.CODEX_HOME || join(homedir(), '.codex'));
  const paths = statePaths(codexHome);
  switch (command) {
    case 'hook': {
      let data = '';
      for await (const chunk of process.stdin.setEncoding('utf8')) {
        data += chunk;
        if (data.length > 2_000_000) return;
      }
      const input = JSON.parse(data);
      if (input?.session_id && ['UserPromptSubmit', 'PostToolUse'].includes(input.hook_event_name)) {
        wakeMonitor(paths);
      }
      const output = handleHook(paths, input);
      if (output) print(output);
      return;
    }
    case 'install-hooks':
    case 'uninstall-hooks': {
      const [node, entry] = process.argv.slice(4);
      const previous = node && entry ? { node, entry } : null;
      const file = configureHooks(codexHome, paths, fileURLToPath(import.meta.url), command === 'install-hooks', previous);
      process.stdout.write(`${file}\n`);
      return;
    }
    case 'status': {
      const now = Date.now();
      const status = readJson(paths.status);
      const settings = readSettings(paths.settings);
      const decision = assess(status, settings, now);
      const eligibleAlerts = alertDecision(decision, settings, status?.accountKey, paths.mute, now, 'desktop');
      const eligibleHooks = alertDecision(decision, settings, status?.accountKey, paths.mute, now, 'hook');
      const muted = Boolean(decision && eligibleAlerts?.windows.length !== decision.windows.length);
      const paused = Boolean(decision && eligibleHooks?.windows.length !== decision.windows.length);
      print(status ? { ...status, freshness: now < status.validUntil ? 'current' : 'expired', advisoryMode: settings.advisoryMode, decision, muted, paused, eligible: eligibleAlerts }
        : { state: 'unavailable', advisoryMode: settings.advisoryMode, reason: 'The background monitor has not saved an account sample yet.' });
      return;
    }
    case 'recover': {
      const events = recoveryEvents(paths, sessionId);
      if (!sessionId) {
        const sessions = new Map();
        for (const event of events) if (!sessions.has(event.sessionId)) sessions.set(event.sessionId, event);
        print([...sessions.values()]);
      } else {
        print({ sessionId, events, worktree: gitState(events.find(event => event.cwd)?.cwd),
          hint: 'Reopen the original session and verify unfinished tools and external work before continuing.' });
      }
      return;
    }
    case 'probe': {
      mkdirSync(codexHome, { recursive: true });
      const { status, decision } = await sample(codexHome, paths, readSettings(paths.settings));
      print({ ...status, decision });
      if (status.state !== 'ok') process.exitCode = 1;
      return;
    }
    case 'run': {
      mkdirSync(codexHome, { recursive: true });
      const controller = new AbortController();
      process.on('SIGINT', () => controller.abort());
      process.on('SIGTERM', () => controller.abort());
      const tray = sessionId === '--tray';
      if (tray) {
        // The tray owns the write end. Closing it also stops the monitor on host exit.
        process.stdin.on('end', () => controller.abort());
        process.stdin.resume();
      }
      try {
        await runMonitor(codexHome, paths, controller.signal, tray ? sendTrayUpdate : undefined);
      } finally {
        if (tray) process.stdin.pause();
      }
      return;
    }
    default: throw new Error(`Unknown command: ${command}`);
  }
}

function windowDisplayName(minutes) {
  return minutes === 300 ? '5 小时' : minutes === 10080 ? '本周'
    : minutes ? `${minutes} 分钟` : '共享额度';
}

function sendTrayUpdate(status, decision, alert, settings, eligible) {
  const failureLabels = {
    missingCodex: '未找到 Codex，请检查安装或配置路径',
    workspaceRouting: '工作区路由查询失败，请检查网络',
    network: '请求发送失败，请检查网络',
    parameters: 'Codex 接口参数不兼容',
    authentication: '请检查 Codex 登录状态',
  };
  const windows = (decision?.windows ?? []).map(window => ({
    label: `${windowDisplayName(window.minutes)}剩余 ${window.remaining}%`,
    reset: window.resetsAt,
    muteId: muteId(status.accountKey, window),
    name: windowDisplayName(window.minutes),
  }));
  const target = eligible?.limiting;
  const limiting = target ? {
    label: windowDisplayName(target.minutes),
    remaining: target.remaining,
    reset: target.resetsAt,
  } : null;
  process.stdout.write(JSON.stringify({
    state: status.state, sampledAt: status.sampledAt, validUntil: status.validUntil,
    failureLabel: failureLabels[status.category],
    level: eligible?.level ?? 'normal', windows, alert,
    muteId: target ? muteId(status.accountKey, target) : null,
    limiting,
    wrapUp: settings.wrapUpRemaining,
  }) + '\n');
}

try {
  await main();
} catch (error) {
  if (command !== 'hook') {
    process.stderr.write(`${error.message}\n`);
    process.exitCode = 1;
  }
}
