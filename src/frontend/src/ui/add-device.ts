import { escapeHtml } from "../base-element.js";
import { errorMessage } from "../kvm/messages.js";
import type { DeviceSetup, IssuedDeviceSetup } from "../kvm/types.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

interface SetupForm {
  key: string;
  name: string;
  inputCount: number;
  readsState: boolean;
  switchId: string;
}

/** `XXXXXXXX` as the device's page asks for it: `XXXX-XXXX`. */
export function formatSetupCode(code: string): string {
  return code.length === 8 ? `${code.slice(0, 4)}-${code.slice(4)}` : code;
}

/**
 * `<add-device>` — sets up a XIAO running WebKVM's firmware: the form (a new switch, or the device of an existing
 * one), then the setup code and the steps on the device's side, then the 6-digit code the device shows. The setup's
 * status follows the live events.
 */
export class AddDevice extends LiveElement {
  static readonly tagName = "add-device";

  private form: SetupForm = { key: "", name: "", inputCount: 4, readsState: true, switchId: "" };
  private issued: IssuedDeviceSetup | null = null;
  private code = "";
  private note = "";
  private busy = false;

  protected styles(): string {
    return `${base}
      .wrap { max-width: 560px; }
      form { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
      form .wide { grid-column: 1 / -1; }
      form .check { flex-direction: row; align-items: center; gap: 8px; }
      .buttons { display: flex; gap: 8px; justify-content: flex-end; grid-column: 1 / -1; margin-top: 4px; }
      .cancel { appearance: none; background: none; border: 1px solid var(--line); border-radius: 9px; color: var(--muted);
        font: inherit; font-size: .82rem; font-weight: 600; padding: 8px 14px; cursor: pointer; }
      .code { font-family: var(--font-head); font-size: 2rem; font-weight: 700; letter-spacing: .08em; margin: 4px 0 2px; }
      .muted { color: var(--muted); font-size: .84rem; margin: 0; }
      ol { margin: 12px 0 0; padding-left: 1.2rem; display: flex; flex-direction: column; gap: 6px; font-size: .9rem; }
      code { font-size: .86rem; background: var(--surface-2); border: 1px solid var(--line); border-radius: 6px; padding: 1px 5px; }
      .status { display: flex; align-items: center; justify-content: space-between; gap: 10px; margin: 16px 0 0; }
      .confirm { display: flex; gap: 8px; margin-top: 10px; }
      .confirm input { font-family: var(--font-head); font-size: 1.2rem; letter-spacing: .2em; max-width: 10ch; }
      h3 { font-size: 1.06rem; margin-bottom: 8px; }
    `;
  }

  private setup(): DeviceSetup | null {
    if (!this.issued) return null;
    return this.app.store.setups.get(this.issued.id) ?? this.issued;
  }

  protected template(): string {
    const setup = this.setup();
    const note = this.note ? `<p class="note" role="status">${escapeHtml(this.note)}</p>` : "";
    return `<div class="wrap"><section><h2>Add device</h2><div class="card">${
      setup && this.issued ? this.progress(setup, this.issued) : this.settingsForm()
    }${note}</div></section></div>`;
  }

  private settingsForm(): string {
    const f = this.form;
    const switches = this.app.store.switchList();
    return `<form>
      <label class="field wide">Set up<select name="switchId" data-focus="switchId" data-value="${f.switchId}"><option value="">A new switch</option>${switches
        .map((s) => `<option value="${s.id}">The device of ${escapeHtml(s.name)}</option>`)
        .join("")}</select></label>
      <label class="field">Name<input name="name" required maxlength="80" value="${escapeHtml(f.name)}" data-focus="name"></label>
      <label class="field">Key<input name="key" required maxlength="40" pattern="[a-z0-9][a-z0-9-]{0,39}" placeholder="desk-kvm" value="${escapeHtml(f.key)}" data-focus="key"></label>
      <label class="field">Inputs<select name="inputCount" data-focus="inputCount" data-value="${f.inputCount}">${[
        1, 2, 3, 4,
      ]
        .map((n) => `<option>${n}</option>`)
        .join("")}</select></label>
      <label class="field check"><input type="checkbox" name="readsState"${f.readsState ? " checked" : ""} data-focus="readsState"> Reads state (JP1)</label>
      <div class="buttons"><a class="cancel" href="#/settings" style="text-decoration:none">Back</a><button class="apply" type="submit"${
        this.busy ? " disabled" : ""
      }>Get a setup code</button></div>
    </form>`;
  }

  private progress(setup: DeviceSetup, issued: IssuedDeviceSetup): string {
    const pill = {
      waiting: `<span class="pill busy"><span class="d"></span>waiting for the device</span>`,
      confirming: `<span class="pill busy"><span class="d"></span>confirm the code</span>`,
      ready: `<span class="pill on"><span class="d"></span>ready</span>`,
      cancelled: `<span class="pill off"><span class="d"></span>cancelled</span>`,
      expired: `<span class="pill off"><span class="d"></span>expired</span>`,
    }[setup.status];
    const until = new Date(setup.expiresAt).toLocaleTimeString([], {
      hour: "2-digit",
      minute: "2-digit",
    });
    const head = `<h3>${escapeHtml(setup.name)} <span class="muted">${escapeHtml(setup.key)}</span></h3>`;
    const status = `<div class="status"><span class="muted">${
      setup.device
        ? `${escapeHtml(setup.device.chip)}, firmware ${escapeHtml(setup.device.firmware)}`
        : "No device yet"
    }</span>${pill}</div>`;

    if (setup.status === "waiting") {
      return `${head}<p class="muted">Setup code, until ${until}</p>
        <div class="code tnum">${escapeHtml(formatSetupCode(issued.setupCode))}</div>
        <ol>
          <li>Join the device's Wi-Fi, <code>WebKVM-setup-…</code>, password <code>webkvm-setup</code>. Its setup page opens by itself, or at <code>http://192.168.4.1/</code>.</li>
          <li>Pick your Wi-Fi and type its password.</li>
          <li>Type the link host <code>${escapeHtml(issued.linkHost)}</code> and the setup code.</li>
          <li>The device shows a 6-digit code; type it here.</li>
        </ol>${status}${this.cancelButton()}`;
    }
    if (setup.status === "confirming") {
      return `${head}<p class="muted">Type the 6-digit code the device's page shows, within 5 minutes. ${setup.attemptsLeft} ${
        setup.attemptsLeft === 1 ? "try" : "tries"
      } left.</p>
        <form class="confirm" data-confirm>
          <input name="code" inputmode="numeric" autocomplete="one-time-code" pattern="[0-9]{6}" maxlength="6" required aria-label="Confirmation code" value="${escapeHtml(this.code)}" data-focus="code">
          <button class="apply" type="submit"${this.busy ? " disabled" : ""}>Confirm</button>
        </form>${status}${this.cancelButton()}`;
    }
    const outcome = {
      ready: `The device is set up; ${escapeHtml(setup.name)} is on the panel.`,
      cancelled:
        "The setup was cancelled: by you, after 3 wrong codes, or because a second device used the setup code.",
      expired: "The setup expired before the device was confirmed.",
    }[setup.status];
    return `${head}<p class="muted">${outcome}</p>${status}
      <div class="buttons"><button class="cancel" data-again>Set up another</button><a class="apply" href="#/" style="text-decoration:none">Done</a></div>`;
  }

  private cancelButton(): string {
    return `<div class="buttons"><button class="cancel" data-cancel>Cancel setup</button></div>`;
  }

  protected afterRender(): void {
    const form = this.query<HTMLFormElement>("form:not([data-confirm])");
    if (form) {
      const read = () => {
        const value = (name: string) =>
          (form.elements.namedItem(name) as HTMLInputElement | null)?.value ?? "";
        this.form = {
          switchId: value("switchId"),
          name: value("name"),
          key: value("key"),
          inputCount: Number(value("inputCount")) || 4,
          readsState:
            (form.elements.namedItem("readsState") as HTMLInputElement | null)?.checked ?? true,
        };
      };
      form.addEventListener("input", read);
      form.addEventListener("change", () => {
        const before = this.form.switchId;
        read();
        if (this.form.switchId !== before) this.prefill();
      });
      form.addEventListener("submit", (event) => {
        event.preventDefault();
        read();
        void this.start();
      });
    }
    const confirm = this.query<HTMLFormElement>("form[data-confirm]");
    confirm?.querySelector("input")?.addEventListener("input", (event) => {
      this.code = (event.target as HTMLInputElement).value.replace(/\D/g, "");
    });
    confirm?.addEventListener("submit", (event) => {
      event.preventDefault();
      void this.confirm();
    });
    this.query("[data-cancel]")?.addEventListener("click", () => void this.cancel());
    this.query("[data-again]")?.addEventListener("click", () => {
      this.issued = null;
      this.code = "";
      this.note = "";
      this.form = { key: "", name: "", inputCount: 4, readsState: true, switchId: "" };
      this.invalidate();
    });
  }

  // Setting up an existing switch's device keeps its settings: start from them.
  private prefill(): void {
    const s = this.app.store.switches.get(this.form.switchId);
    if (s)
      this.form = {
        ...this.form,
        key: s.key,
        name: s.name,
        inputCount: s.inputCount,
        readsState: s.readsState,
      };
    this.invalidate();
  }

  private async start(): Promise<void> {
    const f = this.form;
    this.busy = true;
    this.note = "";
    this.invalidate();
    try {
      this.issued = await this.app.api.createSetup({
        key: f.key.trim(),
        name: f.name.trim(),
        inputCount: f.inputCount,
        readsState: f.readsState,
        switchId: f.switchId || undefined,
      });
    } catch (error) {
      this.note = errorMessage(error);
    }
    this.busy = false;
    this.invalidate();
  }

  private async confirm(): Promise<void> {
    if (!this.issued || !/^\d{6}$/.test(this.code)) {
      this.note = "The code is 6 digits.";
      this.invalidate();
      return;
    }
    this.busy = true;
    this.note = "";
    this.invalidate();
    try {
      this.app.store.putSetup(await this.app.api.confirmSetup(this.issued.id, this.code));
      this.code = "";
    } catch (error) {
      this.note = errorMessage(error);
      this.code = "";
    }
    this.busy = false;
    this.invalidate();
  }

  private async cancel(): Promise<void> {
    const issued = this.issued;
    if (!issued) return;
    try {
      await this.app.api.cancelSetup(issued.id);
      this.app.store.putSetup({ ...(this.setup() ?? issued), status: "cancelled" });
      this.note = "";
    } catch (error) {
      this.note = errorMessage(error);
    }
    this.invalidate();
  }
}
