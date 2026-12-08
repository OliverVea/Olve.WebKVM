import { ApiError } from "../api-client.js";
import { escapeHtml } from "../base-element.js";
import { newIdempotencyKey } from "../kvm/api.js";
import { errorMessage } from "../kvm/messages.js";
import { checkSummary, warnIcon } from "../kvm/signal.js";
import type { Machine, SwitchTarget } from "../kvm/types.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

/**
 * `<target-list kind="machines">` — each machine with where it sits ("Desk → 1 · USB → 1"), marked active when
 * every switch shows it, a warning icon when its signal falls short on a switch (the mismatches and the fix in its
 * tooltip), and "Switch all here". `<target-list kind="presets">` — each preset with Apply, and
 * "New preset from current inputs", which asks for a name in place.
 */
export class TargetList extends LiveElement {
  static readonly tagName = "target-list";

  private naming = false;
  private name = "";
  private nameNote = "";
  private idempotencyKey = newIdempotencyKey();

  private get kind(): "machines" | "presets" {
    return this.getString("kind") === "presets" ? "presets" : "machines";
  }

  protected styles(): string {
    return `${base}
      .card { padding: 16px; }
      form { display: flex; gap: 8px; margin-top: 2px; }
      form .apply { flex: none; }
      .cancel { appearance: none; background: none; border: none; color: var(--muted); font: inherit; font-size: .82rem; cursor: pointer; }
    `;
  }

  private where(targets: SwitchTarget[]): string {
    const { store } = this.app;
    return targets
      .map((t) => {
        const kvmSwitch = store.switches.get(t.switchId);
        return kvmSwitch
          ? `${escapeHtml(kvmSwitch.name.split(" ")[0] ?? kvmSwitch.name)} → ${t.input}`
          : null;
      })
      .filter(Boolean)
      .join("  ·  ");
  }

  protected template(): string {
    const { store } = this.app;
    const machines = this.kind === "machines";
    const sets = machines ? store.machineList() : store.presetList();
    const rows = sets
      .map((set) => {
        const active = machines && store.isActive(set.inputs);
        const button = machines
          ? `<button class="apply" data-id="${set.id}" data-focus="${set.id}"${active ? " disabled" : ""}>Switch all here</button>`
          : `<button class="apply" data-id="${set.id}" data-focus="${set.id}">Apply</button>`;
        const warning = machines ? this.warning(set as Machine) : "";
        return `<div class="prow"><div class="meta"><div class="pn">${escapeHtml(set.name)}${active ? ' <span class="hp">active</span>' : ""}${warning}</div><div class="pd">${this.where(set.inputs)}</div></div>${button}</div>`;
      })
      .join("");
    const empty =
      store.loaded && sets.length === 0
        ? `<p class="empty-note">No ${this.kind} yet. Add them in <a href="#/settings">Settings</a>.</p>`
        : "";
    const note = store.notes.get(this.kind);
    return `<div class="card">
      <div class="prof">${rows}${machines ? empty : ""}</div>
      ${machines ? "" : this.newPreset()}
      ${note ? `<p class="note" role="status">${escapeHtml(note)}</p>` : ""}
    </div>`;
  }

  // The machine's degraded checks, one sentence per switch, as the icon's tooltip.
  private warning(machine: Machine): string {
    const { store } = this.app;
    const degraded = machine.signalChecks.filter((c) => c.status === "degraded");
    if (degraded.length === 0) return "";
    const title = degraded
      .map((c) => `${store.switches.get(c.switchId)?.name ?? "Switch"}: ${checkSummary(c)}`)
      .join(" ");
    return warnIcon(title);
  }

  private newPreset(): string {
    if (!this.naming) {
      return `<button class="ghost" data-new data-focus="new">+ New preset from current inputs</button>`;
    }
    return `<form data-name>
        <input aria-label="Preset name" placeholder="Name" maxlength="60" value="${escapeHtml(this.name)}" data-focus="name" required>
        <button class="apply" type="submit">Save</button>
        <button class="cancel" type="button" data-cancel>Cancel</button>
      </form>
      ${this.nameNote ? `<p class="note" role="status">${escapeHtml(this.nameNote)}</p>` : ""}`;
  }

  protected afterRender(): void {
    const { store } = this.app;
    for (const button of this.queryAll<HTMLButtonElement>(".apply[data-id]")) {
      const id = button.dataset.id as string;
      button.addEventListener("click", () => {
        void (this.kind === "machines" ? store.switchAllHere(id) : store.applyPreset(id));
      });
    }
    this.query("[data-new]")?.addEventListener("click", () => {
      this.naming = true;
      this.nameNote = "";
      this.invalidate();
      this.query<HTMLInputElement>("[data-name] input")?.focus();
    });
    this.query("[data-cancel]")?.addEventListener("click", () => {
      this.naming = false;
      this.name = "";
      this.invalidate();
    });
    const form = this.query<HTMLFormElement>("[data-name]");
    form?.querySelector("input")?.addEventListener("input", (event) => {
      this.name = (event.target as HTMLInputElement).value;
    });
    form?.addEventListener("submit", (event) => {
      event.preventDefault();
      void this.save();
    });
  }

  private async save(): Promise<void> {
    const name = this.name.trim();
    if (!name) return;
    try {
      await this.app.store.saveCurrentAsPreset(name, this.idempotencyKey);
      this.naming = false;
      this.name = "";
      this.nameNote = "";
      this.idempotencyKey = newIdempotencyKey();
    } catch (error) {
      this.nameNote = errorMessage(error);
      // A retry after an answer is a new request: the key replays the first answer, whatever the body.
      if (error instanceof ApiError && error.status !== 0)
        this.idempotencyKey = newIdempotencyKey();
    }
    this.invalidate();
  }
}
