import { join } from 'node:path';
import { events } from './hooks.mjs';
import { defaults } from './quota.mjs';
import { readJson, writeJson } from './storage.mjs';

export function configureHooks(codexHome, paths, entry, install) {
  const file = join(codexHome, 'hooks.json');
  const previous = readJson(file);
  const config = previous ?? {};
  if (typeof config !== 'object' || Array.isArray(config)) throw new Error('hooks.json must contain an object.');
  const hooks = config.hooks ?? {};
  if (typeof hooks !== 'object' || Array.isArray(hooks)) throw new Error('hooks.json has an invalid hooks field.');
  if (!config.hooks && events.some(event => Object.hasOwn(config, event))) {
    throw new Error('Move existing event groups under the hooks field before installing.');
  }
  const args = [process.execPath, entry, 'hook', codexHome];
  const quoteSh = value => `'${value.replaceAll("'", "'\\''")}'`;
  const quotePowerShell = value => `'${value.replaceAll("'", "''")}'`;
  const command = args.map(quoteSh).join(' ');
  const commandWindows = `& ${args.map(quotePowerShell).join(' ')}`;
  let changed = false;
  for (const event of events) {
    const groups = hooks[event] ?? [];
    if (!Array.isArray(groups)) throw new Error(`Invalid hook groups for ${event}.`);
    const owned = handler => handler?.type === 'command' && handler.command === command
      && handler.commandWindows === commandWindows;
    if (install) {
      if (!groups.some(group => group?.hooks?.some(owned))) {
        hooks[event] = [...groups, { hooks: [{ type: 'command', command, commandWindows, timeout: 1 }] }];
        changed = true;
      }
    } else if (groups.some(group => group?.hooks?.some(owned))) {
      hooks[event] = groups.flatMap(group => {
        if (!group?.hooks?.some(owned)) return [group];
        const remaining = group.hooks.filter(handler => !owned(handler));
        return remaining.length ? [{ ...group, hooks: remaining }] : [];
      });
      if (!hooks[event].length) delete hooks[event];
      changed = true;
    }
  }
  if (install && readJson(paths.settings) === null) writeJson(paths.settings, defaults);
  if (changed) writeJson(file, { ...config, hooks });
  return file;
}
