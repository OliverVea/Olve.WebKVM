import type { KvmEvent } from '@api/index';
import { CliError } from '../errors';
import { readEvents } from '../events';
import type { Command } from '../registry';
import { waitSettings } from '../wait';

/** One line per event: what changed, by key or name where the event has one. */
function describeEvent(event: KvmEvent): string | undefined {
  switch (event.type) {
    case 'heartbeat':
      return undefined;
    case 'hello':
      return `hello (epoch ${event.epoch})`;
    case 'switch.state':
      return `switch.state ${event.key}: ${event.state}${event.activeInput === null ? '' : `, input ${event.activeInput}`}`;
    case 'switch.removed':
      return `switch.removed ${event.key}`;
    case 'switch-request':
      return `switch-request ${event.requestId}: input ${event.input} ${event.status}${event.problem ? ` (${event.problem.message})` : ''}`;
    case 'device-setup':
      return `device-setup ${event.id} ${event.key}: ${event.status}`;
    case 'machine.changed':
    case 'preset.changed':
    case 'machine.removed':
    case 'preset.removed':
      return `${event.type} ${event.name}`;
    case 'switch.log':
      return event.lines
        .map((l) => `switch.log ${event.switchId} ${l.source}: ${l.text}`)
        .join('\n');
    case 'resync':
      return `resync (${event.reason})`;
  }
}

export const watchCommands: Command[] = [
  {
    noun: 'watch',
    summary: 'Live events (GET /api/events) until Ctrl+C; --json prints each as is',
    async run(ctx) {
      let lastEventId: string | undefined;
      while (!ctx.signal.aborted) {
        try {
          await readEvents(
            ctx,
            ctx.signal,
            (event) => {
              if (ctx.json) {
                ctx.out.write(JSON.stringify(event) + '\n');
                return;
              }
              const line = describeEvent(event);
              if (line) ctx.out.line(line);
            },
            lastEventId,
            (id) => (lastEventId = id),
          );
        } catch (error) {
          if (error instanceof CliError && !error.retryable) throw error;
          ctx.stderr(`The event stream dropped; reconnecting.`);
        }
        if (!ctx.signal.aborted) await ctx.sleep(waitSettings.reconnectMs);
      }
    },
  },
];
