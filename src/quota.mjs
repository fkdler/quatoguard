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

export function assess(status, settings, now = Date.now()) {
  if (status?.state !== 'ok' || now >= status.validUntil || now < status.sampledAt) return null;
  const windows = status.buckets.find(bucket => bucket.id === 'codex')?.windows ?? [];
  const limiting = windows.filter(window => window.resetsAt === null || now < window.resetsAt)
    .reduce((lowest, window) => !lowest || window.remaining < lowest.remaining ? window : lowest, null);
  if (!limiting) return null;
  const remaining = limiting.remaining;
  let level = 'normal';
  if (remaining <= settings.criticalRemaining) level = 'critical';
  else if (remaining <= settings.wrapUpRemaining) level = 'wrap-up';
  else if (remaining <= settings.warnRemaining) level = 'warn';
  return { level, limiting };
}

export function windowLabel(minutes) {
  if (minutes === 300) return '5-hour';
  if (minutes === 10080) return 'weekly';
  return minutes ? `${minutes}-minute` : 'quota';
}

export function advisory(decision) {
  const { level, limiting } = decision;
  const reset = limiting.resetsAt ? ` Reset at ${new Date(limiting.resetsAt).toISOString()}.` : '';
  const head = `Codex Quota Guard: ${limiting.remaining}% remains in the ${windowLabel(limiting.minutes)} window.${reset}`;
  if (level === 'warn') {
    return `${head} Finish a small verifiable step. Defer new long-running work and new subagents.`;
  }
  return `${head} At the next safe boundary, stop expanding the task. Preserve current edits and report completed work, remaining work, verification, and the exact next step in your final reply. Then end this turn. Leave any in-flight external work documented.`;
}
