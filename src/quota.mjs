import { key, readJson } from './storage.mjs';

export const advisoryModes = ['remind', 'default', 'block'];

export const defaults = {
  warnRemaining: 20,
  wrapUpRemaining: 10,
  criticalRemaining: 5,
  activeSeconds: 90,
  idleSeconds: 360,
  nearLimitSeconds: 45,
  retentionDays: 14,
  codexExecutable: null,
  notifications: true,
  advisoryMode: 'default',
};

export function readSettings(path) {
  const settings = { ...defaults, ...readJson(path) };
  const { criticalRemaining, wrapUpRemaining, warnRemaining } = settings;
  if (![criticalRemaining, wrapUpRemaining, warnRemaining].every(Number.isFinite)
    || !(0 <= criticalRemaining && criticalRemaining < wrapUpRemaining
      && wrapUpRemaining < warnRemaining && warnRemaining <= 100)) {
    throw new Error('Thresholds must satisfy 0 <= criticalRemaining < wrapUpRemaining < warnRemaining <= 100.');
  }
  for (const field of ['activeSeconds', 'idleSeconds', 'nearLimitSeconds']) {
    if (!Number.isInteger(settings[field]) || settings[field] < 15 || settings[field] > 3600) {
      throw new Error(`${field} must be an integer from 15 through 3600.`);
    }
  }
  if (!Number.isInteger(settings.retentionDays) || settings.retentionDays < 1 || settings.retentionDays > 365) {
    throw new Error('retentionDays must be an integer from 1 through 365.');
  }
  if (!advisoryModes.includes(settings.advisoryMode)) {
    throw new Error(`advisoryMode must be one of: ${advisoryModes.join(', ')}.`);
  }
  return settings;
}

function normalizeBucket(id, snapshot) {
  const windows = [];
  for (const slot of ['primary', 'secondary']) {
    const window = snapshot?.[slot];
    const used = window?.usedPercent;
    if (!Number.isFinite(used) || used < 0) continue;
    const minutes = window.windowDurationMins;
    const reset = window.resetsAt;
    windows.push({
      slot,
      minutes: Number.isInteger(minutes) && minutes > 0 ? minutes : null,
      remaining: Math.max(0, 100 - used),
      resetsAt: Number.isSafeInteger(reset) && reset > 0 && reset <= 8.64e12 ? reset * 1000 : null,
    });
  }
  return { id, windows };
}

export function normalizeLimits(result) {
  const snapshots = new Map(Object.entries(result?.rateLimitsByLimitId ?? {}));
  const fallback = result?.rateLimits;
  if (fallback) {
    const id = fallback.limitId || 'codex';
    if (!snapshots.has(id)) snapshots.set(id, fallback);
  }
  return [...snapshots].map(([id, snapshot]) => normalizeBucket(id, snapshot));
}

function sharedWindows(status) {
  return status.buckets.find(bucket => bucket.id === 'codex')?.windows ?? [];
}

// Keep a short, in-memory history of account readings. Never infer per-task usage.
export function observeUsage(history, status) {
  const { sampledAt, validUntil, accountKey } = status;
  const last = history.at(-1);
  if (last && (last.accountKey !== accountKey || sampledAt < last.sampledAt || sampledAt >= last.validUntil)) {
    history.length = 0;
  }
  if (status.state !== 'ok' || !accountKey) {
    history.length = 0;
    return;
  }
  const windows = sharedWindows(status);
  while (history.length && sampledAt - history[0].sampledAt > 15 * 60_000) history.shift();
  for (const window of windows) {
    if (!window.minutes || !window.resetsAt || window.resetsAt <= sampledAt) continue;
    let first;
    let count = 1;
    let remaining = window.remaining;
    for (let index = history.length - 1; index >= 0; index--) {
      const previous = history[index];
      const match = previous.windows.find(item => item.minutes === window.minutes && item.resetsAt === window.resetsAt);
      if (!match || match.remaining < remaining) break;
      remaining = match.remaining;
      first = previous;
      count++;
    }
    const drop = Number((remaining - window.remaining).toFixed(2));
    if (count >= 3 && sampledAt - first.sampledAt >= 5 * 60_000 && drop > 0) {
      window.trend = {
        minutes: Math.round((sampledAt - first.sampledAt) / 60_000),
        drop,
      };
    }
  }
  history.push({ sampledAt, validUntil, accountKey, windows });
}

export function assess(status, settings, now = Date.now()) {
  if (status?.state !== 'ok' || !Number.isFinite(status.validUntil) || !Number.isFinite(status.sampledAt)
    || now >= status.validUntil || now < status.sampledAt) return null;
  const windows = sharedWindows(status).filter(window => window.resetsAt === null || now < window.resetsAt);
  return evaluateWindows(windows, settings, status);
}

function evaluateWindows(windows, settings, status) {
  const limiting = windows.reduce((lowest, window) => !lowest || window.remaining < lowest.remaining ? window : lowest, null);
  if (!limiting) return null;
  const remaining = limiting.remaining;
  let level = 'normal';
  if (remaining <= settings.criticalRemaining) level = 'critical';
  else if (remaining <= settings.wrapUpRemaining) level = 'low';
  else if (remaining <= settings.warnRemaining) level = 'warn';
  return { level, limiting, windows, sampledAt: status.sampledAt, plan: status.plan };
}

export function windowLabel(minutes) {
  if (minutes === 300) return '5-hour';
  if (minutes === 10080) return 'weekly';
  return minutes ? `${minutes}-minute` : 'unspecified';
}

const RESET_DRIFT_MS = 120_000;

export function muteId(accountKey, window) {
  if (!accountKey || !window?.resetsAt || !window.minutes) return null;
  return key('mute-window', accountKey, window.minutes, Math.round(window.resetsAt / 60_000));
}

function isRuleActive(entry, window, now) {
  if (typeof entry === 'number') {
    return now < entry && Math.abs(entry - window.resetsAt) <= RESET_DRIFT_MS;
  }
  if (!entry || typeof entry !== 'object') return false;
  if (!Number.isFinite(entry.until) || now >= entry.until) return false;
  if (Number.isFinite(entry.reset) && Math.abs(entry.reset - window.resetsAt) > RESET_DRIFT_MS) return false;
  return true;
}

export function isGuardPaused(mute, accountKey, window, now = Date.now()) {
  const id = muteId(accountKey, window);
  if (!id || !mute) return false;
  if (mute.id === id) return now < window.resetsAt;
  if (isRuleActive(mute.windows?.[id], window, now)) return true;
  return isRuleActive(mute.paused?.[id], window, now);
}

export function isAlertMuted(mute, accountKey, window, now = Date.now()) {
  if (isGuardPaused(mute, accountKey, window, now)) return true;
  const id = muteId(accountKey, window);
  return Boolean(id && isRuleActive(mute?.alerts?.[id], window, now));
}

export function isMuted(mute, accountKey, window, now = Date.now()) {
  return isGuardPaused(mute, accountKey, window, now);
}

export function alertDecision(decision, settings, accountKey, mutePath, now = Date.now(), scope = 'desktop') {
  if (!decision) return null;
  let mute;
  try {
    mute = readJson(mutePath);
  } catch {
    // An unreadable preference must not suppress quota warnings.
    return decision;
  }
  if (!mute) return decision;
  const check = scope === 'hook' ? isGuardPaused : isAlertMuted;
  const eligible = decision.windows.filter(window => !check(mute, accountKey, window, now));
  return evaluateWindows(eligible, settings, decision);
}

export function quotaSummary(decision) {
  const plan = /^[a-z0-9_-]{1,32}$/i.test(decision.plan ?? '') ? ` (${decision.plan})` : '';
  const windows = decision.windows.map(window => {
    const reset = window.resetsAt ? new Date(window.resetsAt).toISOString() : 'unknown';
    return `${windowLabel(window.minutes)} window: ${window.remaining}% remaining, reset ${reset}.`;
  });
  return `Codex Quota Guard${plan} sampled ${new Date(decision.sampledAt).toISOString()}. ${windows.join(' ')}`;
}

export function advisory(decision, event, mode = 'default') {
  const info = [quotaSummary(decision)];
  const changes = decision.windows.filter(window => window.trend)
    .map(({ minutes, trend }) => `${windowLabel(minutes)}: down ${trend.drop} percentage points over ~${trend.minutes} min`);
  info.push(changes.length ? `Account-wide changes (may include other sessions): ${changes.join(', ')}.`
    : 'Recent usage trend unknown.');
  if (event === 'PostToolUse') {
    if (mode === 'remind') {
      if (decision.level === 'critical') {
        info.push('[Quota Guard - Critical Quota] An interruption may be imminent. Keep work in a recoverable state if possible.');
      }
    } else if (mode === 'block') {
      if (decision.level === 'low') {
        info.push('[Quota Guard - Low Quota] The user prefers landing at a clean, recoverable checkpoint over risking an abrupt mid-turn cutoff. Avoid starting new major phases or broad work; finish only the current small, coherent step and prepare to wrap up. When wrapping up, briefly note that you received a Quota Guard alert (with remaining quota), explain your wrap-up plan, and summarize completed work, unfinished steps, running tasks and how to resume.');
      } else if (decision.level === 'critical') {
        info.push('[Quota Guard - Critical Quota] Quota is critically low and the session may stop abruptly without a handoff. Unless the user explicitly asked in this turn to push through low quota, stop starting new work or non-essential tool calls, finish only minimal cleanup for a safe state, and end this turn now. In your handoff, state that you received a Quota Guard alert (with remaining quota and reset time), what wrap-up cleanup you performed, completed work, unfinished steps, running tasks and how to resume.');
      }
    } else {
      if (decision.level === 'low') {
        info.push('[Quota Guard - Low Quota] Avoid starting new major phases or broad work. Focus on landing the current work at a clean, recoverable checkpoint based on remaining work, reset time and usage trend. For longer tasks, a brief progress update can help the user resume if interrupted. When you begin wrapping up because of quota, briefly tell the user you received a Quota Guard alert (with remaining quota) and how you plan to wrap up.');
      } else if (decision.level === 'critical') {
        info.push('[Quota Guard - Critical Quota] An interruption may be imminent. Prioritize wrapping up at a safe, recoverable checkpoint. Avoid starting new steps; only finish minimal remaining work if the current goal is nearly complete, otherwise pause cleanly. When wrapping up or pausing because of quota, briefly tell the user you received a Quota Guard alert (with remaining quota and reset time), state your wrap-up plan or current checkpoint, and summarize completed work, unfinished steps, running tasks and how to resume.');
      }
    }
  }
  return info.join(' ');
}
