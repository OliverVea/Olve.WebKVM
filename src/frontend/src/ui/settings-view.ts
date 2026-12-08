import { ApiError } from "../api-client.js";
import { escapeHtml } from "../base-element.js";
import { newIdempotencyKey } from "../kvm/api.js";
import { errorMessage } from "../kvm/messages.js";
import { showsSignalOf, signalLine } from "../kvm/signal.js";
import type { KvmSwitch, Machine, SwitchTarget } from "../kvm/types.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

type Section = "switches" | "machines" | "presets";

interface SwitchForm {
  key: string;
  name: string;
  inputCount: number;
  address: string;
  readsState: boolean;
  labels: string[];
}

interface TargetForm {
  name: string;
  inputs: Record<string, number>;
}

/** What is being edited: a new or existing switch, machine or preset (`id` null for a new one). */
type Editing =
  | { section: "switches"; id: string | null; form: SwitchForm }
  | { section: "machines" | "presets"; id: string | null; form: TargetForm };

/**
 * `<settings-view>` — the switches, machines and presets: add, change and remove each; a device switch's device
 * reset to setup or offered new firmware; Add device. A machine shows the signal it expects on each switch, takes it
 * from the live one ("Use current as expected", only while a switch shows the machine's signal) and drops it ("Clear
 * expected"). A remove, a clear, and a device reset, asks once more in place.
 */
export class SettingsView extends LiveElement {
  static readonly tagName = "settings-view";

  private editing: Editing | null = null;
  private confirming: string | null = null;
  private readonly notes: Partial<Record<Section, string>> = {};
  private idempotencyKey = newIdempotencyKey();

  protected styles(): string {
    return `${base}
      .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 18px; align-items: start; }
      @media (max-width: 760px) { .grid { grid-template-columns: 1fr; } }
      section { margin-bottom: 18px; }
      .actions { display: flex; gap: 6px; flex-wrap: wrap; justify-content: flex-end; }
      .small { appearance: none; cursor: pointer; font: inherit; font-size: .78rem; font-weight: 600; color: var(--accent);
        background: transparent; border: 1px solid var(--line); border-radius: 8px; padding: 6px 10px; white-space: nowrap; }
      .small.danger { color: var(--warn); }
      .small:disabled { opacity: .45; cursor: default; }
      .small:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
      .prow { flex-wrap: wrap; }
      form { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; padding: 13px;
        border: 1px solid var(--accent); border-radius: 11px; background: var(--surface-2); }
      form .wide { grid-column: 1 / -1; }
      form .check { flex-direction: row; align-items: center; gap: 8px; }
      form .buttons { grid-column: 1 / -1; display: flex; gap: 8px; justify-content: flex-end; }
      form input, form select { background: var(--surface); }
      .labels { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
      .cancel { appearance: none; background: none; border: none; color: var(--muted); font: inherit; font-size: .82rem; cursor: pointer; }
      .stack-rows { display: flex; flex-direction: column; gap: 8px; }
    `;
  }

  protected template(): string {
    return `<div class="grid">
      <div>${this.switchesSection()}</div>
      <div>${this.targetSection("machines")}${this.targetSection("presets")}</div>
    </div>`;
  }

  // --- switches -----------------------------------------------------------------------------

  private switchesSection(): string {
    const { store } = this.app;
    const rows = store
      .switchList()
      .map((s) =>
        this.editing?.section === "switches" && this.editing.id === s.id
          ? this.switchForm(this.editing.form, s)
          : this.switchRow(s),
      )
      .join("");
    const adding =
      this.editing?.section === "switches" && this.editing.id === null
        ? this.switchForm(this.editing.form, null)
        : "";
    const note = this.notes.switches;
    return `<section><h2>Switches</h2><div class="card"><div class="stack-rows">
      ${rows}${adding}
      ${adding ? "" : `<button class="ghost" data-add="switches" data-focus="add-switches">+ Add an ESPHome switch</button>`}
      <a class="ghost" href="#/add-device">+ Add device</a>
    </div>${note ? `<p class="note" role="status">${escapeHtml(note)}</p>` : ""}</div></section>`;
  }

  private switchRow(s: KvmSwitch): string {
    const connection = s.connection;
    const how =
      connection.kind === "esphome"
        ? `ESPHome ${escapeHtml(connection.address)}`
        : `Device, firmware ${escapeHtml(connection.firmware || "—")}${connection.needsSetup ? ", needs setup" : ""}${
            connection.updateAvailable
              ? `, ${escapeHtml(connection.updateAvailable)} available`
              : ""
          }`;
    const device =
      connection.kind === "device"
        ? `${this.confirmable(`reset-${s.id}`, "Reset device", "Reset", `data-reset="${s.id}"`)}${
            connection.updateAvailable
              ? `<button class="small" data-update="${s.id}">Update firmware</button>`
              : ""
          }`
        : "";
    return `<div class="prow"><div class="meta"><div class="pn">${escapeHtml(s.name)}</div>
      <div class="pd">${escapeHtml(s.key)} · ${s.inputCount} inputs · ${how}</div></div>
      <div class="actions"><button class="small" data-edit="switches" data-id="${s.id}">Edit</button>${device}${this.confirmable(
        `remove-${s.id}`,
        "Remove",
        "Remove",
        `data-remove="switches" data-id="${s.id}"`,
      )}</div></div>`;
  }

  // A button that asks once more in place: `label`, then "<confirm>?" and Keep.
  private confirmable(slot: string, label: string, confirm: string, attributes: string): string {
    return this.confirming === slot
      ? `<button class="small danger" ${attributes} data-focus="${slot}-yes">${confirm}?</button><button class="small" data-keep>Keep</button>`
      : `<button class="small danger" data-confirm="${slot}" data-focus="${slot}">${label}</button>`;
  }

  private switchForm(form: SwitchForm, editing: KvmSwitch | null): string {
    const esphome = !editing || editing.connection.kind === "esphome";
    const labels = Array.from(
      { length: form.inputCount },
      (_, i) =>
        `<input aria-label="Label of input ${i + 1}" placeholder="Input ${i + 1}" maxlength="40" data-label="${i}" data-focus="f-label-${i}" value="${escapeHtml(form.labels[i] ?? "")}">`,
    ).join("");
    return `<form data-form="switches">
      <label class="field">Name<input name="name" required maxlength="80" value="${escapeHtml(form.name)}" data-focus="f-name"></label>
      <label class="field">Key<input name="key" required maxlength="40" pattern="[a-z0-9][a-z0-9-]{0,39}" value="${escapeHtml(form.key)}" data-focus="f-key"></label>
      ${esphome ? `<label class="field wide">Address<input name="address" ${editing ? "" : "required"} placeholder="http://192.0.2.10" value="${escapeHtml(form.address)}" data-focus="f-address"></label>` : ""}
      <label class="field">Inputs<select name="inputCount" data-focus="f-inputCount" data-value="${form.inputCount}">${[
        1, 2, 3, 4,
      ]
        .map((n) => `<option>${n}</option>`)
        .join("")}</select></label>
      <label class="field check"><input type="checkbox" name="readsState"${form.readsState ? " checked" : ""} data-focus="f-readsState"> Reads state (JP1)</label>
      <div class="field wide">Labels<div class="labels">${labels}</div></div>
      <div class="buttons"><button class="cancel" type="button" data-cancel>Cancel</button><button class="apply" type="submit">${editing ? "Save" : "Add"}</button></div>
    </form>`;
  }

  // --- machines and presets ----------------------------------------------------------------

  private targetSection(section: "machines" | "presets"): string {
    const { store } = this.app;
    const sets = section === "machines" ? store.machineList() : store.presetList();
    const noun = section === "machines" ? "machine" : "preset";
    const rows = sets
      .map((set) =>
        this.editing?.section === section && this.editing.id === set.id
          ? this.targetForm(section, this.editing.form)
          : `<div class="prow"><div class="meta"><div class="pn">${escapeHtml(set.name)}</div><div class="pd">${this.where(set.inputs)}</div>${
              section === "machines" ? this.expected(set as Machine) : ""
            }</div>
            <div class="actions"><button class="small" data-edit="${section}" data-id="${set.id}">Edit</button>${
              section === "machines" ? this.signalButtons(set as Machine) : ""
            }${this.confirmable(
              `remove-${set.id}`,
              "Remove",
              "Remove",
              `data-remove="${section}" data-id="${set.id}"`,
            )}</div></div>`,
      )
      .join("");
    const adding =
      this.editing?.section === section && this.editing.id === null
        ? this.targetForm(section, this.editing.form)
        : "";
    const note = this.notes[section];
    return `<section><h2>${section === "machines" ? "Machines" : "Presets"}</h2><div class="card"><div class="stack-rows">
      ${rows}${adding}
      ${adding ? "" : `<button class="ghost" data-add="${section}" data-focus="add-${section}">+ Add ${noun}</button>`}
    </div>${note ? `<p class="note" role="status">${escapeHtml(note)}</p>` : ""}</div></section>`;
  }

  // A line per switch the machine expects a signal on: `Desk KVM: 4K120 · 4:4:4 · 24-bit · FRL 2 · DSC`.
  private expected(machine: Machine): string {
    const { store } = this.app;
    return machine.expectedSignals
      .map((e) => {
        const name = store.switches.get(e.switchId)?.name ?? "Switch";
        return `<div class="pd tnum">${escapeHtml(name)}: ${escapeHtml(signalLine(e.signal) ?? "—")}</div>`;
      })
      .join("");
  }

  private signalButtons(machine: Machine): string {
    const shows = showsSignalOf(machine, this.app.store.switches);
    const use = shows
      ? `<button class="small" data-expect="${machine.id}" data-focus="expect-${machine.id}">Use current as expected</button>`
      : `<button class="small" disabled title="No switch shows this machine's signal now: switch to it first">Use current as expected</button>`;
    const clear = machine.expectedSignals.length
      ? this.confirmable(
          `clear-${machine.id}`,
          "Clear expected",
          "Clear",
          `data-clear="${machine.id}"`,
        )
      : "";
    return `${use}${clear}`;
  }

  private where(targets: SwitchTarget[]): string {
    const { store } = this.app;
    return targets
      .map((t) => {
        const s = store.switches.get(t.switchId);
        return s ? `${escapeHtml(s.name)} → ${t.input}` : null;
      })
      .filter(Boolean)
      .join("  ·  ");
  }

  private targetForm(section: "machines" | "presets", form: TargetForm): string {
    const { store } = this.app;
    const switches = store
      .switchList()
      .map(
        (s) =>
          `<label class="field">${escapeHtml(s.name)}<select data-target="${s.id}" data-focus="f-target-${s.id}" data-value="${form.inputs[s.id] ?? ""}"><option value="">${
            section === "machines" ? "Not wired" : "Leave as is"
          }</option>${Array.from({ length: s.inputCount }, (_, i) => i + 1)
            .map((n) => `<option value="${n}">${escapeHtml(store.inputName(s, n))} (${n})</option>`)
            .join("")}</select></label>`,
      )
      .join("");
    return `<form data-form="${section}">
      <label class="field wide">Name<input name="name" required maxlength="60" value="${escapeHtml(form.name)}" data-focus="f-name"></label>
      ${switches}
      <div class="buttons"><button class="cancel" type="button" data-cancel>Cancel</button><button class="apply" type="submit">${
        this.editing?.id ? "Save" : "Add"
      }</button></div>
    </form>`;
  }

  // --- wiring -------------------------------------------------------------------------------

  protected afterRender(): void {
    const on = (selector: string, handler: (element: HTMLElement) => void) => {
      for (const element of this.queryAll<HTMLElement>(selector))
        element.addEventListener("click", () => handler(element));
    };
    on("[data-add]", (b) => this.startEditing(b.dataset.add as Section, null));
    on("[data-edit]", (b) => this.startEditing(b.dataset.edit as Section, b.dataset.id as string));
    on("[data-cancel]", () => this.stopEditing());
    on("[data-confirm]", (b) => {
      this.confirming = b.dataset.confirm as string;
      this.invalidate();
    });
    on("[data-keep]", () => {
      this.confirming = null;
      this.invalidate();
    });
    on(
      "[data-remove]",
      (b) => void this.removeItem(b.dataset.remove as Section, b.dataset.id as string),
    );
    on("[data-expect]", (b) => void this.expectCurrent(b.dataset.expect as string));
    on("[data-clear]", (b) => void this.clearExpected(b.dataset.clear as string));
    on(
      "[data-reset]",
      (b) =>
        void this.device(
          "switches",
          () => this.app.api.resetDevice(b.dataset.reset as string),
          "The device was told to reset to setup.",
        ),
    );
    on(
      "[data-update]",
      (b) =>
        void this.device(
          "switches",
          () => this.app.api.updateDevice(b.dataset.update as string),
          "The device was offered the firmware.",
        ),
    );

    const form = this.query<HTMLFormElement>("form[data-form]");
    if (!form || !this.editing) return;
    form.addEventListener("input", () => this.readForm(form));
    form.addEventListener("change", () => {
      this.readForm(form);
      this.invalidate();
    });
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      this.readForm(form);
      void this.save();
    });
  }

  private startEditing(section: Section, id: string | null): void {
    const { store } = this.app;
    this.confirming = null;
    this.notes[section] = "";
    this.idempotencyKey = newIdempotencyKey();
    if (section === "switches") {
      const s = id ? store.switches.get(id) : undefined;
      this.editing = {
        section,
        id,
        form: {
          key: s?.key ?? "",
          name: s?.name ?? "",
          inputCount: s?.inputCount ?? 4,
          address: s?.connection.kind === "esphome" ? s.connection.address : "",
          readsState: s?.readsState ?? true,
          labels: Array.from(
            { length: 4 },
            (_, i) => s?.inputs.find((x) => x.input === i + 1)?.label ?? "",
          ),
        },
      };
    } else {
      const set = id
        ? (section === "machines" ? store.machines : store.presets).get(id)
        : undefined;
      this.editing = {
        section,
        id,
        form: {
          name: set?.name ?? "",
          inputs: Object.fromEntries((set?.inputs ?? []).map((t) => [t.switchId, t.input])),
        },
      };
    }
    this.invalidate();
    this.query<HTMLInputElement>("form input")?.focus();
  }

  private stopEditing(): void {
    this.editing = null;
    this.invalidate();
  }

  private readForm(form: HTMLFormElement): void {
    const editing = this.editing;
    if (!editing) return;
    const value = (name: string) =>
      (form.elements.namedItem(name) as HTMLInputElement | null)?.value ?? "";
    if (editing.section === "switches") {
      const f = editing.form;
      f.name = value("name");
      f.key = value("key");
      f.address = value("address");
      f.inputCount = Number(value("inputCount")) || f.inputCount;
      f.readsState =
        (form.elements.namedItem("readsState") as HTMLInputElement | null)?.checked ?? f.readsState;
      for (const input of form.querySelectorAll<HTMLInputElement>("[data-label]"))
        f.labels[Number(input.dataset.label)] = input.value;
    } else {
      const f = editing.form;
      f.name = value("name");
      f.inputs = {};
      for (const select of form.querySelectorAll<HTMLSelectElement>("[data-target]")) {
        if (select.value) f.inputs[select.dataset.target as string] = Number(select.value);
      }
    }
  }

  private async save(): Promise<void> {
    const editing = this.editing;
    if (!editing) return;
    const { api, store } = this.app;
    try {
      if (editing.section === "switches") {
        const f = editing.form;
        const labels = f.labels
          .slice(0, f.inputCount)
          .map((label, i) => ({ input: i + 1, label: label.trim() }))
          .filter((l) => l.label);
        const settings = {
          key: f.key.trim(),
          name: f.name.trim(),
          inputCount: f.inputCount,
          readsState: f.readsState,
          labels,
        };
        const current = editing.id ? store.switches.get(editing.id) : undefined;
        const saved = editing.id
          ? await api.updateSwitch(editing.id, {
              ...settings,
              connection:
                current?.connection.kind === "esphome" && f.address.trim()
                  ? { address: f.address.trim() }
                  : undefined,
            })
          : await api.createSwitch(
              { ...settings, connection: { address: f.address.trim() } },
              this.idempotencyKey,
            );
        store.putSwitch(saved);
      } else {
        const f = editing.form;
        const body = {
          name: f.name.trim(),
          inputs: Object.entries(f.inputs).map(([switchId, input]) => ({ switchId, input })),
        };
        if (editing.section === "machines") {
          store.putMachine(
            editing.id
              ? await api.updateMachine(editing.id, body)
              : await api.createMachine(body, this.idempotencyKey),
          );
        } else {
          store.putPreset(
            editing.id
              ? await api.updatePreset(editing.id, body)
              : await api.createPreset(body, this.idempotencyKey),
          );
        }
      }
      this.notes[editing.section] = "";
      this.editing = null;
    } catch (error) {
      this.notes[editing.section] = errorMessage(error);
      if (error instanceof ApiError && error.status !== 0)
        this.idempotencyKey = newIdempotencyKey();
    }
    this.invalidate();
  }

  private async removeItem(section: Section, id: string): Promise<void> {
    const { api } = this.app;
    this.confirming = null;
    try {
      await (section === "switches"
        ? api.deleteSwitch(id)
        : section === "machines"
          ? api.deleteMachine(id)
          : api.deletePreset(id));
      this.notes[section] = "";
    } catch (error) {
      this.notes[section] = errorMessage(error);
    }
    this.invalidate();
  }

  private async expectCurrent(id: string): Promise<void> {
    const { api, store } = this.app;
    try {
      store.putMachine(await api.expectCurrent(id));
      this.notes.machines = "";
    } catch (error) {
      this.notes.machines = errorMessage(error);
    }
    this.invalidate();
  }

  private async clearExpected(id: string): Promise<void> {
    const { api, store } = this.app;
    this.confirming = null;
    const machine = store.machines.get(id);
    if (!machine) return;
    try {
      store.putMachine(
        await api.updateMachine(id, {
          name: machine.name,
          inputs: machine.inputs,
          expectedSignals: [],
        }),
      );
      this.notes.machines = "";
    } catch (error) {
      this.notes.machines = errorMessage(error);
    }
    this.invalidate();
  }

  private async device(section: Section, act: () => Promise<void>, done: string): Promise<void> {
    this.confirming = null;
    try {
      await act();
      this.notes[section] = done;
    } catch (error) {
      this.notes[section] = errorMessage(error);
    }
    this.invalidate();
  }
}
