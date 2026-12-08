import {
  machinesRequest,
  presetsRequest,
  switchesRequest,
  switchRequestsGet,
  type KvmSwitch,
  type SwitchRequest,
  type SwitchRequestRef,
} from '@api/index';
import { apiError, call } from './api';
import { CliError, ExitCode } from './errors';
import { inputName, requestState } from './format';
import { table } from './output';
import type { CommandContext } from './registry';
import { listSwitches } from './resolve';
import { timeoutOf, waitUntil } from './wait';

type Raw<T> = { data?: T; error?: unknown; response?: Response; request?: Request };

const FINAL = new Set(['done', 'superseded', 'failed']);

/** One problem line per refused switch: `desk-kvm: The switch is off. [kvm-off]`, with `Retry-After`. */
function refusal(result: Raw<unknown>): CliError {
  const response = result.response!;
  if (response.status !== 503)
    return apiError(response.status, response.statusText, result.error);
  const retryAfter = response.headers.get('Retry-After');
  const problems = Array.isArray(result.error)
    ? (result.error as { message?: string; tags?: string[] }[])
    : [];
  const lines = problems.map((p) => {
    const tags = (p.tags ?? []).filter(
      (t) => t.startsWith('kvm-') || t.startsWith('xiao-'),
    );
    return `${p.message ?? 'The switch cannot take requests now.'}${tags.length ? ` [${tags.join(', ')}]` : ''}`;
  });
  if (retryAfter) lines.push(`Retry after ${retryAfter} s.`);
  return new CliError(
    lines.length ? lines : ['The switch cannot take requests now (503).'],
    true,
  );
}

const isStarting = (error: CliError) =>
  error.problems.some((p) => p.includes('[kvm-starting'));

/**
 * Sends one request that switches (a switch, a machine, a preset). With `--wait`, a 503 tagged `kvm-starting`
 * (the switch is booting, about 3 s) is tried again until `--timeout`; anything else refused fails at once.
 */
async function send<T>(ctx: CommandContext, sendOnce: () => Promise<Raw<T>>): Promise<T> {
  const wait = ctx.args.flag('wait');
  const deadline = Date.now() + timeoutOf(ctx);
  for (;;) {
    const result = await sendOnce();
    if (!result.response) return call(Promise.resolve(result));
    if (result.response.ok) return result.data as T;
    const error = refusal(result);
    if (!wait || !isStarting(error) || Date.now() >= deadline) throw error;
    const retry = Number(result.response.headers.get('Retry-After')) || 3;
    ctx.stderr(`The switch is starting; trying again in ${retry} s.`);
    await ctx.sleep(retry * 1000);
  }
}

export async function requestSwitch(
  ctx: CommandContext,
  sw: KvmSwitch,
  input: number,
): Promise<void> {
  const receipt = await send(ctx, () =>
    switchesRequest({ client: ctx.api, path: { id: sw.id }, body: { input } }),
  );
  const refs: SwitchRequestRef[] = [
    { switchId: sw.id, input, requestId: receipt.requestId },
  ];
  await finish(ctx, refs, [sw], false, receipt);
}

export async function requestMachine(
  ctx: CommandContext,
  machineId: string,
): Promise<void> {
  const receipt = await send(ctx, () =>
    machinesRequest({ client: ctx.api, path: { id: machineId } }),
  );
  await finish(ctx, receipt.requests, await listSwitches(ctx), true, receipt);
}

export async function requestPreset(
  ctx: CommandContext,
  presetId: string,
): Promise<void> {
  const receipt = await send(ctx, () =>
    presetsRequest({ client: ctx.api, path: { id: presetId } }),
  );
  await finish(ctx, receipt.requests, await listSwitches(ctx), true, receipt);
}

/** Without `--wait`: the request ids. With it: wait until each ends, then each's outcome. */
async function finish(
  ctx: CommandContext,
  refs: readonly SwitchRequestRef[],
  switches: readonly KvmSwitch[],
  batch: boolean,
  receipt: unknown,
): Promise<void> {
  const keyOf = (id: string) => switches.find((s) => s.id === id);
  if (!ctx.args.flag('wait')) {
    ctx.out.emit(receipt, () => {
      if (refs.length === 1 && !batch) ctx.out.line(refs[0]!.requestId);
      else
        ctx.out.lines(
          table(
            ['SWITCH', 'INPUT', 'REQUEST'],
            refs.map((r) => [
              keyOf(r.switchId)?.key ?? r.switchId,
              inputName(keyOf(r.switchId), r.input),
              r.requestId,
            ]),
          ),
        );
    });
    return;
  }
  const finals = await waitForRequests(
    ctx,
    refs.map((r) => r.requestId),
  );
  if (!finals) {
    ctx.stderr('Timed out before every switch was done.');
    return;
  }
  report(ctx, finals, switches, batch);
}

/** Waits until every request is done, superseded or failed; undefined on `--timeout` (exit 124 set). */
export async function waitForRequests(
  ctx: CommandContext,
  ids: readonly string[],
): Promise<SwitchRequest[] | undefined> {
  const latest = new Map<string, SwitchRequest>();
  return waitUntil(
    ctx,
    timeoutOf(ctx),
    (event) => event.type === 'switch-request' && ids.includes(event.requestId),
    async () => {
      for (const id of ids) {
        if (FINAL.has(latest.get(id)?.status ?? '')) continue;
        latest.set(
          id,
          await call(switchRequestsGet({ client: ctx.api, path: { requestId: id } })),
        );
      }
      const all = ids.map((id) => latest.get(id)!);
      return all.every((r) => FINAL.has(r.status)) ? all : undefined;
    },
  );
}

/**
 * Prints each request's outcome and sets the exit code: 1 for a failed one, and for a single switch also for a
 * superseded one; a machine or preset is not failed by a switch superseded by a newer request.
 */
export function report(
  ctx: CommandContext,
  finals: readonly SwitchRequest[],
  switches: readonly KvmSwitch[],
  batch: boolean,
): void {
  const failed = finals.some(
    (r) => r.status === 'failed' || (!batch && r.status === 'superseded'),
  );
  if (failed) ctx.exitCode = ExitCode.Failure;
  ctx.out.emit(batch ? finals : finals[0], () => {
    const sw = (id: string) => switches.find((s) => s.id === id);
    ctx.out.lines(
      table(
        ['SWITCH', 'INPUT', 'STATUS'],
        finals.map((r) => [
          sw(r.switchId)?.key ?? r.switchId,
          inputName(sw(r.switchId), r.input),
          requestState(r),
        ]),
      ),
    );
  });
}
