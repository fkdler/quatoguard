import { execFile } from 'node:child_process';
import { existsSync, readdirSync, statSync } from 'node:fs';
import { delimiter, extname, isAbsolute, join } from 'node:path';
import { promisify } from 'node:util';

const execute = promisify(execFile);
let cachedDesktop;

function isFile(path) {
  try {
    return statSync(path).isFile();
  } catch {
    return false;
  }
}

async function desktopRoot() {
  // The registered package path changes on Store updates.
  if (cachedDesktop && existsSync(cachedDesktop)) return cachedDesktop;
  if (!process.env.SystemRoot) return null;
  const shell = join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
  const script = '[Console]::OutputEncoding = [Text.Encoding]::UTF8; (Get-AppxPackage -Name OpenAI.Codex).InstallLocation';
  try {
    const { stdout } = await execute(shell, ['-NoProfile', '-NonInteractive', '-Command', script],
      { windowsHide: true, timeout: 5000 });
    cachedDesktop = stdout.trim();
    return cachedDesktop;
  } catch {
    return null;
  }
}

function* extensionBinaries(root, arch) {
  let entries;
  try {
    entries = readdirSync(root, { withFileTypes: true });
  } catch {
    return;
  }
  const folders = entries.filter(entry => entry.isDirectory()
    && /^openai\.chatgpt-\d+\.\d+\.\d+(?:-win32-(?:x64|arm64))?$/i.test(entry.name));
  folders.sort((a, b) => b.name.localeCompare(a.name, 'en', { numeric: true }));
  const platform = arch === 'arm64' ? 'windows-aarch64' : 'windows-x86_64';
  for (const folder of folders) {
    const binary = join(root, folder.name, 'bin', platform, 'codex.exe');
    if (isFile(binary)) yield { source: 'vscode', path: binary };
  }
}

export async function* windowsCandidates({
  searchPath = process.env.PATH, profile = process.env.USERPROFILE, roaming = process.env.APPDATA,
  arch = process.arch, findDesktop = desktopRoot,
} = {}) {
  // Read PATH directly: spreading process.env loses case-insensitive lookup on Windows.
  const folders = new Set((searchPath ?? '').split(delimiter));
  if (roaming && isAbsolute(roaming)) folders.add(join(roaming, 'npm'));
  for (const folder of folders) {
    if (!isAbsolute(folder)) continue;
    const binary = join(folder, 'codex.exe');
    if (isFile(binary)) {
      const bundled = /[\\/]openai\.chatgpt-[^\\/]+[\\/]bin[\\/]windows-[^\\/]+$/i.test(folder);
      yield { source: bundled ? 'vscode' : 'path', path: binary };
    }
    const entry = join(folder, 'node_modules', '@openai', 'codex', 'bin', 'codex.js');
    if (isFile(entry) && isFile(join(folder, 'codex.cmd'))) yield { source: 'npm', path: entry };
  }
  if (profile && isAbsolute(profile)) {
    yield* extensionBinaries(join(profile, '.vscode', 'extensions'), arch);
    yield* extensionBinaries(join(profile, '.vscode-insiders', 'extensions'), arch);
  }
  const root = await findDesktop();
  if (root && isAbsolute(root)) {
    const binary = join(root, 'app', 'resources', 'codex.exe');
    if (isFile(binary)) yield { source: 'desktop', path: binary };
  }
}

export function candidates(executable) {
  if (executable !== null) {
    if (typeof executable !== 'string' || !isAbsolute(executable)
      || ['.cmd', '.bat', '.ps1'].includes(extname(executable).toLowerCase())) {
      throw new Error('codexExecutable must be an absolute path to the Codex executable or npm entry script.');
    }
    return [{ source: 'configured', path: executable }];
  }
  return process.platform === 'win32' ? windowsCandidates() : [{ source: 'path', path: 'codex' }];
}
