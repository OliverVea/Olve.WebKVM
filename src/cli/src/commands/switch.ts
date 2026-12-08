import {
  machinesList,
  switchesCreate,
  switchesDelete,
  switchesUpdate,
  type KvmSwitch,
  type SwitchSettings,
} from '@api/index';
import { call } from '../api';
import { UsageError } from '../errors';
import { inputsCell } from '../format';
import { table } from '../output';
import type { Command, CommandContext } from '../registry';
import { listSwitches, parseLabels, resolveInput, resolveSwitch } from '../resolve';
import { requestSwitch } from '../requests';
import { switchSignalLines } from '../signal';

const WAIT_HELP = `  --wait            Wait until the switch shows the input (exit 0), or the request failed or a newer one
                    replaced it (exit 1); without it, print the request id once it is accepted
  --timeout <d>     How long --wait waits (default 30s; exit 124)`;

function switchRows(switches: readonly KvmSwitch[]): string[] {
  return table(
    ['KEY', 'NAME', 'STATE', 'INPUT', 'INPUTS', 'OUTPUT'],
    switches.map((s) => [
      s.key,
      s.name,
      s.state,
      s.activeInput === null ? '-' : String(s.activeInput),
      inputsCell(s),
      s.output,
    ]),
  );
}

async function list(ctx: CommandContext): Promise<void> {
  const switches = await listSwitches(ctx);
  ctx.out.emit(switches, () => {
    if (!switches.length) ctx.out.line('No switches.');
    else ctx.out.lines(switchRows(switches));
  });
}

async function to(ctx: CommandContext): Promise<void> {
  const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
  await requestSwitch(ctx, sw, resolveInput(sw, ctx.args.operand(1)!));
}

function bool(text: string, option: string): boolean {
  if (text === 'true') return true;
  if (text === 'false') return false;
  throw new UsageError(`'--${option}' takes true or false, not '${text}'.`);
}

function inputCount(text: string | undefined): number | undefined {
  if (text === undefined) return undefined;
  const n = Number(text);
  if (!Number.isInteger(n) || n < 1 || n > 4)
    throw new UsageError(`'--inputs' takes 1 to 4, not '${text}'.`);
  return n;
}

export const switchCommands: Command[] = [
  {
    noun: 'switch',
    verb: 'list',
    summary: 'Every switch: state, active input, each input and its source, the output',
    async run(ctx) {
      await list(ctx);
    },
  },
  {
    noun: 'switches',
    summary: 'The same as `wkvm switch list`',
    async run(ctx) {
      await list(ctx);
    },
  },
  {
    noun: 'switch',
    verb: 'get',
    operands: 1,
    summary: 'One switch, with its HDMI signal: wkvm switch get <switch>',
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      const machines = sw.signalCheck
        ? await call(machinesList({ client: ctx.api }))
        : [];
      ctx.out.emit(sw, () =>
        ctx.out.lines([...switchRows([sw]), '', ...switchSignalLines(sw, machines)]),
      );
    },
  },
  {
    noun: 'switch',
    verb: 'to',
    operands: 2,
    flags: ['wait'],
    options: ['timeout'],
    summary:
      'Change a switch to an input (its number or label): wkvm switch to <switch> <input>',
    detail: `wkvm switch to <switch> <input> [--wait [--timeout 30s]]
wkvm switch <switch> <input>            (the same, when <switch> is not a verb of wkvm switch)

  Asks the switch to change to the input: its number, or its label on that switch.
${WAIT_HELP}

  A switch that is off, starting or unreachable is refused at once (exit 1, with its tag);
  with --wait a starting one (about 3 s) is tried again.`,
    async run(ctx) {
      await to(ctx);
    },
  },
  {
    noun: 'switch',
    operands: 2,
    flags: ['wait'],
    options: ['timeout'],
    summary: 'Change a switch to an input: wkvm switch <switch> <input> [--wait]',
    async run(ctx) {
      await to(ctx);
    },
  },
  {
    noun: 'switch',
    verb: 'add',
    operands: 1,
    flags: ['reads-state'],
    options: ['name', 'inputs', 'address', 'label'],
    summary:
      'Add an ESPHome switch: wkvm switch add <key> --name <n> --inputs <1-4> --address <url>',
    detail: `wkvm switch add <key> --name <name> --inputs <1-4> --address <http://...> [--reads-state] [--label <input>=<text> ...]

  Adds a switch whose XIAO runs ESPHome; a device switch comes from \`wkvm device add\`.
  --reads-state     Its XIAO reads the switch's status lines (state and active input)
  --label 1=Work    An input's label; repeat for more`,
    async run(ctx) {
      const name = ctx.args.option('name');
      const count = inputCount(ctx.args.option('inputs'));
      const address = ctx.args.option('address');
      if (!name || !count || !address)
        throw new UsageError('`wkvm switch add` needs --name, --inputs and --address.');
      const created = await call(
        switchesCreate({
          client: ctx.api,
          headers: { 'Idempotency-Key': crypto.randomUUID() },
          body: {
            key: ctx.args.operand(0)!,
            name,
            inputCount: count,
            readsState: ctx.args.flag('reads-state'),
            connection: { address },
            labels: parseLabels(ctx.args.options('label')),
          },
        }),
      );
      ctx.out.emit(created, () =>
        ctx.out.line(`Added ${created.key} (${created.state}).`),
      );
    },
  },
  {
    noun: 'switch',
    verb: 'set',
    operands: 1,
    flags: ['clear-labels'],
    options: ['key', 'name', 'inputs', 'address', 'reads-state', 'label'],
    summary: "Change a switch's settings; what isn't given is kept",
    detail: `wkvm switch set <switch> [--key ...] [--name ...] [--inputs 1-4] [--address <url>] [--reads-state true|false]
                         [--label <input>=<text> ...] [--clear-labels]

  Reads the switch and replaces its settings with what is given; --label replaces every label.`,
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      const labels = ctx.args.options('label');
      const readsState = ctx.args.option('reads-state');
      const address = ctx.args.option('address');
      const body: SwitchSettings = {
        key: ctx.args.option('key') ?? sw.key,
        name: ctx.args.option('name') ?? sw.name,
        inputCount: inputCount(ctx.args.option('inputs')) ?? sw.inputCount,
        readsState:
          readsState === undefined ? sw.readsState : bool(readsState, 'reads-state'),
        ...(address ? { connection: { address } } : {}),
        ...(ctx.args.flag('clear-labels')
          ? { labels: [] }
          : labels.length
            ? { labels: parseLabels(labels) }
            : {}),
      };
      const updated = await call(
        switchesUpdate({ client: ctx.api, path: { id: sw.id }, body }),
      );
      ctx.out.emit(updated, () => ctx.out.line(`Saved ${updated.key}.`));
    },
  },
  {
    noun: 'switch',
    verb: 'remove',
    operands: 1,
    summary: 'Remove a switch (its waiting requests fail; machines and presets drop it)',
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      await call(switchesDelete({ client: ctx.api, path: { id: sw.id } }));
      ctx.out.emit({ id: sw.id, key: sw.key }, () => ctx.out.line(`Removed ${sw.key}.`));
    },
  },
];
