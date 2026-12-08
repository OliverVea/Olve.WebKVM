import { ApiError } from "../api-client.js";
import type { Problem, SwitchRequest } from "./types.js";

const unreachable = "Couldn't reach WebKVM. Check the connection and try again.";

function wait(retryAfter: number | null): string {
  return retryAfter ? ` Try again in ${retryAfter} s.` : "";
}

/** One problem in plain words, the switch named by `name` when its tags say what happened. */
function problemMessage(problem: Problem, name: string | null, retryAfter: number | null): string {
  if (name) {
    if (problem.tags.includes("kvm-off")) return `${name} is off.`;
    if (problem.tags.includes("kvm-starting")) return `${name} is starting.${wait(retryAfter)}`;
    if (problem.tags.includes("xiao-unreachable"))
      return `${name} isn't answering.${wait(retryAfter)}`;
  }
  return problem.message;
}

/** Whether the error is the API saying the caller isn't signed in. */
export function isUnauthorized(error: unknown): boolean {
  return error instanceof ApiError && error.status === 401;
}

/** Why a request for one switch was refused, in plain words. */
export function requestMessage(error: unknown, name: string): string {
  if (!(error instanceof ApiError) || error.status === 0) return unreachable;
  if (error.status === 401) return "Log in to switch inputs.";
  const problem = error.problems[0];
  return problem ? problemMessage(problem, name, error.retryAfter) : error.message;
}

/**
 * Why "Switch all here" or a profile's apply was refused: nothing was switched. A problem names its switch by key
 * (`Switch 'desk-kvm' is off.`), which `nameOf` turns into the switch's name.
 */
export function batchMessage(error: unknown, nameOf: (key: string) => string | null): string {
  if (!(error instanceof ApiError) || error.status === 0) return unreachable;
  if (error.status === 401) return "Log in to switch inputs.";
  const parts = error.problems.map((problem) => {
    const key = /'([^']+)'/.exec(problem.message)?.[1];
    return problemMessage(problem, key ? nameOf(key) : null, null);
  });
  const said = parts.length ? parts.join(" ") : error.message;
  return error.status === 503 ? `Nothing was switched. ${said}${wait(error.retryAfter)}` : said;
}

/** What a failed request says on its switch's card. */
export function failedMessage(request: SwitchRequest, name: string): string {
  const why = request.problem?.message;
  return `Switching ${name} to input ${request.input} failed.${why ? ` ${why}` : ""}`;
}

/** Any other refusal (settings, add device): the API's own words. */
export function errorMessage(error: unknown): string {
  if (!(error instanceof ApiError) || error.status === 0) return unreachable;
  if (error.status === 401) return "Log in first.";
  return error.problems.map((p) => p.message).join(" ") || error.message;
}
