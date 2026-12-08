import {
  machinesCreate,
  machinesDelete,
  machinesExpectCurrent,
  machinesUpdate,
  presetsCreate,
  presetsDelete,
  presetsUpdate,
  type Machine,
  type Preset,
  type SwitchTarget,
} from '@api/index';
import { call } from '../api';
import { UsageError } from '../errors';
import { targetsCell } from '../format';
import { table } from '../output';
import type { Command, CommandContext } from '../registry';
import { listSwitches, parseTargets, resolveMachine, resolvePreset } from '../resolve';
import { requestMachine, requestPreset } from '../requests';
import { machineSignalLines } from '../signal';
import { machinesList, presetsList } from '@api/index';

type Set = Machine | Preset;
type Kind = {
  noun: 'machine' | 'preset';
  plural: 'machines' | 'presets';
  what: string;
  list(ctx: CommandContext): Promise<Set[]>;
  resolve(ctx: CommandContext, text: string): Promise<Set>;
  create(ctx: CommandContext, name: string, inputs: SwitchTarget[]): Promise<Set>;
  update(
    ctx: CommandContext,
    id: string,
    name: string,
    inputs: SwitchTarget[],
  ): Promise<Set>;
  remove(ctx: CommandContext, id: string): Promise<void>;
  request(ctx: CommandContext, id: string): Promise<void>;
};

const machine: Kind = {
  noun: 'machine',
  plural: 'machines',
  what: 'A computer wired to switches, and the input it sits on in each',
  list: (ctx) => call(machinesList({ client: ctx.api })),
  resolve: resolveMachine,
  create: (ctx, name, inputs) =>
    call(
      machinesCreate({
        client: ctx.api,
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: { name, inputs },
      }),
    ),
  update: (ctx, id, name, inputs) =>
    call(machinesUpdate({ client: ctx.api, path: { id }, body: { name, inputs } })),
  remove: async (ctx, id) => {
    await call(machinesDelete({ client: ctx.api, path: { id } }));
  },
  request: requestMachine,
};

const preset: Kind = {
  noun: 'preset',
  plural: 'presets',
  what: 'A named set of inputs for some or all switches, applied in one go',
  list: (ctx) => call(presetsList({ client: ctx.api })),
  resolve: resolvePreset,
  create: (ctx, name, inputs) =>
    call(
      presetsCreate({
        client: ctx.api,
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: { name, inputs },
      }),
    ),
  update: (ctx, id, name, inputs) =>
    call(presetsUpdate({ client: ctx.api, path: { id }, body: { name, inputs } })),
  remove: async (ctx, id) => {
    await call(presetsDelete({ client: ctx.api, path: { id } }));
  },
  request: requestPreset,
};

const WAIT = `  --wait          Wait until every switch is done (exit 0), or any failed (exit 1); a switch
                  replaced by a newer request doesn't fail it. Without it, print the request ids.
  --timeout <d>   How long --wait waits (default 30s; exit 124)`;

async function listOf(kind: Kind, ctx: CommandContext): Promise<void> {
  const [items, switches] = await Promise.all([kind.list(ctx), listSwitches(ctx)]);
  ctx.out.emit(items, () => {
    if (!items.length) ctx.out.line(`No ${kind.plural}.`);
    else
      ctx.out.lines(
        table(
          ['NAME', 'INPUTS'],
          items.map((i) => [i.name, targetsCell(i.inputs, switches)]),
        ),
      );
  });
}

/** The inputs from `--input`, or with `--current` (presets) the input each switch shows now. */
async function inputsOf(
  kind: Kind,
  ctx: CommandContext,
  required: boolean,
): Promise<SwitchTarget[] | undefined> {
  const switches = await listSwitches(ctx);
  if (kind === preset && ctx.args.flag('current')) {
    const current = switches
      .filter((s) => s.activeInput !== null)
      .map((s) => ({ switchId: s.id, input: s.activeInput! }));
    if (!current.length)
      throw new UsageError(
        'No switch shows an input now, so --current has nothing to save.',
      );
    return current;
  }
  const values = ctx.args.options('input');
  if (!values.length) {
    if (required)
      throw new UsageError(
        `\`wkvm ${kind.noun} add\` needs --input <switch>=<input> (one per switch).`,
      );
    return undefined;
  }
  return parseTargets(values, switches);
}

function commandsOf(kind: Kind, shortcut: { noun: string; summary: string }): Command[] {
  const n = kind.noun;
  const apply = async (ctx: CommandContext) => {
    const item = await kind.resolve(ctx, ctx.args.operand(0)!);
    await kind.request(ctx, item.id);
  };
  return [
    {
      noun: n,
      verb: 'list',
      summary: `Every ${n} and its inputs (${kind.what.toLowerCase()})`,
      run: (ctx) => listOf(kind, ctx),
    },
    {
      noun: kind.plural,
      summary: `The same as \`wkvm ${n} list\``,
      run: (ctx) => listOf(kind, ctx),
    },
    {
      noun: n,
      verb: 'get',
      operands: 1,
      summary: `One ${n}: wkvm ${n} get <${n}>`,
      async run(ctx) {
        const [item, switches] = await Promise.all([
          kind.resolve(ctx, ctx.args.operand(0)!),
          listSwitches(ctx),
        ]);
        ctx.out.emit(item, () =>
          ctx.out.lines([
            ...table(
              ['NAME', 'INPUTS'],
              [[item.name, targetsCell(item.inputs, switches)]],
            ),
            ...(kind === machine
              ? ['', ...machineSignalLines(item as Machine, switches)]
              : []),
          ]),
        );
      },
    },
    {
      noun: n,
      verb: 'add',
      operands: 1,
      options: ['input'],
      flags: n === 'preset' ? ['current'] : [],
      summary:
        n === 'preset'
          ? 'Add a preset: wkvm preset add <name> (--input <switch>=<input> ... | --current)'
          : 'Add a machine: wkvm machine add <name> --input <switch>=<input> ...',
      async run(ctx) {
        const created = await kind.create(
          ctx,
          ctx.args.operand(0)!,
          (await inputsOf(kind, ctx, true))!,
        );
        ctx.out.emit(created, () => ctx.out.line(`Added ${created.name}.`));
      },
    },
    {
      noun: n,
      verb: 'set',
      operands: 1,
      options: ['name', 'input'],
      flags: n === 'preset' ? ['current'] : ['expect-current', 'clear-expected'],
      summary:
        n === 'preset'
          ? `Rename a preset or replace its inputs: wkvm preset set <preset> [--name ...] [--input <switch>=<input> ...]`
          : `Rename a machine, replace its inputs or its expected signal: wkvm machine set <machine> [--name ...] [--input <switch>=<input> ...] [--expect-current | --clear-expected]`,
      detail:
        n === 'preset'
          ? undefined
          : `wkvm machine set <machine> [--name ...] [--input <switch>=<input> ...] [--expect-current | --clear-expected]

  --expect-current  Expect the signal the machine sends now, on each switch that shows it (its input
                    active, its signal settled); exit 1 when none does. Nothing is pressed.
  --clear-expected  Expect no signal: no switch checks the machine's signal.`,
      async run(ctx) {
        const item = await kind.resolve(ctx, ctx.args.operand(0)!);
        const expectCurrent = n === 'machine' && ctx.args.flag('expect-current');
        const clearExpected = n === 'machine' && ctx.args.flag('clear-expected');
        if (expectCurrent && clearExpected)
          throw new UsageError('Give --expect-current or --clear-expected, not both.');
        const name = ctx.args.option('name');
        const given = await inputsOf(kind, ctx, false);
        let updated: Set = item;
        if (name !== undefined || given !== undefined || !expectCurrent) {
          updated = clearExpected
            ? await call(
                machinesUpdate({
                  client: ctx.api,
                  path: { id: item.id },
                  body: {
                    name: name ?? item.name,
                    inputs: given ?? item.inputs,
                    expectedSignals: [],
                  },
                }),
              )
            : await kind.update(ctx, item.id, name ?? item.name, given ?? item.inputs);
        }
        if (expectCurrent)
          updated = await call(
            machinesExpectCurrent({ client: ctx.api, path: { id: item.id } }),
          );
        ctx.out.emit(updated, () => ctx.out.line(`Saved ${updated.name}.`));
      },
    },
    {
      noun: n,
      verb: 'remove',
      operands: 1,
      summary: `Remove a ${n}`,
      async run(ctx) {
        const item = await kind.resolve(ctx, ctx.args.operand(0)!);
        await kind.remove(ctx, item.id);
        ctx.out.emit({ id: item.id, name: item.name }, () =>
          ctx.out.line(`Removed ${item.name}.`),
        );
      },
    },
    {
      noun: n,
      verb: n === 'machine' ? 'switch' : 'apply',
      operands: 1,
      flags: ['wait'],
      options: ['timeout'],
      summary: shortcut.summary,
      detail: `wkvm ${n} ${n === 'machine' ? 'switch' : 'apply'} <${n}> [--wait [--timeout 30s]]
wkvm ${shortcut.noun} <${n}>   (the same)

  ${shortcut.summary}. Every switch is checked first: if any can't take a request now,
  none is asked (exit 1, a line per refused switch).
${WAIT}`,
      run: apply,
    },
    {
      noun: shortcut.noun,
      operands: 1,
      flags: ['wait'],
      options: ['timeout'],
      summary: shortcut.summary,
      run: apply,
    },
  ];
}

export const machineCommands = commandsOf(machine, {
  noun: 'all',
  summary: 'Switch all here: every switch the machine sits on, to its input',
});

export const presetCommands = commandsOf(preset, {
  noun: 'apply',
  summary: "Apply a preset: each of its switches, to the preset's input",
});
