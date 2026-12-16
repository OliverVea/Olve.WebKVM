import { type Client, createClient, createConfig } from '@api/client';
import { CliError, describe } from './errors';

export type ApiSettings = {
  baseUrl: string;
  /** The bearer for each request; resolved per request so a refresh mid-command is picked up. */
  token: () => Promise<string | undefined>;
  fetch: typeof fetch;
  log(message: string): void;
};

/** The contract's client for one invocation: the bearer attached per request, requests logged with `--verbose`. */
export function createApi(settings: ApiSettings): Client {
  const send = async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = new Request(input, init);
    const token = await settings.token();
    if (token) request.headers.set('Authorization', `Bearer ${token}`);
    settings.log(`${request.method} ${new URL(request.url).pathname}`);
    const response = await settings.fetch(request);
    settings.log(`-> ${response.status} ${response.statusText}`);
    return response;
  };
  return createClient(
    createConfig({ baseUrl: settings.baseUrl, fetch: send as typeof fetch }),
  );
}

type SdkResult<T> = { data?: T; error?: unknown; request?: Request; response?: Response };

/**
 * Unwraps a contract call: the data on 2xx; a {@link CliError} with one problem per server error
 * otherwise, retryable for a 5xx, a 429 or no response at all.
 */
export async function call<T>(promise: Promise<SdkResult<T>>): Promise<T> {
  const result = await promise;
  if (!result.response) {
    const path = result.request ? new URL(result.request.url).pathname : '(unknown)';
    throw new CliError(`Request to ${path} failed: ${describe(result.error)}`, true);
  }
  if (result.response.ok) return result.data as T;
  throw apiError(result.response.status, result.response.statusText, result.error);
}

/** A 401: the instance did not accept the request's token (or it had none). */
export class NotAuthenticatedError extends CliError {}

/** The problems of a non-2xx answer: the contract's `Problem[]` messages, else the status. */
export function apiError(status: number, statusText: string, body: unknown): CliError {
  if (status === 401)
    return new NotAuthenticatedError(
      `Not authenticated (${status}). Run \`wkvm login\`.`,
    );
  if (status === 403)
    return new CliError(
      `Forbidden (${status}): this account isn't on the server's allow list.`,
    );
  const retryable = status >= 500 || status === 429;
  const problems = Array.isArray(body)
    ? body
        .map((p) =>
          p && typeof p === 'object' ? (p as { message?: unknown }).message : undefined,
        )
        .filter((m): m is string => typeof m === 'string' && m.length > 0)
    : [];
  if (problems.length) return new CliError(problems, retryable);
  const text = typeof body === 'string' ? body : body ? JSON.stringify(body) : '';
  const detail = text.trim() ? ` - ${snippet(text)}` : '';
  return new CliError(
    `Request failed: ${status} ${statusText}${detail}`.trimEnd(),
    retryable,
  );
}

function snippet(body: string): string {
  const line = body.trim().replace(/\s+/g, ' ');
  return line.length <= 200 ? line : `${line.slice(0, 199)}...`;
}
