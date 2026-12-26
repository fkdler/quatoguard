import { readJson } from './storage.mjs';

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

export function quotaSummary(decision) {
  const plan = /^[a-z0-9_-]{1,32}$/i.test(decision.plan ?? '') ? ` (${decision.plan})` : '';
  const windows = decision.windows.map(window => {
    const reset = window.resetsAt ? new Date(window.resetsAt).toISOString() : 'unknown';
    return `${windowLabel(window.minutes)} window: ${window.remaining}% remaining, reset ${reset}.`;
  });
  return `Codex Quota Guard${plan} sampled ${new Date(decision.sampledAt).toISOString()}. ${windows.join(' ')}`;
}

export function advisory(decision, event) {
  const info = [quotaSummary(decision)];
  const changes = decision.windows.filter(window => window.trend)
    .map(({ minutes, trend }) => `${windowLabel(minutes)}: down ${trend.drop} percentage points over ~${trend.minutes} min`);
  info.push(changes.length ? `Account-wide changes (may include other sessions): ${changes.join(', ')}.`
    : 'Recent usage trend unknown.');
  if (event === 'PostToolUse') {
    if (decision.level === 'low') {
      info.push('[Quota Guard - Low Quota] The user prefers landing at a clean, recoverable checkpoint over risking an abrupt mid-turn cutoff. Based on the remaining quota and usage trend above, decide what small, coherent piece of current work you can safely finish now, and avoid starting new major phases or broad work. In your next user-facing update or reply, briefly mention the remaining quota and your wrap-up plan (what you will finish now vs. leave for later). When you wrap up, summarize completed work, unfinished steps, any running tasks, and how to resume.');
    } else if (decision.level === 'critical') {
      info.push('[Quota Guard - Critical Quota] Quota is critically low or exhausted and the session may stop abruptly without a handoff. Unless the user explicitly asked in this turn to push through low quota, stop starting new work or non-essential tool calls, finish only minimal cleanup for a safe state, and end this turn with a clear handoff (remaining quota and reset time, completed work, unfinished steps, any running tasks, and how to resume).');
    }
  }
  return info.join(' ');
}
