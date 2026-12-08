import type { KvmApi } from "./api.js";
import type { KvmStore } from "./store.js";

/** The longest quiet the stream may have: the service sends a heartbeat about every 15 s. */
export const watchdogMs = 40_000;

/** The wait before connect attempt `failures` + 1: 1 s after a stream that brought something, doubling to 30 s. */
export function reconnectDelay(failures: number, random: () => number = Math.random): number {
  const base = Math.min(1000 * 2 ** failures, 30_000);
  return Math.round(base * (0.8 + 0.4 * random()));
}

/** Whether the stream ended on a 401: the generated SSE client says so only in its error's message. */
function isUnauthorized(error: unknown): boolean {
  return error instanceof Error && /\b401\b/.test(error.message);
}

export interface LiveEventsOptions {
  sleep?: (ms: number, signal: AbortSignal) => Promise<void>;
  watchdogMs?: number;
  random?: () => number;
}

function abortableSleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    signal.addEventListener("abort", () => {
      clearTimeout(timer);
      resolve();
    });
  });
}

/**
 * Follows `GET /api/events` into the store for as long as it runs: reconnects with `Last-Event-ID` after a
 * stream ends, waiting longer after each attempt that brings nothing, and drops a stream that has been quiet
 * longer than {@link watchdogMs}. A 401 stops it (the store reads signed out) until {@link start} is called again.
 */
export class LiveEvents {
  private running: AbortController | null = null;
  private lastEventId: string | undefined;

  constructor(
    private readonly api: KvmApi,
    private readonly store: KvmStore,
    private readonly options: LiveEventsOptions = {},
  ) {}

  /** Starts following, or starts over (after signing in). */
  start(): void {
    this.stop();
    const run = new AbortController();
    this.running = run;
    void this.follow(run.signal);
  }

  stop(): void {
    this.running?.abort();
    this.running = null;
  }

  private async follow(stopped: AbortSignal): Promise<void> {
    const sleep = this.options.sleep ?? abortableSleep;
    let failures = 0;
    this.store.setStatus(this.store.loaded ? "reconnecting" : "connecting");
    while (!stopped.aborted) {
      const connection = new AbortController();
      const abort = () => connection.abort();
      stopped.addEventListener("abort", abort);
      let quiet = setTimeout(abort, this.options.watchdogMs ?? watchdogMs);
      let received = false;
      let error: unknown;
      try {
        const opened = await this.api.openEvents(connection.signal, this.lastEventId, (id) => {
          this.lastEventId = id;
        });
        for await (const event of opened.events) {
          clearTimeout(quiet);
          quiet = setTimeout(abort, this.options.watchdogMs ?? watchdogMs);
          if (!received) {
            received = true;
            this.store.setStatus("streaming");
          }
          this.store.handle(event);
        }
        error = opened.error();
      } catch (thrown) {
        error = thrown;
      } finally {
        clearTimeout(quiet);
        stopped.removeEventListener("abort", abort);
      }
      if (stopped.aborted) return;
      if (isUnauthorized(error)) {
        this.store.signedOut();
        return;
      }
      this.store.setStatus("reconnecting");
      failures = received ? 0 : failures + 1;
      await sleep(reconnectDelay(failures, this.options.random), stopped);
    }
  }
}
