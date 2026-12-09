// Test support: a KvmApi whose every call is a stub a test can replace, and switches to feed it. Not part of the
// app's bundle: only tests import it.
import type { KvmApi } from "./api.js";
import type {
  KvmSwitch,
  SwitchInputStatus,
  SwitchLogLine,
  SwitchRequest,
  VideoSignal,
} from "./types.js";

/** A signal the log hasn't told anything of. */
export const unknownSignal: VideoSignal = {
  vic: null,
  resolution: null,
  refreshHz: null,
  colorFormat: null,
  colorDepth: null,
  link: null,
  frlRate: null,
  dsc: null,
  quantization: null,
  dynamicRange: null,
};

function unanswered(name: string) {
  return () => Promise.reject(new Error(`The fake API has no ${name}.`));
}

/** A KvmApi with empty lists and logs; any other call rejects unless `overrides` answers it. */
export function fakeApi(overrides: Partial<KvmApi> = {}): KvmApi {
  return {
    listSwitches: async () => [],
    listMachines: async () => [],
    listPresets: async () => [],
    getLog: async () => ({ lines: [], complete: true }),
    getRequest: unanswered("getRequest"),
    requestInput: unanswered("requestInput"),
    requestMachine: unanswered("requestMachine"),
    requestPreset: unanswered("requestPreset"),
    createSwitch: unanswered("createSwitch"),
    updateSwitch: unanswered("updateSwitch"),
    deleteSwitch: unanswered("deleteSwitch"),
    createMachine: unanswered("createMachine"),
    updateMachine: unanswered("updateMachine"),
    deleteMachine: unanswered("deleteMachine"),
    expectCurrent: unanswered("expectCurrent"),
    createPreset: unanswered("createPreset"),
    updatePreset: unanswered("updatePreset"),
    deletePreset: unanswered("deletePreset"),
    resetDevice: unanswered("resetDevice"),
    updateDevice: unanswered("updateDevice"),
    createSetup: unanswered("createSetup"),
    confirmSetup: unanswered("confirmSetup"),
    cancelSetup: unanswered("cancelSetup"),
    openEvents: unanswered("openEvents"),
    ...overrides,
  };
}

/** A 4-input ESPHome switch, on input 1, every input with a source; `values` changes any of it. */
export function testSwitch(id: string, key: string, values: Partial<KvmSwitch> = {}): KvmSwitch {
  const inputCount = values.inputCount ?? 4;
  const inputs: SwitchInputStatus[] = Array.from({ length: inputCount }, (_, i) => ({
    input: i + 1,
    label: null,
    source: "receiving",
    signal: unknownSignal,
  }));
  return {
    id,
    key,
    name: key,
    inputCount,
    readsState: true,
    connection: { kind: "esphome", address: "http://192.0.2.10" },
    state: "on",
    activeInput: 1,
    inputs,
    output: "transmitting",
    outputSignal: unknownSignal,
    outputFailure: null,
    signalCheck: null,
    ...values,
  };
}

/** A request's status as `GET /api/switch-requests/{id}` and its events give it. */
export function testRequest(
  requestId: string,
  switchId: string,
  input: number,
  status: SwitchRequest["status"],
): SwitchRequest {
  const at = "2026-12-08T12:00:00Z";
  return { requestId, switchId, input, status, createdAt: at, updatedAt: at };
}

/** Log lines `epoch-from` … `epoch-to`, each saying its number. */
export function testLines(epoch: string, from: number, to: number): SwitchLogLine[] {
  return Array.from({ length: to - from + 1 }, (_, i) => ({
    id: `${epoch}-${from + i}`,
    source: "serial",
    text: `line ${from + i}`,
    receivedAt: "2026-12-08T12:00:00Z",
  }));
}

/** Lets queued microtasks and timers of 0 ms run: store notifications, awaited fakes. */
export function settle(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 0));
}
