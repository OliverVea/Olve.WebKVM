import {
  machinesList,
  presetsList,
  switchesList,
  type KvmSwitch,
  type Machine,
  type Preset,
  type SwitchTarget,
} from '@api/index';
import { call } from './api';
import { CliError, UsageError } from './errors';
import type { CommandContext } from './registry';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const listSwitches = (ctx: CommandContext): Promise<KvmSwitch[]> =>
  call(switchesList({ client: ctx.api }));

/** A switch by its key (or id). */
export function findSwitch(switches: readonly KvmSwitch[], text: string): KvmSwitch {
  const found = switches.find((s) => s.key === text || s.id === text);
  if (!found)
    throw new CliError(
      `No switch '${text}'. The switches: ${switches.map((s) => s.key).join(', ') || '(none)'}.`,
    );
  return found;
}

export async function resolveSwitch(
  ctx: CommandContext,
  text: string,
): Promise<KvmSwitch> {
  return findSwitch(await listSwitches(ctx), text);
}

/** An input by its number or its label on the switch (any case). */
export function resolveInput(sw: KvmSwitch, text: string): number {
  if (/^\d+$/.test(text)) {
    const n = Number(text);
    if (n < 1 || n > sw.inputCount)
      throw new UsageError(`'${sw.key}' has inputs 1 to ${sw.inputCount}, not ${n}.`);
    return n;
  }
  const lower = text.toLowerCase();
  const found = sw.inputs.find((i) => i.label?.toLowerCase() === lower);
  if (!found) {
    const labels = sw.inputs.filter((i) => i.label).map((i) => `${i.input} ${i.label}`);
    throw new UsageError(
      `'${sw.key}' has no input labelled '${text}'${labels.length ? ` (${labels.join(', ')})` : ''}.`,
    );
  }
  return found.input;
}

/** A machine or preset by its name (any case) or id. */
function byName<T extends { id: string; name: string }>(
  items: readonly T[],
  text: string,
  what: string,
): T {
  const lower = text.toLowerCase();
  const found = items.find((i) => i.id === text || i.name.toLowerCase() === lower);
  if (!found)
    throw new CliError(
      `No ${what} '${text}'. The ${what}s: ${items.map((i) => i.name).join(', ') || '(none)'}.`,
    );
  return found;
}

export async function resolveMachine(
  ctx: CommandContext,
  text: string,
): Promise<Machine> {
  return byName(await call(machinesList({ client: ctx.api })), text, 'machine');
}

export async function resolvePreset(ctx: CommandContext, text: string): Promise<Preset> {
  return byName(await call(presetsList({ client: ctx.api })), text, 'preset');
}

/** `--input <switch>=<input>` values, resolved against the switches. */
export function parseTargets(
  values: readonly string[],
  switches: readonly KvmSwitch[],
): SwitchTarget[] {
  return values.map((value) => {
    const eq = value.indexOf('=');
    if (eq <= 0 || eq === value.length - 1)
      throw new UsageError(
        `'--input' takes <switch>=<input>, e.g. desk-kvm=2, not '${value}'.`,
      );
    const sw = findSwitch(switches, value.slice(0, eq));
    return { switchId: sw.id, input: resolveInput(sw, value.slice(eq + 1)) };
  });
}

/** `--label <input>=<text>` values: the input as a number. */
export function parseLabels(
  values: readonly string[],
): { input: number; label: string }[] {
  return values.map((value) => {
    const match = /^(\d+)=(.+)$/.exec(value);
    if (!match)
      throw new UsageError(
        `'--label' takes <input>=<text>, e.g. 1=Work PC, not '${value}'.`,
      );
    return { input: Number(match[1]), label: match[2]! };
  });
}

export const isUuid = (text: string): boolean => UUID.test(text);
