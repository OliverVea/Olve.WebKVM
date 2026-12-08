import {
  deviceSetupsCancel,
  deviceSetupsConfirm,
  deviceSetupsCreate,
  deviceSetupsGet,
  switchesResetDevice,
  switchesUpdateDevice,
  type DeviceSetup,
} from '@api/index';
import { apiError, call } from '../api';
import { CliError, ExitCode, UsageError } from '../errors';
import { utc } from '../format';
import { table } from '../output';
import type { Command, CommandContext } from '../registry';
import { listSwitches, resolveSwitch } from '../resolve';
import { waitUntil } from '../wait';
import { duration } from '../format';

function setupRows(setup: DeviceSetup): string[] {
  return table(
    ['SETUP', 'KEY', 'STATUS', 'DEVICE', 'EXPIRES'],
    [
      [
        setup.id,
        setup.key,
        setup.status,
        setup.device ? `${setup.device.chip} ${setup.device.firmware}` : '-',
        utc(setup.expiresAt),
      ],
    ],
  );
}

const getSetup = (ctx: CommandContext, id: string) =>
  call(deviceSetupsGet({ client: ctx.api, path: { id } }));

/** Waits until the setup is in one of `statuses`, or has ended otherwise. */
function waitSetup(
  ctx: CommandContext,
  id: string,
  statuses: readonly string[],
  timeoutMs: number,
) {
  return waitUntil(
    ctx,
    timeoutMs,
    (event) => event.type === 'device-setup' && event.id === id,
    async () => {
      const setup = await getSetup(ctx, id);
      return statuses.includes(setup.status) ||
        ['cancelled', 'expired', 'ready'].includes(setup.status)
        ? setup
        : undefined;
    },
  );
}

/** Asks for the code until it matches or the setup is cancelled. */
async function confirmLoop(ctx: CommandContext, id: string): Promise<DeviceSetup> {
  for (;;) {
    const code = (await ctx.prompt('The 6-digit code the device shows: ')).trim();
    const result = await deviceSetupsConfirm({
      client: ctx.api,
      path: { id },
      body: { code },
    });
    if (result.response?.ok) return result.data as DeviceSetup;
    if (result.response?.status === 400) {
      const setup = await getSetup(ctx, id);
      if (setup.status !== 'confirming') return setup;
      ctx.stderr(`Wrong code; ${setup.attemptsLeft} attempt(s) left.`);
      continue;
    }
    if (!result.response) return call(Promise.resolve(result));
    throw apiError(result.response.status, result.response.statusText, result.error);
  }
}

export const deviceCommands: Command[] = [
  {
    noun: 'device',
    verb: 'list',
    summary: "The device switches (WebKVM's own firmware): firmware, update, needs setup",
    async run(ctx) {
      const devices = (await listSwitches(ctx)).filter(
        (s) => s.connection.kind === 'device',
      );
      ctx.out.emit(devices, () => {
        if (!devices.length) ctx.out.line('No device switches.');
        else
          ctx.out.lines(
            table(
              ['KEY', 'STATE', 'FIRMWARE', 'UPDATE', 'NEEDS SETUP'],
              devices.map((s) => {
                const c = s.connection.kind === 'device' ? s.connection : undefined;
                return [
                  s.key,
                  s.state,
                  c?.firmware ?? '-',
                  c?.updateAvailable ?? '-',
                  c?.needsSetup ? 'yes' : 'no',
                ];
              }),
            ),
          );
      });
    },
  },
  {
    noun: 'devices',
    summary: 'The same as `wkvm device list`',
    async run(ctx) {
      await deviceCommands[0]!.run(ctx);
    },
  },
  {
    noun: 'device',
    verb: 'add',
    operands: 1,
    flags: ['reads-state', 'wait'],
    options: ['name', 'inputs', 'switch', 'timeout'],
    summary: 'Set up a XIAO: prints the setup code and link host for its setup page',
    detail: `wkvm device add <key> --name <name> --inputs <1-4> [--reads-state] [--switch <switch>] [--wait]

  Starts a device setup and prints its id, the one-time setup code and the link host, which the
  device's setup page asks for. Finish it with \`wkvm device confirm <setup> <code>\`.
  --switch <switch>  Set up the device of an existing switch (a new or reset XIAO)
  --wait             Wait for the device, ask for the 6-digit code it shows, confirm it and wait
                     until it is ready (--timeout, default 30m)`,
    async run(ctx) {
      const name = ctx.args.option('name');
      const count = Number(ctx.args.option('inputs'));
      if (!name || !Number.isInteger(count) || count < 1 || count > 4)
        throw new UsageError('`wkvm device add` needs --name and --inputs <1-4>.');
      const target = ctx.args.option('switch');
      const switchId = target ? (await resolveSwitch(ctx, target)).id : undefined;
      const issued = await call(
        deviceSetupsCreate({
          client: ctx.api,
          body: {
            key: ctx.args.operand(0)!,
            name,
            inputCount: count,
            readsState: ctx.args.flag('reads-state'),
            switchId,
          },
        }),
      );
      const wait = ctx.args.flag('wait');
      if (!wait || ctx.json) {
        ctx.out.emit(issued, () => {
          ctx.out.line(`Setup ${issued.id}`);
          ctx.out.line(`Setup code: ${issued.setupCode}`);
          ctx.out.line(`Link host:  ${issued.linkHost}`);
          ctx.out.line(
            `Type both into the device's setup page, then: wkvm device confirm ${issued.id} <code>`,
          );
        });
        if (!wait) return;
      } else {
        ctx.stderr(`Setup code: ${issued.setupCode}   Link host: ${issued.linkHost}`);
        ctx.stderr("Type both into the device's setup page; waiting for the device...");
      }
      const timeout = duration(ctx.args.optionOr('timeout', '30m'), 'timeout');
      const confirming = await waitSetup(ctx, issued.id, ['confirming'], timeout);
      if (!confirming) return;
      if (confirming.status !== 'confirming')
        throw new CliError(`The setup ended ${confirming.status}.`);
      if (!ctx.stdinIsTerminal)
        throw new CliError(
          `No terminal to ask for the code: run wkvm device confirm ${issued.id} <code>.`,
        );
      const confirmed = await confirmLoop(ctx, issued.id);
      const ready =
        confirmed.status === 'ready'
          ? confirmed
          : await waitSetup(ctx, issued.id, ['ready'], timeout);
      if (!ready) return;
      if (ready.status !== 'ready') {
        ctx.exitCode = ExitCode.Failure;
        ctx.stderr(`The setup ended ${ready.status}.`);
      }
      ctx.out.emit(ready, () => ctx.out.lines(setupRows(ready)));
    },
  },
  {
    noun: 'device',
    verb: 'setup',
    operands: 1,
    summary: 'A device setup: its status and device',
    async run(ctx) {
      const setup = await getSetup(ctx, ctx.args.operand(0)!);
      ctx.out.emit(setup, () => ctx.out.lines(setupRows(setup)));
    },
  },
  {
    noun: 'device',
    verb: 'confirm',
    operands: 2,
    summary:
      'Confirm a setup with the 6-digit code the device shows: wkvm device confirm <setup> <code>',
    async run(ctx) {
      const setup = await call(
        deviceSetupsConfirm({
          client: ctx.api,
          path: { id: ctx.args.operand(0)! },
          body: { code: ctx.args.operand(1)! },
        }),
      );
      ctx.out.emit(setup, () => ctx.out.lines(setupRows(setup)));
    },
  },
  {
    noun: 'device',
    verb: 'cancel',
    operands: 1,
    summary: 'Cancel a device setup',
    async run(ctx) {
      const id = ctx.args.operand(0)!;
      await call(deviceSetupsCancel({ client: ctx.api, path: { id } }));
      ctx.out.emit({ id }, () => ctx.out.line(`Cancelled setup ${id}.`));
    },
  },
  {
    noun: 'device',
    verb: 'reset',
    operands: 1,
    summary: "Reset a switch's device to setup: its credential is revoked at once",
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      await call(switchesResetDevice({ client: ctx.api, path: { id: sw.id } }));
      ctx.out.emit({ id: sw.id, key: sw.key }, () =>
        ctx.out.line(`${sw.key}'s device is told to reset to setup.`),
      );
    },
  },
  {
    noun: 'device',
    verb: 'update',
    operands: 1,
    summary: "Offer a switch's device the firmware this service ships",
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      await call(switchesUpdateDevice({ client: ctx.api, path: { id: sw.id } }));
      ctx.out.emit({ id: sw.id, key: sw.key }, () =>
        ctx.out.line(`${sw.key}'s device is offered the update.`),
      );
    },
  },
];
