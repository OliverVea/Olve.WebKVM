import { switchRequestsGet } from '@api/index';
import { call } from '../api';
import { requestState, utc } from '../format';
import { table } from '../output';
import type { Command } from '../registry';
import { listSwitches } from '../resolve';
import { report, waitForRequests } from '../requests';

export const requestCommands: Command[] = [
  {
    noun: 'request',
    verb: 'get',
    operands: 1,
    summary: 'A switch request: its status (kept a few minutes after its last change)',
    async run(ctx) {
      const request = await call(
        switchRequestsGet({ client: ctx.api, path: { requestId: ctx.args.operand(0)! } }),
      );
      const switches = await listSwitches(ctx);
      ctx.out.emit(request, () =>
        ctx.out.lines(
          table(
            ['REQUEST', 'SWITCH', 'INPUT', 'STATUS', 'UPDATED'],
            [
              [
                request.requestId,
                switches.find((s) => s.id === request.switchId)?.key ?? request.switchId,
                String(request.input),
                requestState(request),
                utc(request.updatedAt),
              ],
            ],
          ),
        ),
      );
    },
  },
  {
    noun: 'wait',
    operands: 1,
    options: ['timeout'],
    summary:
      'Wait until switch requests are done, failed or superseded: wkvm wait <request>...',
    detail: `wkvm wait <request>... [--timeout 30s]

  Follows the requests (the ids \`wkvm switch\`, \`wkvm all\` and \`wkvm apply\` print without --wait)
  until each is done, failed or superseded. Exit 0 when each is done (or, of several, superseded);
  1 when one failed, or the only one was superseded; 124 at --timeout.`,
    async run(ctx) {
      const ids = ctx.args.positionals.slice(ctx.args.operandOffset);
      const finals = await waitForRequests(ctx, ids);
      if (!finals) {
        ctx.stderr('Timed out before every request ended.');
        return;
      }
      report(ctx, finals, await listSwitches(ctx), ids.length > 1);
    },
  },
];
