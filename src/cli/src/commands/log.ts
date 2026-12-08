import { switchLogsGet, type SwitchLogLine } from '@api/index';
import { call } from '../api';
import { CliError, UsageError } from '../errors';
import { readEvents } from '../events';
import { utc } from '../format';
import type { Command, CommandContext } from '../registry';
import { resolveSwitch } from '../resolve';
import { waitSettings } from '../wait';

const MISSING = '... lines missing ...';

export const logCommands: Command[] = [
  {
    noun: 'log',
    operands: 1,
    flags: ['follow'],
    options: ['source', 'after'],
    aliases: { f: 'follow' },
    summary: "A switch's log (serial and XIAO lines); -f follows it",
    detail: `wkvm log <switch> [-f] [--source serial|xiao] [--after <line>]

  The last 500 lines the service received since it started, or those after a line id.
  -f, --follow      Then each new line, until Ctrl+C
  --source <s>      Only serial (the switch controller's log) or xiao (the XIAO's own) lines
  --json            One JSON line per log line`,
    async run(ctx) {
      const sw = await resolveSwitch(ctx, ctx.args.operand(0)!);
      const source = ctx.args.option('source');
      if (source && source !== 'serial' && source !== 'xiao')
        throw new UsageError(`'--source' takes serial or xiao, not '${source}'.`);
      let after = ctx.args.option('after');
      const print = (lines: readonly SwitchLogLine[]) => {
        for (const line of lines) {
          after = line.id;
          if (source && line.source !== source) continue;
          if (ctx.json) ctx.out.write(JSON.stringify(line) + '\n');
          else
            ctx.out.line(
              `${utc(line.receivedAt)}  ${line.source.padEnd(6)}  ${line.text}`,
            );
        }
      };
      const read = async (marker: boolean) => {
        const log = await call(
          switchLogsGet({
            client: ctx.api,
            path: { id: sw.id },
            query: after ? { after } : undefined,
          }),
        );
        if (!log.complete && marker && !ctx.json) ctx.out.line(MISSING);
        print(log.lines);
      };
      await read(after !== undefined);
      if (!ctx.args.flag('follow')) return;
      await follow(ctx, sw.id, print, () => read(true));
    },
  },
];

/** Prints `switch.log` events of the switch until Ctrl+C; after a resync or a reconnect, re-reads from the last line. */
async function follow(
  ctx: CommandContext,
  switchId: string,
  print: (lines: readonly SwitchLogLine[]) => void,
  reread: () => Promise<void>,
): Promise<void> {
  let lastEventId: string | undefined;
  let first = true;
  while (!ctx.signal.aborted) {
    if (!first) await reread();
    first = false;
    try {
      await readEvents(
        ctx,
        ctx.signal,
        (event) => {
          if (event.type === 'switch.log' && event.switchId === switchId)
            print(event.lines);
          else if (event.type === 'resync') void reread();
          else if (event.type === 'switch.removed' && event.id === switchId)
            throw new CliError('The switch was removed.');
        },
        lastEventId,
        (id) => (lastEventId = id),
      );
    } catch (error) {
      if (error instanceof CliError && !error.retryable) throw error;
      ctx.log(`events: ${error instanceof Error ? error.message : String(error)}`);
    }
    if (!ctx.signal.aborted) await ctx.sleep(waitSettings.reconnectMs);
  }
}
