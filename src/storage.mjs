import { createHash, randomUUID } from 'node:crypto';
import { mkdirSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

export function readJson(path) {
  try {
    return JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    return null;
  }
}

export function writeJson(path, value) {
  mkdirSync(dirname(path), { recursive: true, mode: 0o700 });
  const temporary = `${path}.${randomUUID()}.tmp`;
  try {
    writeFileSync(temporary, `${JSON.stringify(value, null, 2)}\n`, { flag: 'wx', mode: 0o600 });
    renameSync(temporary, path);
  } finally {
    rmSync(temporary, { force: true });
  }
}

export function listFiles(folder) {
  try {
    return readdirSync(folder, { withFileTypes: true }).filter(file => file.isFile()).map(file => file.name);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    return [];
  }
}

export function key(...parts) {
  return createHash('sha256').update(JSON.stringify(parts)).digest('hex');
}

export function statePaths(codexHome) {
  const root = join(codexHome, 'quota-guard');
  return {
    root,
    settings: join(root, 'settings.json'),
    status: join(root, 'status.json'),
    mute: join(root, 'mute.json'),
    alerts: join(root, 'alerts.json'),
    activity: join(root, 'activity.json'),
    registration: join(root, 'task.json'),
    pipe: `\\\\.\\pipe\\codex-quota-guard-${key(root.toLowerCase()).slice(0, 32)}`,
    events: join(root, 'events'),
    notices: join(root, 'notices'),
  };
}
