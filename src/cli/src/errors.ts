/**
 * Exit codes, as `pl`'s where they overlap; scripts and pipeline steps depend on them
 * (docs/design/architecture.md, `wkvm wait`).
 */
export const ExitCode = {
  /** Done; for `wkvm wait`, the run passed or was approved. */
  Ok: 0,
  /** A failed command (the server refused, the network failed), or `wkvm wait` on a rejected run. */
  Failure: 1,
  Usage: 2,
  /** `wkvm wait`: the run was cancelled. */
  RunCancelled: 3,
  /** `wkvm wait --timeout` elapsed. */
  Timeout: 124,
  /** Ctrl+C. */
  Cancelled: 130,
} as const;

/** A command failed: one `error:` line per problem on stderr, exit 1. */
export class CliError extends Error {
  readonly problems: string[];

  constructor(
    problems: string | string[],
    /** The server or the network may answer differently in a moment (5xx, 429, no connection). */
    readonly retryable = false,
  ) {
    const list = Array.isArray(problems) ? problems : [problems];
    super(list.join('; '));
    this.name = 'CliError';
    this.problems = list;
  }
}

/** A bad invocation: unknown command or option, missing arguments, a malformed value. Exit 2. */
export class UsageError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'UsageError';
  }
}

/** The message of any thrown value. */
/** A write to a pipe whose reader has gone (`wkvm … | head`). */
export const isClosedPipe = (error: unknown): boolean =>
  (error as { code?: unknown } | null)?.code === 'EPIPE';

export function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}
