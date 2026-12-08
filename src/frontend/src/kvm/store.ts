import type { KvmApi } from "./api.js";
import { batchMessage, failedMessage, isUnauthorized, requestMessage } from "./messages.js";
import type {
  DeviceSetup,
  KvmEvent,
  KvmSwitch,
  Machine,
  Profile,
  SwitchLog,
  SwitchLogLine,
  SwitchRequest,
  SwitchRequestStatus,
  SwitchTarget,
} from "./types.js";

/** Whether the live events are flowing: `signed-out` once the API answered 401. */
export type StreamStatus = "connecting" | "streaming" | "reconnecting" | "signed-out";

/** A request this page made and is waiting on. */
interface Waited {
  switchId: string;
  input: number;
  status: SwitchRequestStatus;
}

/** Where a plain message shows: a switch's card, or the machines or profiles card. */
export type NoteSlot = string | "machines" | "profiles";

const keptLines = 500;
const finished = new Set<SwitchRequestStatus>(["done", "superseded", "failed"]);

function seqOf(lineId: string): number {
  return Number(lineId.slice(lineId.lastIndexOf("-") + 1));
}

function epochOf(lineId: string): string {
  return lineId.slice(0, lineId.lastIndexOf("-"));
}

/** `existing` and `incoming` without repeats, in order: by number when they're all from one run of the service. */
export function mergeLines(existing: SwitchLogLine[], incoming: SwitchLogLine[]): SwitchLogLine[] {
  const seen = new Set(existing.map((l) => l.id));
  const merged = [...existing];
  for (const line of incoming) {
    if (seen.has(line.id)) continue;
    seen.add(line.id);
    merged.push(line);
  }
  const epoch = merged[0] ? epochOf(merged[0].id) : "";
  if (merged.every((l) => epochOf(l.id) === epoch))
    merged.sort((a, b) => seqOf(a.id) - seqOf(b.id));
  return merged.slice(-keptLines);
}

/**
 * The control panel's state, kept to the API's: a snapshot (`GET`) on the stream's first `hello` and on each
 * `resync`, the events after it. Events that arrive while a snapshot loads wait and are applied after it, in
 * order: each carries its entity in full, so the end state is the latest, never older than the snapshot.
 */
export class KvmStore {
  readonly switches = new Map<string, KvmSwitch>();
  readonly machines = new Map<string, Machine>();
  readonly profiles = new Map<string, Profile>();
  readonly setups = new Map<string, DeviceSetup>();
  readonly logs = new Map<string, SwitchLogLine[]>();
  readonly notes = new Map<NoteSlot, string>();
  status: StreamStatus = "connecting";
  loaded = false;

  private readonly listeners = new Set<() => void>();
  private readonly waited = new Map<string, Waited>();
  private readonly early = new Map<string, SwitchRequest>();
  private readonly sending = new Map<string, number>();
  private readonly shownLogs = new Set<string>();
  private buffer: KvmEvent[] | null = null;
  private again = false;
  private notifying = false;

  constructor(private readonly api: KvmApi) {}

  /** Calls `listener` after each change, at most once per task; returns the unsubscribe. */
  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  /** The switches by key. */
  switchList(): KvmSwitch[] {
    return [...this.switches.values()].sort((a, b) => a.key.localeCompare(b.key));
  }

  machineList(): Machine[] {
    return [...this.machines.values()].sort((a, b) => a.name.localeCompare(b.name));
  }

  profileList(): Profile[] {
    return [...this.profiles.values()].sort((a, b) => a.name.localeCompare(b.name));
  }

  /** The input a switch is being switched to, while a request for it is under way. */
  pendingInput(switchId: string): number | null {
    let pending = this.sending.get(switchId) ?? null;
    for (const w of this.waited.values()) {
      if (w.switchId === switchId && (w.status === "pending" || w.status === "pressing"))
        pending = w.input;
    }
    return pending;
  }

  /** What an input is called: its label, else the machine that sits on it, else `Input N`. */
  inputName(kvmSwitch: KvmSwitch, input: number): string {
    const label = kvmSwitch.inputs.find((i) => i.input === input)?.label;
    if (label) return label;
    const machine = this.machineList().find((m) =>
      m.inputs.some((t) => t.switchId === kvmSwitch.id && t.input === input),
    );
    return machine?.name ?? `Input ${input}`;
  }

  /** Whether every switch the machine sits on shows its input. */
  isActive(targets: SwitchTarget[]): boolean {
    return (
      targets.length > 0 &&
      targets.every((t) => {
        const kvmSwitch = this.switches.get(t.switchId);
        return kvmSwitch?.state === "on" && kvmSwitch.activeInput === t.input;
      })
    );
  }

  setStatus(status: StreamStatus): void {
    if (this.status === status) return;
    this.status = status;
    this.changed();
  }

  /** One event from the stream. */
  handle(event: KvmEvent): void {
    if (event.type === "heartbeat") return;
    if (event.type === "hello") {
      if (!this.loaded) void this.resync();
      return;
    }
    if (event.type === "resync") {
      void this.resync();
      return;
    }
    if (this.buffer) {
      this.buffer.push(event);
      return;
    }
    this.apply(event);
    this.changed();
  }

  /** Re-reads everything shown: switches, machines, profiles, the requests waited on and the logs shown. */
  async resync(): Promise<void> {
    if (this.buffer) {
      this.again = true;
      return;
    }
    this.buffer = [];
    try {
      const [switches, machines, profiles] = await Promise.all([
        this.api.listSwitches(),
        this.api.listMachines(),
        this.api.listProfiles(),
      ]);
      replace(this.switches, switches);
      replace(this.machines, machines);
      replace(this.profiles, profiles);
      for (const id of this.logs.keys()) if (!this.switches.has(id)) this.logs.delete(id);
      await Promise.all([...this.waited.keys()].map((id) => this.refreshRequest(id)));
      await Promise.all(
        [...this.shownLogs].filter((id) => this.switches.has(id)).map((id) => this.readLog(id)),
      );
      this.loaded = true;
    } catch (error) {
      if (isUnauthorized(error)) this.status = "signed-out";
    } finally {
      const buffered = this.buffer ?? [];
      this.buffer = null;
      for (const event of buffered) this.apply(event);
      this.changed();
      if (this.again) {
        this.again = false;
        void this.resync();
      }
    }
  }

  /** Loads a switch's log once; events keep it current after that. */
  async showLog(switchId: string): Promise<void> {
    if (this.shownLogs.has(switchId)) return;
    this.shownLogs.add(switchId);
    try {
      await this.readLog(switchId);
    } catch {
      this.shownLogs.delete(switchId);
    }
    this.changed();
  }

  /** Asks the switch for an input; the card pulses until the request finishes. */
  async requestInput(switchId: string, input: number): Promise<void> {
    const name = this.switches.get(switchId)?.name ?? "The switch";
    this.notes.delete(switchId);
    this.sending.set(switchId, input);
    this.changed();
    try {
      this.follow(switchId, input, await this.api.requestInput(switchId, input));
    } catch (error) {
      this.refused(switchId, requestMessage(error, name), error);
    } finally {
      if (this.sending.get(switchId) === input) this.sending.delete(switchId);
      this.changed();
    }
  }

  /** "Switch all here": every switch the machine sits on, all or none. */
  switchAllHere(machineId: string): Promise<void> {
    const machine = this.machines.get(machineId);
    return machine
      ? this.requestAll("machines", machine.inputs, () => this.api.requestMachine(machineId))
      : Promise.resolve();
  }

  /** Applies the profile: each of its switches, all or none. */
  applyProfile(profileId: string): Promise<void> {
    const profile = this.profiles.get(profileId);
    return profile
      ? this.requestAll("profiles", profile.inputs, () => this.api.requestProfile(profileId))
      : Promise.resolve();
  }

  /** The active input of each switch that shows one: what "New profile from current inputs" saves. */
  currentInputs(): SwitchTarget[] {
    return this.switchList()
      .filter((s) => s.state === "on" && s.activeInput !== null)
      .map((s) => ({ switchId: s.id, input: s.activeInput as number }));
  }

  /** Saves the current inputs as a profile; the API's refusal (a taken name) is thrown. */
  async saveCurrentAsProfile(name: string, idempotencyKey: string): Promise<Profile> {
    const profile = await this.api.createProfile(
      { name, inputs: this.currentInputs() },
      idempotencyKey,
    );
    this.profiles.set(profile.id, profile);
    this.changed();
    return profile;
  }

  /** Marks the store signed out (a 401 anywhere) or back once signed in. */
  signedOut(): void {
    this.setStatus("signed-out");
  }

  /** Shows what a component just wrote before its event arrives (an event later replaces it). */
  putSwitch(value: KvmSwitch): void {
    this.switches.set(value.id, value);
    this.changed();
  }

  putMachine(value: Machine): void {
    this.machines.set(value.id, value);
    this.changed();
  }

  putProfile(value: Profile): void {
    this.profiles.set(value.id, value);
    this.changed();
  }

  putSetup(value: DeviceSetup): void {
    this.setups.set(value.id, value);
    this.changed();
  }

  private async requestAll(
    slot: "machines" | "profiles",
    targets: SwitchTarget[],
    ask: () => Promise<{ requests: { switchId: string; input: number; requestId: string }[] }>,
  ) {
    this.notes.delete(slot);
    for (const t of targets) {
      this.notes.delete(t.switchId);
      this.sending.set(t.switchId, t.input);
    }
    this.changed();
    try {
      for (const r of (await ask()).requests) this.follow(r.switchId, r.input, r.requestId);
    } catch (error) {
      const nameOf = (key: string) => this.switchList().find((s) => s.key === key)?.name ?? null;
      this.refused(slot, batchMessage(error, nameOf), error);
    } finally {
      for (const t of targets)
        if (this.sending.get(t.switchId) === t.input) this.sending.delete(t.switchId);
      this.changed();
    }
  }

  private refused(slot: NoteSlot, message: string, error: unknown): void {
    this.notes.set(slot, message);
    if (isUnauthorized(error)) this.status = "signed-out";
  }

  // A request whose end came on the stream before its 202 did is finished at once.
  private follow(switchId: string, input: number, requestId: string): void {
    const early = this.early.get(requestId);
    if (early) {
      this.early.delete(requestId);
      this.finish(early);
      return;
    }
    this.waited.set(requestId, { switchId, input, status: "pending" });
  }

  private async refreshRequest(requestId: string): Promise<void> {
    try {
      this.updateRequest(await this.api.getRequest(requestId));
    } catch {
      this.waited.delete(requestId);
    }
  }

  private updateRequest(request: SwitchRequest): void {
    const waited = this.waited.get(request.requestId);
    if (!waited) {
      if (finished.has(request.status)) {
        this.early.set(request.requestId, request);
        for (const id of [...this.early.keys()].slice(0, -50)) this.early.delete(id);
      }
      return;
    }
    waited.status = request.status;
    if (finished.has(request.status)) {
      this.waited.delete(request.requestId);
      this.finish(request);
    }
  }

  private finish(request: SwitchRequest): void {
    if (request.status !== "failed") return;
    const name = this.switches.get(request.switchId)?.name ?? "The switch";
    this.notes.set(request.switchId, failedMessage(request, name));
  }

  private async readLog(switchId: string): Promise<void> {
    const lines = this.logs.get(switchId) ?? [];
    const after = lines.at(-1)?.id;
    this.mergeLog(switchId, await this.api.getLog(switchId, after), after);
  }

  private mergeLog(switchId: string, log: SwitchLog, after: string | undefined): void {
    const lines = this.logs.get(switchId) ?? [];
    this.logs.set(
      switchId,
      after && !log.complete ? log.lines.slice(-keptLines) : mergeLines(lines, log.lines),
    );
  }

  private apply(event: KvmEvent): void {
    switch (event.type) {
      case "switch.state": {
        const { type: _, ...kvmSwitch } = event;
        this.switches.set(kvmSwitch.id, kvmSwitch);
        break;
      }
      case "switch.removed":
        this.switches.delete(event.id);
        this.logs.delete(event.id);
        this.notes.delete(event.id);
        for (const [id, w] of this.waited) if (w.switchId === event.id) this.waited.delete(id);
        break;
      case "switch-request": {
        const { type: _, ...request } = event;
        this.updateRequest(request);
        break;
      }
      case "switch.log":
        this.logs.set(event.switchId, mergeLines(this.logs.get(event.switchId) ?? [], event.lines));
        break;
      case "machine.changed": {
        const { type: _, ...machine } = event;
        this.machines.set(machine.id, machine);
        break;
      }
      case "machine.removed":
        this.machines.delete(event.id);
        break;
      case "profile.changed": {
        const { type: _, ...profile } = event;
        this.profiles.set(profile.id, profile);
        break;
      }
      case "profile.removed":
        this.profiles.delete(event.id);
        break;
      case "device-setup": {
        const { type: _, ...setup } = event;
        this.setups.set(setup.id, setup);
        break;
      }
    }
  }

  private changed(): void {
    if (this.notifying) return;
    this.notifying = true;
    queueMicrotask(() => {
      this.notifying = false;
      for (const listener of this.listeners) listener();
    });
  }
}

function replace<T extends { id: string }>(map: Map<string, T>, values: T[]): void {
  map.clear();
  for (const value of values) map.set(value.id, value);
}
