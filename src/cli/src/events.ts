import { eventsStream, type KvmEvent } from '@api/index';
import { CliError, describe } from './errors';
import type { CommandContext } from './registry';
import { NotAuthenticatedError } from './api';

/**
 * Reads `GET /api/events` until the server ends the stream or `signal` aborts (then it returns quietly). Each
 * event's id is handed to `onId`, so a reconnect can resume with `Last-Event-ID`. A failed stream is a retryable
 * {@link CliError}; a 401 is not.
 */
export async function readEvents(
  ctx: Pick<CommandContext, 'api'>,
  signal: AbortSignal,
  onEvent: (event: KvmEvent) => void,
  lastEventId?: string,
  onId?: (id: string) => void,
): Promise<void> {
  let failure: unknown;
  try {
    const { stream } = await eventsStream({
      client: ctx.api,
      signal,
      headers: lastEventId ? { 'Last-Event-ID': lastEventId } : undefined,
      sseMaxRetryAttempts: 1,
      onSseEvent: (event) => {
        if (event.id) onId?.(event.id);
      },
      onSseError: (error) => {
        failure = error ?? new Error('The event stream failed.');
      },
    });
    for await (const event of stream as AsyncIterable<KvmEvent>) onEvent(event);
  } catch (error) {
    failure = error;
  }
  if (signal.aborted || failure === undefined) return;
  if (/\b401\b/.test(describe(failure)))
    throw new NotAuthenticatedError('Not authenticated (401). Run `wkvm login`.');
  throw new CliError(`The event stream failed: ${describe(failure)}`, true);
}
