import { mkdirSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { advisory, assess, readSettings } from './quota.mjs';
import { key, listFiles, readJson, writeJson } from './storage.mjs';

export const events = ['UserPromptSubmit', 'PostToolUse', 'Stop', 'Interrupt', 'SubagentStart', 'SubagentStop'];
const advisoryEvents = new Set(['UserPromptSubmit', 'PostToolUse']);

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
  const decision = assess(status, readSettings(paths.settings), now);
  if (!decision || decision.level === 'normal') return;
  const { level, limiting } = decision;
  // A long turn can pass several useful checkpoints within the same critical band.
  const milestone = level === 'critical' ? [0, 1, 3].find(value => limiting.remaining <= value) : undefined;
  const id = key(sessionId, turnId, status.accountKey, level, limiting.minutes, limiting.resetsAt, milestone);
  mkdirSync(paths.notices, { recursive: true, mode: 0o700 });
  try {
    writeFileSync(join(paths.notices, `${id}.json`), '', { flag: 'wx', mode: 0o600 });
  } catch (error) {
    if (error.code === 'EEXIST') return;
    throw error;
  }
  return { hookSpecificOutput: { hookEventName: event, additionalContext: advisory(decision, event) } };
}

export function recoveryEvents(paths, sessionId) {
  const prefix = sessionId ? `${key(sessionId)}-` : '';
  return listFiles(paths.events).filter(name => name.startsWith(prefix) && /^[a-f0-9]{64}-\d+-[a-f0-9-]{36}\.json$/.test(name))
    .sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]))
    .slice(0, 200)
    .map(name => readJson(join(paths.events, name)))
    .filter(Boolean);
}
