import type { KvmEvent } from '@api/index';
import { CliError, ExitCode } from './errors';
import { readEvents } from './events';
import { duration } from './format';
import type { CommandContext } from './registry';

/** Tunables, exported so tests can shorten the pauses. */
export const waitSettings = {
  /** Re-check at least this often, in case the event stream stalls or is down. */
  fallbackMs: 2_000,
  /** After the stream ended or failed, before reconnecting. */
  reconnectMs: 1_000,
};

export const DEFAULT_TIMEOUT = '30s';

/** `--timeout`, as milliseconds. */
export function timeoutOf(ctx: CommandContext): number {
  return duration(ctx.args.optionOr('timeout', DEFAULT_TIMEOUT), 'timeout');
}

/**
 * Runs `check` until it returns a result: again on each event `wake` accepts (and `resync`), and every
 * {@link waitSettings.fallbackMs} regardless: the events nudge, the API decides. Past `timeoutMs` it sets exit
 * code 124 and returns undefined. Ctrl+C aborts it.
 */
export async function waitUntil<T>(
  ctx: CommandContext,
  timeoutMs: number,
  wake: (event: KvmEvent) => boolean,
  check: () => Promise<T | undefined>,
): Promise<T | undefined> {
  const deadline = Date.now() + timeoutMs;
  const stop = new AbortController();
  const onAbort = () => stop.abort();
  ctx.signal.addEventListener('abort', onAbort);
  let nudge: () => void = () => {};
  let lastEventId: string | undefined;
  const follow = (async () => {
    while (!stop.signal.aborted) {
      try {
        await readEvents(
          ctx,
          stop.signal,
          (event) => {
            if (event.type === 'resync' || wake(event)) nudge();
          },
          lastEventId,
          (id) => (lastEventId = id),
        );
      } catch (error) {
        if (error instanceof CliError && !error.retryable) throw error;
        ctx.log(`events: ${error instanceof Error ? error.message : String(error)}`);
      }
      if (!stop.signal.aborted) await pause(waitSettings.reconnectMs, stop.signal);
    }
  })();
  let streamError: unknown;
  follow.catch((error) => {
    streamError = error;
    nudge();
  });
  try {
    for (;;) {
      if (streamError) throw streamError;
      const result = await check();
      if (result !== undefined) return result;
      const left = deadline - Date.now();
      if (left <= 0) {
        ctx.exitCode = ExitCode.Timeout;
        return undefined;
      }
      if (ctx.signal.aborted) throw new CliError('Cancelled.');
      await new Promise<void>((resolve) => {
        const timer = setTimeout(resolve, Math.min(left, waitSettings.fallbackMs));
        nudge = () => {
          clearTimeout(timer);
          resolve();
        };
        stop.signal.addEventListener('abort', () => {
          clearTimeout(timer);
          resolve();
        });
      });
    }
  } finally {
    stop.abort();
    ctx.signal.removeEventListener('abort', onAbort);
    await follow.catch(() => {});
  }
}

function pause(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    signal.addEventListener('abort', () => {
      clearTimeout(timer);
      resolve();
    });
  });
}
