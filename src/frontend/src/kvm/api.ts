import {
  deviceSetupsCancel,
  deviceSetupsConfirm,
  deviceSetupsCreate,
  eventsStream,
  machinesCreate,
  machinesDelete,
  machinesExpectCurrent,
  machinesList,
  machinesRequest,
  machinesUpdate,
  presetsCreate,
  presetsDelete,
  presetsList,
  presetsRequest,
  presetsUpdate,
  switchesCreate,
  switchesDelete,
  switchesList,
  switchesRequest,
  switchesResetDevice,
  switchesUpdate,
  switchesUpdateDevice,
  switchLogsGet,
  switchRequestsGet,
} from "@api/index";
import { type ApiClient, unwrap } from "../api-client.js";
import type {
  DeviceSetup,
  DeviceSetupSettings,
  IssuedDeviceSetup,
  KvmEvent,
  KvmSwitch,
  Machine,
  MachineSettings,
  NewSwitch,
  Preset,
  PresetSettings,
  SwitchLog,
  SwitchRequest,
  SwitchRequestsReceipt,
  SwitchSettings,
} from "./types.js";

/**
 * A new `Idempotency-Key`: a random UUID. `crypto.randomUUID` exists only in a secure context, and the panel is
 * also opened over plain HTTP on the LAN, where `crypto.getRandomValues` still is.
 */
export function newIdempotencyKey(): string {
  if (typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/** One connection to `GET /api/events`: its events until it ends, and whether it ended in an error. */
export interface EventConnection {
  events: AsyncIterable<KvmEvent>;
  /** The error that ended it, once it has ended; undefined after a normal close. */
  error(): unknown;
}

/** What the control panel asks of the API; {@link createKvmApi} is the generated client's. */
export interface KvmApi {
  listSwitches(): Promise<KvmSwitch[]>;
  listMachines(): Promise<Machine[]>;
  listPresets(): Promise<Preset[]>;
  getRequest(requestId: string): Promise<SwitchRequest>;
  getLog(switchId: string, after?: string): Promise<SwitchLog>;
  requestInput(switchId: string, input: number): Promise<string>;
  requestMachine(machineId: string): Promise<SwitchRequestsReceipt>;
  requestPreset(presetId: string): Promise<SwitchRequestsReceipt>;
  createSwitch(body: NewSwitch, idempotencyKey: string): Promise<KvmSwitch>;
  updateSwitch(id: string, body: SwitchSettings): Promise<KvmSwitch>;
  deleteSwitch(id: string): Promise<void>;
  createMachine(body: MachineSettings, idempotencyKey: string): Promise<Machine>;
  updateMachine(id: string, body: MachineSettings): Promise<Machine>;
  deleteMachine(id: string): Promise<void>;
  /** "Use current as expected": the machine, expecting the signal a switch shows of it now. */
  expectCurrent(id: string): Promise<Machine>;
  createPreset(body: PresetSettings, idempotencyKey: string): Promise<Preset>;
  updatePreset(id: string, body: PresetSettings): Promise<Preset>;
  deletePreset(id: string): Promise<void>;
  resetDevice(switchId: string): Promise<void>;
  updateDevice(switchId: string): Promise<void>;
  createSetup(body: DeviceSetupSettings): Promise<IssuedDeviceSetup>;
  confirmSetup(id: string, code: string): Promise<DeviceSetup>;
  cancelSetup(id: string): Promise<void>;
  /** Opens the event stream once, never retrying: the caller reconnects. */
  openEvents(
    signal: AbortSignal,
    lastEventId: string | undefined,
    onId: (id: string) => void,
  ): Promise<EventConnection>;
}

export function createKvmApi(client: ApiClient): KvmApi {
  return {
    listSwitches: () => unwrap(switchesList({ client })),
    listMachines: () => unwrap(machinesList({ client })),
    listPresets: () => unwrap(presetsList({ client })),
    getRequest: (requestId) => unwrap(switchRequestsGet({ client, path: { requestId } })),
    getLog: (id, after) =>
      unwrap(switchLogsGet({ client, path: { id }, query: after ? { after } : undefined })),
    requestInput: async (id, input) =>
      (await unwrap(switchesRequest({ client, path: { id }, body: { input } }))).requestId,
    requestMachine: (id) => unwrap(machinesRequest({ client, path: { id } })),
    requestPreset: (id) => unwrap(presetsRequest({ client, path: { id } })),
    createSwitch: (body, key) =>
      unwrap(switchesCreate({ client, body, headers: { "Idempotency-Key": key } })),
    updateSwitch: (id, body) => unwrap(switchesUpdate({ client, path: { id }, body })),
    deleteSwitch: async (id) => {
      await unwrap(switchesDelete({ client, path: { id } }));
    },
    createMachine: (body, key) =>
      unwrap(machinesCreate({ client, body, headers: { "Idempotency-Key": key } })),
    updateMachine: (id, body) => unwrap(machinesUpdate({ client, path: { id }, body })),
    deleteMachine: async (id) => {
      await unwrap(machinesDelete({ client, path: { id } }));
    },
    expectCurrent: (id) => unwrap(machinesExpectCurrent({ client, path: { id } })),
    createPreset: (body, key) =>
      unwrap(presetsCreate({ client, body, headers: { "Idempotency-Key": key } })),
    updatePreset: (id, body) => unwrap(presetsUpdate({ client, path: { id }, body })),
    deletePreset: async (id) => {
      await unwrap(presetsDelete({ client, path: { id } }));
    },
    resetDevice: async (id) => {
      await unwrap(switchesResetDevice({ client, path: { id } }));
    },
    updateDevice: async (id) => {
      await unwrap(switchesUpdateDevice({ client, path: { id } }));
    },
    createSetup: (body) => unwrap(deviceSetupsCreate({ client, body })),
    confirmSetup: (id, code) =>
      unwrap(deviceSetupsConfirm({ client, path: { id }, body: { code } })),
    cancelSetup: async (id) => {
      await unwrap(deviceSetupsCancel({ client, path: { id } }));
    },
    openEvents: async (signal, lastEventId, onId) => {
      let failure: unknown;
      const { stream } = await eventsStream({
        client,
        signal,
        headers: lastEventId ? { "Last-Event-ID": lastEventId } : undefined,
        sseMaxRetryAttempts: 1,
        onSseEvent: (event) => {
          if (event.id) onId(event.id);
        },
        onSseError: (error) => {
          failure = error ?? new Error("The event stream failed.");
        },
      });
      return { events: stream as AsyncIterable<KvmEvent>, error: () => failure };
    },
  };
}
