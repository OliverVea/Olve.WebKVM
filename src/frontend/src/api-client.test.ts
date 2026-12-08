import { switchesList, switchesRequest } from "@api/index";
import { describe, expect, it, vi } from "vitest";
import { ApiError, createClient, unwrap } from "./api-client.js";

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json" },
  });

/** A real client over a faked fetch: `answer` gets each request. */
function fakeClient(
  answer: (request: Request) => Response,
  opts: Omit<NonNullable<Parameters<typeof createClient>[1]>, "fetch"> = {},
) {
  const requests: Request[] = [];
  const send = vi.fn(async (input: RequestInfo | URL) => {
    const request = input as Request;
    requests.push(request.clone());
    return answer(request);
  });
  const client = createClient("http://api.test", { ...opts, fetch: send as typeof fetch });
  return { client, requests };
}

describe("createClient", () => {
  it("sends the token as a bearer, and no Authorization header without one", async () => {
    const signedIn = fakeClient(() => json([]), { getToken: async () => "abc" });
    await unwrap(switchesList({ client: signedIn.client }));
    expect(signedIn.requests[0]?.headers.get("Authorization")).toBe("Bearer abc");

    const anonymous = fakeClient(() => json([]), { getToken: async () => null });
    await unwrap(switchesList({ client: anonymous.client }));
    expect(anonymous.requests[0]?.headers.has("Authorization")).toBe(false);
  });

  it("on a 401 refreshes once and retries with the fresh token", async () => {
    const onUnauthorized = vi.fn(async () => "fresh");
    const { client, requests } = fakeClient(
      (r) =>
        r.headers.get("Authorization") === "Bearer fresh"
          ? json([])
          : new Response(null, { status: 401 }),
      { getToken: async () => "stale", onUnauthorized },
    );

    await expect(unwrap(switchesList({ client }))).resolves.toEqual([]);
    expect(onUnauthorized).toHaveBeenCalledOnce();
    expect(requests.map((r) => r.headers.get("Authorization"))).toEqual([
      "Bearer stale",
      "Bearer fresh",
    ]);
  });

  it("gives up on a 401 when the refresh yields no token", async () => {
    const { client, requests } = fakeClient(() => new Response(null, { status: 401 }), {
      getToken: async () => "stale",
      onUnauthorized: async () => null,
    });

    const error = await unwrap(switchesList({ client })).catch((e: unknown) => e);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(401);
    expect(requests).toHaveLength(1);
  });
});

describe("unwrap", () => {
  it("throws an ApiError carrying the status and the contract's problems", async () => {
    const { client } = fakeClient(() => json([{ message: "'input' must be at least 1." }], 400));

    const error = await unwrap(
      switchesRequest({
        client,
        path: { id: "00000000-0000-0000-0000-000000000000" },
        body: { input: 0 },
      }),
    ).catch((e: unknown) => e);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(400);
    expect((error as ApiError).message).toBe("'input' must be at least 1.");
  });
});
