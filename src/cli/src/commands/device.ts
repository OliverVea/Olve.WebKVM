import {
  deviceSetupsCancel,
  deviceSetupsConfirm,
  deviceSetupsCreate,
  deviceSetupsGet,
  switchesConfirmDevice,
  switchesGetDevice,
  switchesRejectDevice,
  switchesResetDevice,
  switchesUpdateDevice,
  type DeviceSetup,
  type DeviceStatus,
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

function statusLines(key: string, status: DeviceStatus): string[] {
  const boot = status.boot;
  const update = status.update;
  const lines = [
    `${key}: firmware ${status.firmware}, ${status.connected ? 'connected' : 'not connected'}`,
  ];
  if (boot) {
    lines.push(
      `boot ${boot.bootId} (${boot.resetReason}) on ${boot.slot} since ${utc(boot.connectedAt)}${boot.safeMode ? ', safe mode' : ''}`,
      boot.onTrial
        ? `on trial${boot.trialEndsAt ? ` until ${utc(boot.trialEndsAt)}` : ''}: wkvm device confirm-update | reject-update ${key}`
        : 'not on trial',
      `app ${boot.appSha256 ?? '-'}`,
      `bootloader ${boot.bootloaderSha256 ?? '-'}`,
      `heap ${boot.freeHeapBytes ?? '-'} bytes free, lowest ${boot.minFreeHeapBytes ?? '-'}`,
    );
  }
  if (update) {
    lines.push(
      `update to ${update.version}${update.hold ? ' (held)' : ''}: ${update.phase}${update.reason ? ` (${update.reason})` : ''} at ${utc(update.changedAt)}`,
    );
  }
  return lines;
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
    flags: ['hold'],
    summary: "Offer a switch's device the firmware this service ships",
    detail: `wkvm device update <switch> [--hold]

  The device installs it and restarts into it on trial; the service confirms it once the device is
  back on it. Follow it with \`wkvm device status <switch>\`.
  --hold  Leave the new image on trial for \`wkvm device confirm-update\` or \`reject-update\`; the
          device goes back to its old image by itself after 10 minutes without either`,
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      const hold = ctx.args.flag('hold');
      await call(
        switchesUpdateDevice({
          client: ctx.api,
          path: { id: sw.id },
          query: hold ? { hold } : undefined,
        }),
      );
      ctx.out.emit({ id: sw.id, key: sw.key, hold }, () =>
        ctx.out.line(
          `${sw.key}'s device is offered the update${hold ? ', held on trial' : ''}.`,
        ),
      );
    },
  },
  {
    noun: 'device',
    verb: 'status',
    operands: 1,
    summary: "A switch's device: its boot, its trial, its hashes and its latest update",
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      const status = await call(
        switchesGetDevice({ client: ctx.api, path: { id: sw.id } }),
      );
      ctx.out.emit(status, () => ctx.out.lines(statusLines(sw.key, status)));
    },
  },
  {
    noun: 'device',
    verb: 'confirm-update',
    operands: 1,
    summary: "Keep the image a switch's device runs on trial",
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      await call(switchesConfirmDevice({ client: ctx.api, path: { id: sw.id } }));
      ctx.out.emit({ id: sw.id, key: sw.key }, () =>
        ctx.out.line(`${sw.key}'s device keeps its new image.`),
      );
    },
  },
  {
    noun: 'device',
    verb: 'reject-update',
    operands: 1,
    summary:
      "Drop the image a switch's device runs on trial: it restarts into its old one",
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      await call(switchesRejectDevice({ client: ctx.api, path: { id: sw.id } }));
      ctx.out.emit({ id: sw.id, key: sw.key }, () =>
        ctx.out.line(
          `${sw.key}'s device drops its new image and restarts into its old one.`,
        ),
      );
    },
  },
];
