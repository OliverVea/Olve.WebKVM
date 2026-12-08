import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { fakeApi, settle, testLines, testRequest, testSwitch } from "./fake-api.js";
import { KvmStore, mergeLines } from "./store.js";
import type { Problem } from "./types.js";

const desk = testSwitch("s1", "desk-kvm", { name: "Desk KVM" });
const usb = testSwitch("s2", "usb-switch", { name: "USB Switch" });

function problem(message: string, tags: string[] = []): Problem {
  return { message, tags, severity: 0, isRetryable: false, source: null, exceptionSummary: null };
}

/** A promise and its resolve, to hold a fake's answer back. */
function held<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

describe("KvmStore snapshot", () => {
  it("loads switches, machines and presets on the first hello, not on a later one", async () => {
    const listSwitches = vi.fn(async () => [desk, usb]);
    const store = new KvmStore(
      fakeApi({
        listSwitches,
        listMachines: async () => [
          {
            id: "m1",
            name: "Workstation",
            expectedSignals: [],
            signalChecks: [],
            inputs: [{ switchId: "s1", input: 1 }],
          },
        ],
      }),
    );

    store.handle({ type: "hello", epoch: "e" });
    await settle();
    store.handle({ type: "hello", epoch: "e" });
    await settle();

    expect(store.loaded).toBe(true);
    expect(store.switchList().map((s) => s.key)).toEqual(["desk-kvm", "usb-switch"]);
    expect(store.machines.get("m1")?.name).toBe("Workstation");
    expect(listSwitches).toHaveBeenCalledOnce();
  });

  it("applies the events that came while the snapshot loaded after it, so the newest state wins", async () => {
    const switches = held<(typeof desk)[]>();
    const store = new KvmStore(fakeApi({ listSwitches: () => switches.promise }));

    store.handle({ type: "hello", epoch: "e" });
    store.handle({ type: "switch.state", ...desk, activeInput: 3 });
    switches.resolve([{ ...desk, activeInput: 2 }]);
    await settle();

    expect(store.switches.get("s1")?.activeInput).toBe(3);
  });

  it("reads everything again on a resync and drops what the API no longer has", async () => {
    let answer = [desk, usb];
    const store = new KvmStore(fakeApi({ listSwitches: async () => answer }));
    store.handle({ type: "hello", epoch: "e" });
    await settle();

    answer = [desk];
    store.handle({ type: "resync", reason: "behind" });
    await settle();

    expect([...store.switches.keys()]).toEqual(["s1"]);
  });

  it("reads signed out when the snapshot answers 401", async () => {
    const store = new KvmStore(
      fakeApi({
        listSwitches: () => Promise.reject(new ApiError(401, [])),
      }),
    );
    store.handle({ type: "hello", epoch: "e" });
    await settle();

    expect(store.status).toBe("signed-out");
    expect(store.loaded).toBe(false);
  });
});

describe("KvmStore requests", () => {
  it("shows the input as pending from the click until its request is done", async () => {
    const accepted = held<string>();
    const store = new KvmStore(fakeApi({ requestInput: () => accepted.promise }));
    store.putSwitch(desk);

    const requesting = store.requestInput("s1", 2);
    expect(store.pendingInput("s1")).toBe(2);
    accepted.resolve("r1");
    await requesting;
    expect(store.pendingInput("s1")).toBe(2);

    store.handle({ type: "switch-request", ...testRequest("r1", "s1", 2, "pressing") });
    expect(store.pendingInput("s1")).toBe(2);
    store.handle({ type: "switch-request", ...testRequest("r1", "s1", 2, "done") });
    expect(store.pendingInput("s1")).toBeNull();
  });

  it("ends a request whose end came on the stream before its 202", async () => {
    const accepted = held<string>();
    const store = new KvmStore(fakeApi({ requestInput: () => accepted.promise }));
    store.putSwitch(desk);

    const requesting = store.requestInput("s1", 2);
    store.handle({
      type: "switch-request",
      ...testRequest("r1", "s1", 2, "failed"),
      problem: problem("The XIAO didn't take the press."),
    });
    accepted.resolve("r1");
    await requesting;

    expect(store.pendingInput("s1")).toBeNull();
    expect(store.notes.get("s1")).toBe(
      "Switching Desk KVM to input 2 failed. The XIAO didn't take the press.",
    );
  });

  it("says why a 503 refused the request, with the wait the API gave, and never retries it", async () => {
    const requestInput = vi.fn(() =>
      Promise.reject(
        new ApiError(503, [problem("Switch 'desk-kvm' is starting.", ["kvm-starting"])], 3),
      ),
    );
    const store = new KvmStore(fakeApi({ requestInput }));
    store.putSwitch(desk);

    await store.requestInput("s1", 2);

    expect(store.notes.get("s1")).toBe("Desk KVM is starting. Try again in 3 s.");
    expect(store.pendingInput("s1")).toBeNull();
    expect(requestInput).toHaveBeenCalledOnce();
  });

  it("switches all of a machine's switches and follows each request", async () => {
    const store = new KvmStore(
      fakeApi({
        requestMachine: async () => ({
          requests: [
            { switchId: "s1", input: 2, requestId: "r1" },
            { switchId: "s2", input: 2, requestId: "r2" },
          ],
        }),
      }),
    );
    store.putSwitch(desk);
    store.putSwitch(usb);
    store.putMachine({
      id: "m1",
      name: "Laptop",
      expectedSignals: [],
      signalChecks: [],
      inputs: [
        { switchId: "s1", input: 2 },
        { switchId: "s2", input: 2 },
      ],
    });

    await store.switchAllHere("m1");

    expect(store.pendingInput("s1")).toBe(2);
    expect(store.pendingInput("s2")).toBe(2);
  });

  it("says nothing was switched when a switch-all is refused, naming the switch", async () => {
    const store = new KvmStore(
      fakeApi({
        requestMachine: () =>
          Promise.reject(new ApiError(503, [problem("Switch 'usb-switch' is off.", ["kvm-off"])])),
      }),
    );
    store.putSwitch(desk);
    store.putSwitch(usb);
    store.putMachine({
      id: "m1",
      name: "Laptop",
      expectedSignals: [],
      signalChecks: [],
      inputs: [{ switchId: "s2", input: 2 }],
    });

    await store.switchAllHere("m1");

    expect(store.notes.get("machines")).toBe("Nothing was switched. USB Switch is off.");
    expect(store.pendingInput("s2")).toBeNull();
  });

  it("saves the inputs the switches show as a preset", async () => {
    const createPreset = vi.fn(async (body: { name: string }) => ({
      id: "p1",
      inputs: [],
      ...body,
    }));
    const store = new KvmStore(fakeApi({ createPreset }));
    store.putSwitch({ ...desk, activeInput: 3 });
    store.putSwitch({ ...usb, state: "unavailable" });

    await store.saveCurrentAsPreset("Evening", "key-1");

    expect(createPreset).toHaveBeenCalledWith(
      { name: "Evening", inputs: [{ switchId: "s1", input: 3 }] },
      "key-1",
    );
    expect(store.presets.get("p1")?.name).toBe("Evening");
  });
});

describe("KvmStore names", () => {
  it("names an input by its label, else the machine on it, else its number", () => {
    const store = new KvmStore(fakeApi());
    const labelled = {
      ...desk,
      inputs: desk.inputs.map((i) => (i.input === 1 ? { ...i, label: "Workstation" } : i)),
    };
    store.putMachine({
      id: "m1",
      name: "Laptop",
      expectedSignals: [],
      signalChecks: [],
      inputs: [{ switchId: "s1", input: 2 }],
    });

    expect(store.inputName(labelled, 1)).toBe("Workstation");
    expect(store.inputName(labelled, 2)).toBe("Laptop");
    expect(store.inputName(labelled, 3)).toBe("Input 3");
  });

  it("takes a machine as active only when every switch it sits on is on and shows its input", () => {
    const store = new KvmStore(fakeApi());
    store.putSwitch({ ...desk, activeInput: 2 });
    store.putSwitch({ ...usb, activeInput: 2, state: "starting" });

    expect(store.isActive([{ switchId: "s1", input: 2 }])).toBe(true);
    expect(
      store.isActive([
        { switchId: "s1", input: 2 },
        { switchId: "s2", input: 2 },
      ]),
    ).toBe(false);
    expect(store.isActive([])).toBe(false);
  });
});

describe("KvmStore logs", () => {
  it("reads a shown log once, then follows its events", async () => {
    const getLog = vi.fn(async () => ({ lines: testLines("a", 1, 3), complete: true }));
    const store = new KvmStore(fakeApi({ getLog }));
    store.putSwitch(desk);

    await store.showLog("s1");
    await store.showLog("s1");
    store.handle({ type: "switch.log", switchId: "s1", lines: testLines("a", 3, 5) });

    expect(getLog).toHaveBeenCalledOnce();
    expect(store.logs.get("s1")?.map((l) => l.id)).toEqual(["a-1", "a-2", "a-3", "a-4", "a-5"]);
  });

  it("catches a shown log up on a resync, replacing it when lines were missed", async () => {
    const getLog = vi.fn(async (_id: string, after?: string) =>
      after
        ? { lines: testLines("a", 40, 42), complete: false }
        : { lines: testLines("a", 1, 2), complete: true },
    );
    const store = new KvmStore(fakeApi({ getLog, listSwitches: async () => [desk] }));
    store.handle({ type: "hello", epoch: "e" });
    await settle();
    await store.showLog("s1");

    store.handle({ type: "resync", reason: "behind" });
    await settle();

    expect(getLog).toHaveBeenLastCalledWith("s1", "a-2");
    expect(store.logs.get("s1")?.map((l) => l.id)).toEqual(["a-40", "a-41", "a-42"]);
  });

  it("forgets a removed switch's log and notes", () => {
    const store = new KvmStore(fakeApi());
    store.putSwitch(desk);
    store.handle({ type: "switch.log", switchId: "s1", lines: testLines("a", 1, 1) });
    store.notes.set("s1", "note");

    store.handle({ type: "switch.removed", id: "s1", key: "desk-kvm" });

    expect(store.switches.has("s1")).toBe(false);
    expect(store.logs.has("s1")).toBe(false);
    expect(store.notes.has("s1")).toBe(false);
  });
});

describe("mergeLines", () => {
  it("drops repeats and orders one run's lines by number", () => {
    const merged = mergeLines(testLines("a", 1, 3), [
      ...testLines("a", 5, 5),
      ...testLines("a", 2, 4),
    ]);
    expect(merged.map((l) => l.id)).toEqual(["a-1", "a-2", "a-3", "a-4", "a-5"]);
  });

  it("keeps lines from two runs in the order they came", () => {
    const merged = mergeLines(testLines("b", 7, 7), testLines("a", 1, 1));
    expect(merged.map((l) => l.id)).toEqual(["b-7", "a-1"]);
  });

  it("keeps the last 500 lines", () => {
    const merged = mergeLines(testLines("a", 1, 400), testLines("a", 401, 600));
    expect(merged).toHaveLength(500);
    expect(merged[0]?.id).toBe("a-101");
  });
});
