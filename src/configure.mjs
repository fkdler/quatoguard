import { join } from 'node:path';
import { events } from './hooks.mjs';
import { defaults } from './quota.mjs';
import { readJson, writeJson } from './storage.mjs';

function hookCommand(node, entry, codexHome) {
  const args = [node, entry, 'hook', codexHome];
  const quoteSh = value => `'${value.replaceAll("'", "'\\''")}'`;
  const quotePowerShell = value => `'${value.replaceAll("'", "''")}'`;
  const command = args.map(quoteSh).join(' ');
  const commandWindows = `& ${args.map(quotePowerShell).join(' ')}`;
  return { type: 'command', command, commandWindows, timeout: 1 };
}

export function configureHooks(codexHome, paths, entry, install, previousCommand) {
  const file = join(codexHome, 'hooks.json');
  const previous = readJson(file);
  const config = previous ?? {};
  if (typeof config !== 'object' || Array.isArray(config)) throw new Error('hooks.json must contain an object.');
  const hooks = config.hooks ?? {};
  if (typeof hooks !== 'object' || Array.isArray(hooks)) throw new Error('hooks.json has an invalid hooks field.');
  if (!config.hooks && events.some(event => Object.hasOwn(config, event))) {
    throw new Error('Move existing event groups under the hooks field before installing.');
  }
  const current = hookCommand(process.execPath, entry, codexHome);
  const old = previousCommand && hookCommand(previousCommand.node, previousCommand.entry, codexHome);
  const matches = (handler, target) => handler?.type === 'command'
    && handler.command === target.command && handler.commandWindows === target.commandWindows;
  const remove = handler => (!install && matches(handler, current))
    || (old && matches(handler, old) && !matches(handler, current));
  let changed = false;
  for (const event of events) {
    const groups = hooks[event] ?? [];
    if (!Array.isArray(groups)) throw new Error(`Invalid hook groups for ${event}.`);
    const next = groups.flatMap(group => {
      if (!group?.hooks?.some(remove)) return [group];
      const remaining = group.hooks.filter(handler => !remove(handler));
      return remaining.length ? [{ ...group, hooks: remaining }] : [];
    });
    if (install && !next.some(group => group?.hooks?.some(handler => matches(handler, current)))) {
      next.push({ hooks: [current] });
    }
    if (next.length !== groups.length || next.some((group, index) => group !== groups[index])) {
      if (next.length) hooks[event] = next;
      else delete hooks[event];
      changed = true;
    }
  }
  if (install && readJson(paths.settings) === null) writeJson(paths.settings, defaults);
  if (changed) writeJson(file, { ...config, hooks });
  return file;
}
