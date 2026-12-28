import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { execFile } from 'node:child_process';
import { createConnection } from 'node:net';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { advisory, alertDecision, assess, readSettings } from './quota.mjs';
import { key, listFiles, readJson, writeJson } from './storage.mjs';

export const events = ['UserPromptSubmit', 'PostToolUse', 'Stop', 'Interrupt', 'SubagentStart', 'SubagentStop'];
const advisoryEvents = new Set(['UserPromptSubmit', 'PostToolUse']);

// A previously trusted hook can wake the installed task without waiting for its next
// scheduled check. Never wait for an account RPC or execute commands from hook input.
export function wakeMonitor(paths) {
  if (process.platform !== 'win32' || !existsSync(paths.registration)) return;
  const socket = createConnection(paths.pipe);
  socket.setTimeout(150, () => socket.destroy());
  socket.once('connect', () => socket.destroy());
  socket.once('error', error => {
    if (error.code !== 'ENOENT') return;
    try {
      const name = readJson(paths.registration)?.taskName;
      if (!/^Codex Quota Guard [A-F0-9]{16}$/.test(name)) return;
      const scheduler = join(process.env.SystemRoot, 'System32', 'schtasks.exe');
      // Wait for the scheduler acknowledgement. Codex may clean up a hook's
      // child processes as soon as the hook returns.
      execFile(scheduler, ['/Run', '/TN', name], { windowsHide: true, timeout: 500 }, () => {});
    } catch {
      // An incomplete installation must never interrupt a user's turn.
    }
  });
}

export function handleHook(paths, input, now = Date.now()) {
  const event = input?.hook_event_name;
  const sessionId = input?.session_id;
  if (!events.includes(event) || typeof sessionId !== 'string' || !sessionId || sessionId.length > 256) return;
  const turnId = typeof input.turn_id === 'string' ? input.turn_id : null;
  const record = {
    at: now,
    event,
    sessionId,
    turnId,
    cwd: typeof input.cwd === 'string' ? input.cwd : null,
    tool: typeof input.tool_name === 'string' ? input.tool_name : null,
    toolUseId: typeof input.tool_use_id === 'string' ? input.tool_use_id : null,
    agentId: typeof input.agent_id === 'string' ? input.agent_id : null,
    exitCode: Number.isInteger(input.tool_response?.exit_code) ? input.tool_response.exit_code : null,
  };
  writeJson(join(paths.events, `${key(sessionId)}-${now}-${randomUUID()}.json`), record);
  if (event !== 'Stop' && event !== 'Interrupt') writeJson(paths.activity, { at: now });
  if (!turnId || !advisoryEvents.has(event) || record.agentId) return;

  const status = readJson(paths.status);
  const settings = readSettings(paths.settings);
  const decision = alertDecision(assess(status, settings, now), settings, status?.accountKey, paths.mute, now, 'hook');
  if (!decision || decision.level === 'normal') return;
  const { level, limiting } = decision;
  const mode = settings.advisoryMode;
  // A long turn can pass several useful checkpoints within the same critical band.
  const milestone = level === 'critical' ? [0, 1, 3].find(value => limiting.remaining <= value) : undefined;
  // Keep facts-only UserPromptSubmit notices from suppressing PostToolUse wrap-up guidance,
  // and include the active mode so hot-switching modes in the tray takes effect immediately.
  const hasGuidance = event === 'PostToolUse'
    && ((mode === 'remind' && level === 'critical') || (mode !== 'remind' && ['low', 'critical'].includes(level)));
  const kind = hasGuidance ? `guidance:${mode}` : 'facts';
  const resetBucket = limiting.resetsAt === null ? null : Math.round(limiting.resetsAt / 60_000);
  const id = key(sessionId, turnId, status.accountKey, level, kind, limiting.minutes, resetBucket, milestone);
  mkdirSync(paths.notices, { recursive: true, mode: 0o700 });
  try {
    writeFileSync(join(paths.notices, `${id}.json`), '', { flag: 'wx', mode: 0o600 });
  } catch (error) {
    if (error.code === 'EEXIST') return;
    throw error;
  }
  return { hookSpecificOutput: { hookEventName: event, additionalContext: advisory(decision, event, mode) } };
}

export function recoveryEvents(paths, sessionId) {
  const prefix = sessionId ? `${key(sessionId)}-` : '';
  return listFiles(paths.events).filter(name => name.startsWith(prefix) && /^[a-f0-9]{64}-\d+-[a-f0-9-]{36}\.json$/.test(name))
    .sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]))
    .slice(0, 200)
    .map(name => readJson(join(paths.events, name)))
    .filter(Boolean);
}
