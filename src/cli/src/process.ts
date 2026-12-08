/**
 * When a wait is done, wkvm aborts its event stream, and the generated client can still reject with that AbortError
 * after the command has finished (seen on Windows). Unhandled, Bun printed it and exited 1 after a successful
 * switch. An AbortError is wkvm's own doing, so it is dropped; any other unhandled rejection still fails, exit 1.
 */
export function ignoreAbortRejections(): void {
  process.on('unhandledRejection', (reason) => {
    if (isAbortError(reason)) return;
    console.error(reason);
    process.exit(1);
  });
}

export const isAbortError = (reason: unknown): boolean =>
  typeof reason === 'object' &&
  reason !== null &&
  (reason as { name?: unknown }).name === 'AbortError';
