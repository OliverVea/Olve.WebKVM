import { describe, expect, it, vi } from "vitest";
import { createClient } from "../api-client.js";
import { createKvmApi, type EventConnection } from "./api.js";
import { fakeApi, settle } from "./fake-api.js";
import { LiveEvents, reconnectDelay } from "./live-events.js";
import { KvmStore } from "./store.js";
import type { KvmEvent } from "./types.js";

/** A connection that brings `events`, each with the id `ids[i]`, then ends with `error`. */
function connection(
  events: KvmEvent[],
  onId: (id: string) => void,
  ids: string[] = [],
  error?: unknown,
): EventConnection {
  return {
    events: (async function* () {
      for (const [i, event] of events.entries()) {
        const id = ids[i];
        if (id) onId(id);
        yield event;
      }
    })(),
    error: () => error,
  };
}

describe("reconnectDelay", () => {
  it("waits 1 s, doubling to 30 s, give or take a fifth", () => {
    const middle = () => 0.5;
    expect([0, 1, 2, 5, 9].map((f) => reconnectDelay(f, middle))).toEqual([
      1000, 2000, 4000, 30000, 30000,
    ]);
    expect(reconnectDelay(0, () => 0)).toBe(800);
    expect(reconnectDelay(0, () => 1)).toBe(1200);
  });
});

describe("LiveEvents", () => {
  it("reconnects with the last event's id and waits longer after each attempt that brings nothing", async () => {
    const seen: (string | undefined)[] = [];
    const waits: number[] = [];
    const live: { current?: LiveEvents } = {};
    let calls = 0;
    const api = fakeApi({
      openEvents: async (_signal, lastEventId, onId) => {
        seen.push(lastEventId);
        calls++;
        if (calls === 1) return connection([{ type: "hello", epoch: "e" }], onId, ["e-7"]);
        if (calls === 4) live.current?.stop();
        return connection([], onId, [], new Error("SSE failed: 502 Bad Gateway"));
      },
    });
    const store = new KvmStore(api);
    live.current = new LiveEvents(api, store, {
      random: () => 0.5,
      sleep: async (ms) => {
        waits.push(ms);
      },
    });

    live.current.start();
    await settle();
    await settle();

    expect(seen).toEqual([undefined, "e-7", "e-7", "e-7"]);
    expect(waits).toEqual([1000, 2000, 4000]);
    expect(store.status).toBe("reconnecting");
  });

  it("reads streaming once an event arrives, and hands each event to the store", async () => {
    const api = fakeApi({
      openEvents: async (_signal, _last, onId) =>
        connection([{ type: "hello", epoch: "e" }], onId, ["e-1"], undefined),
      listSwitches: async () => [],
    });
    const store = new KvmStore(api);
    const setStatus = vi.spyOn(store, "setStatus");
    const live = new LiveEvents(api, store, { sleep: () => new Promise(() => {}) });

    live.start();
    await settle();
    live.stop();

    expect(setStatus.mock.calls.map(([status]) => status)).toEqual([
      "connecting",
      "streaming",
      "reconnecting",
    ]);
    expect(store.loaded).toBe(true);
  });

  it("stops on a 401 and reads signed out", async () => {
    const openEvents = vi.fn(
      async (_signal: AbortSignal, _last: string | undefined, onId: (id: string) => void) =>
        connection([], onId, [], new Error("SSE failed: 401 Unauthorized")),
    );
    const api = fakeApi({ openEvents });
    const store = new KvmStore(api);
    const sleep = vi.fn(async () => {});

    new LiveEvents(api, store, { sleep }).start();
    await settle();

    expect(store.status).toBe("signed-out");
    expect(openEvents).toHaveBeenCalledOnce();
    expect(sleep).not.toHaveBeenCalled();
  });
});

describe("createKvmApi events", () => {
  it("opens the stream with the bearer token and Last-Event-ID, and yields its events", async () => {
    const requests: Request[] = [];
    const send = vi.fn(async (input: RequestInfo | URL) => {
      requests.push(input as Request);
      return new Response('id: e-8\ndata: {"type":"hello","epoch":"e"}\n\n', {
        headers: { "content-type": "text/event-stream" },
      });
    });
    const client = createClient("http://api.test", {
      getToken: async () => "abc",
      fetch: send as typeof fetch,
    });
    const ids: string[] = [];

    const opened = await createKvmApi(client).openEvents(
      new AbortController().signal,
      "e-7",
      (id) => ids.push(id),
    );
    const events: KvmEvent[] = [];
    for await (const event of opened.events) events.push(event);

    expect(requests[0]?.url).toBe("http://api.test/api/events");
    expect(requests[0]?.headers.get("Authorization")).toBe("Bearer abc");
    expect(requests[0]?.headers.get("Last-Event-ID")).toBe("e-7");
    expect(events).toEqual([{ type: "hello", epoch: "e" }]);
    expect(ids).toEqual(["e-8"]);
    expect(opened.error()).toBeUndefined();
  });
});
