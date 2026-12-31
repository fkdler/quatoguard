import { execFile } from 'node:child_process';
import { once } from 'node:events';
import { rmSync, statSync } from 'node:fs';
import { createServer } from 'node:net';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { readQuota } from './app-server.mjs';
import { alertDecision, assess, observeUsage, quotaSummary, readSettings } from './quota.mjs';
import { listFiles, readJson, writeJson } from './storage.mjs';

export async function sample(codexHome, paths, settings, failures = 0, signal) {
  let result;
  try {
    result = await readQuota({ codexHome, executable: settings.codexExecutable, signal });
  } catch (error) {
    if (signal?.aborted) throw error;
    result = { state: 'error', reason: error.message };
    if (error.category) result.category = error.category;
    if (error.codexSource) result.codexSource = error.codexSource;
  }
  const sampledAt = Date.now();
  const recent = readJson(paths.activity)?.at;
  const interval = sampledAt - recent < settings.idleSeconds * 1000 ? settings.activeSeconds : settings.idleSeconds;
  const status = { ...result, sampledAt, validUntil: sampledAt + 2 * interval * 1000 };
  const decision = assess(status, settings, sampledAt);
  let delay = interval;
  if (status.state !== 'ok') {
    delay = Math.max(interval, Math.min(900, 90 * 2 ** Math.min(failures, 4)));
  } else if (decision && decision.level === 'critical') {
    delay = Math.min(interval, Math.max(15, Math.floor(settings.nearLimitSeconds / 2)));
  } else if (decision && decision.level !== 'normal') {
    delay = Math.min(interval, settings.nearLimitSeconds);
  }
  for (const bucket of status.buckets ?? []) {
    for (const window of bucket.windows) {
      if (window.resetsAt > sampledAt) {
        delay = Math.min(delay, Math.max(15, Math.ceil((window.resetsAt - sampledAt) / 1000)));
      }
    }
  }
  status.validUntil = sampledAt + 2 * delay * 1000;
  return { status, decision, delay };
}

function notify(decision) {
  const script = `
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $notice = New-Object System.Windows.Forms.NotifyIcon
    try {
      $notice.Icon = [System.Drawing.SystemIcons]::Information
      $notice.Visible = $true
      $notice.ShowBalloonTip(5000, 'Codex Quota Guard', $env:QUOTA_GUARD_NOTICE, 'Warning')
      Start-Sleep -Seconds 6
    } finally { $notice.Dispose() }
  `;
  execFile('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
    env: { ...process.env, QUOTA_GUARD_NOTICE: quotaSummary(decision) },
    windowsHide: true,
    timeout: 10_000,
  }, error => {
    if (error) process.stderr.write('Could not show the Windows quota notification.\n');
  });
}

function prune(paths, retentionDays, now) {
  const cutoff = now - retentionDays * 86_400_000;
  const patterns = [
    [paths.events, /^[a-f0-9]{64}-\d+-[a-f0-9-]{36}\.json$/],
    [paths.notices, /^[a-f0-9]{64}\.json$/],
  ];
  for (const [folder, pattern] of patterns) {
    for (const file of listFiles(folder)) {
      if (!pattern.test(file)) continue;
      const path = join(folder, file);
      if (statSync(path, { throwIfNoEntry: false })?.mtimeMs < cutoff) rmSync(path, { force: true });
    }
  }
}

const ALERT_DRIFT_MS = 120_000;

function readAlerts(path) {
  try {
    const saved = readJson(path);
    return Array.isArray(saved) ? saved : [];
  } catch {
    return [];
  }
}

function isFreshAlert(entry, now) {
  if (!entry || typeof entry !== 'object' || !Number.isFinite(entry.at)) return false;
  if (now - entry.at > 14 * 86_400_000) return false;
  if (Number.isFinite(entry.resetsAt)) return entry.resetsAt > now - ALERT_DRIFT_MS;
  return now - entry.at < (entry.minutes ?? 300) * 60_000;
}

function sameAlert(entry, accountKey, eligible) {
  const { level, limiting } = eligible;
  if ((entry.accountKey ?? null) !== (accountKey ?? null)) return false;
  if (entry.level !== level) return false;
  if ((entry.minutes ?? null) !== (limiting.minutes ?? null)) return false;
  if (Number.isFinite(entry.resetsAt) && Number.isFinite(limiting.resetsAt)) {
    return Math.abs(entry.resetsAt - limiting.resetsAt) <= ALERT_DRIFT_MS;
  }
  return (entry.resetsAt ?? null) === (limiting.resetsAt ?? null);
}

export function shouldNotify(paths, status, decision, eligible, settings, now = Date.now()) {
  if (status?.state !== 'ok' || !decision) return false;
  const saved = readAlerts(paths.alerts);
  const active = saved.filter(entry => isFreshAlert(entry, now));
  const accountKey = status.accountKey ?? null;
  if (decision.level === 'normal') {
    const remaining = active.filter(entry => (entry.accountKey ?? null) !== accountKey);
    if (remaining.length !== saved.length) writeJson(paths.alerts, remaining);
    return false;
  }
  if (!eligible || eligible.level === 'normal' || !settings.notifications) {
    if (active.length !== saved.length) writeJson(paths.alerts, active);
    return false;
  }
  if (active.some(entry => sameAlert(entry, accountKey, eligible))) {
    if (active.length !== saved.length) writeJson(paths.alerts, active);
    return false;
  }
  active.push({
    accountKey,
    level: eligible.level,
    minutes: eligible.limiting.minutes ?? null,
    resetsAt: eligible.limiting.resetsAt ?? null,
    at: now,
  });
  writeJson(paths.alerts, active);
  return true;
}

export async function runMonitor(codexHome, paths, signal, onUpdate) {
  if (process.platform !== 'win32') throw new Error('The first background monitor targets Windows.');
  // The pipe is a process lock. It never accepts commands or returns account data.
  const lock = createServer(socket => socket.destroy());
  lock.listen(paths.pipe);
  try {
    await once(lock, 'listening');
  } catch (error) {
    if (error.code === 'EADDRINUSE') throw new Error('Quota Guard is already running for this Codex home.');
    throw error;
  }
  let failures = 0;
  let nextPrune = 0;
  const history = [];
  try {
    let delay = 0;
    while (!signal.aborted) {
      await sleep(delay * 1000, undefined, { signal });
      try {
        const settings = readSettings(paths.settings);
        const update = await sample(codexHome, paths, settings, failures, signal);
        observeUsage(history, update.status);
        writeJson(paths.status, update.status);
        delay = update.delay;
        failures = update.status.state === 'ok' ? 0 : failures + 1;
        const { decision, status } = update;
        const eligible = alertDecision(decision, settings, status.accountKey, paths.mute, status.sampledAt, 'desktop');
        const alert = shouldNotify(paths, status, decision, eligible, settings, status.sampledAt);
        if (onUpdate) onUpdate(status, decision, alert, settings, eligible);
        else if (alert) notify(eligible);
        if (status.sampledAt >= nextPrune) {
          prune(paths, settings.retentionDays, status.sampledAt);
          nextPrune = status.sampledAt + 86_400_000;
        }
        // Recheck activity while idle so a newly opened chat doesn't wait the whole idle interval.
        const due = Date.now() + delay * 1000;
        while (delay > 15 && failures === 0) {
          await sleep(15_000, undefined, { signal });
          const activity = readJson(paths.activity)?.at;
          const activeDue = activity > status.sampledAt ? status.sampledAt + settings.activeSeconds * 1000 : due;
          delay = Math.max(0, Math.ceil((Math.min(due, activeDue) - Date.now()) / 1000));
        }
      } catch (error) {
        if (signal.aborted) break;
        process.stderr.write(`Quota Guard monitor: ${error.message}\n`);
        delay = 90;
      }
    }
  } catch (error) {
    if (!signal.aborted) throw error;
  } finally {
    lock.close();
  }
}
