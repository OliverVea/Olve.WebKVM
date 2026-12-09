import { escapeHtml } from "../base-element.js";
import {
  activeSignal,
  FIELD_LABELS,
  hints,
  shownMismatches,
  signalLine,
  warnIcon,
} from "../kvm/signal.js";
import type { KvmSwitch } from "../kvm/types.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

/** The pill of a switch: its state, or `switching…` while a request for it is under way. */
export function pill(kvmSwitch: KvmSwitch, switching: boolean): string {
  const [kind, text] = switching
    ? ["busy", "switching…"]
    : {
        on: ["on", "on"],
        off: ["off", "off"],
        starting: ["busy", "starting…"],
        unknown: ["off", "unknown"],
        unavailable: ["warn", "unavailable"],
      }[kvmSwitch.state];
  return `<span class="pill ${kind}"><span class="d"></span>${text}</span>`;
}

/**
 * `<switch-list>` — a card per switch: its name, its key and its state, and a button per input. The active input
 * is pressed; the input being switched to pulses; an input with no source detected is dashed and faint, and still
 * switches; an input with no video (a sleeping PC) has a faint label. Under the buttons, while the switch is on, the
 * active input's HDMI signal, or `No video · PC asleep?`; when it falls short of what the machine on that input
 * expects, a warning icon by the pill, a row per mismatch and the fix. A failing output shows the warning icon, its
 * reason in place of the signal and the fix. A refused or failed request says why under them.
 */
export class SwitchList extends LiveElement {
  static readonly tagName = "switch-list";

  protected styles(): string {
    return `${base}
      .sw-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; margin-bottom: 12px; }
      .sw-name { font-family: var(--font-head); font-weight: 600; font-size: 1.06rem; display: flex; align-items: center; gap: 9px; min-width: 0; }
      .kind { font-size: .72rem; color: var(--faint); font-weight: 500; font-family: var(--font-body); }
      .inputs { display: grid; grid-template-columns: repeat(4, 1fr); gap: 8px; }
      .inbtn {
        appearance: none; cursor: pointer; font: inherit; font-weight: 600; color: var(--fg); background: var(--surface-2);
        border: 1px solid var(--line); border-radius: 10px; padding: 12px 0; text-align: center; min-width: 0;
        transition: transform .05s, border-color .12s, background .12s;
      }
      .inbtn .n { display: block; font-size: 1.18rem; font-family: var(--font-head); }
      .inbtn .lab { display: block; font-size: .68rem; color: var(--muted); margin-top: 2px; padding: 0 4px;
        white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
      .inbtn:hover { border-color: var(--accent); }
      .inbtn:active { transform: translateY(1px); }
      .inbtn[aria-pressed="true"] { background: var(--accent-soft); border-color: var(--accent); color: var(--fg); }
      .inbtn[aria-pressed="true"] .lab { color: var(--accent); }
      .inbtn:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
      .inbtn.switching { border-color: var(--busy); background: color-mix(in srgb, var(--busy) 16%, transparent); color: var(--fg);
        animation: pulse 1.1s ease-in-out infinite; }
      .inbtn.switching .lab { color: var(--busy); }
      .inbtn.empty { opacity: .55; color: var(--faint); background: transparent; border-style: dashed; }
      .inbtn.empty .n, .inbtn.empty .lab { color: var(--faint); }
      .inbtn.empty:hover { border-color: var(--accent); opacity: .8; }
      .pills { display: flex; gap: 8px; align-items: center; justify-content: flex-end; }
      .sig { margin: 10px 0 0; font-size: .76rem; color: var(--muted); }
      .sig.unknown { color: var(--faint); }
      .mis { list-style: none; margin: 8px 0 0; padding: 0; font-size: .78rem; display: grid; grid-template-columns: auto 1fr; gap: 2px 10px; }
      .mis .k { color: var(--muted); }
      .mis .v { color: var(--warn); font-weight: 600; }
      .mis .x { color: var(--faint); font-weight: 400; }
      .fix { margin: 6px 0 0; font-size: .76rem; color: var(--muted); }
      .inbtn.novideo .lab, .inbtn.novideo[aria-pressed="true"] .lab { color: var(--faint); }
      .sig.out { color: var(--warn); font-weight: 600; }
      @keyframes pulse {
        0%, 100% { box-shadow: 0 0 0 0 color-mix(in srgb, var(--busy) 50%, transparent); border-color: var(--busy); }
        50% { box-shadow: 0 0 0 7px color-mix(in srgb, var(--busy) 0%, transparent); border-color: color-mix(in srgb, var(--busy) 55%, var(--line)); }
      }
    `;
  }

  protected template(): string {
    const { store } = this.app;
    const switches = store.switchList();
    if (switches.length === 0) {
      return store.loaded
        ? `<div class="card"><p class="empty-note">No switches yet. Add one in <a href="#/settings">Settings</a>.</p></div>`
        : "";
    }
    return `<div class="stack">${switches.map((s) => this.card(s)).join("")}</div>`;
  }

  private card(kvmSwitch: KvmSwitch): string {
    const { store } = this.app;
    const pending = store.pendingInput(kvmSwitch.id);
    const buttons = kvmSwitch.inputs
      .map(({ input, source }) => {
        const empty = source === "none";
        const noVideo = source === "noVideo";
        const active = kvmSwitch.state === "on" && kvmSwitch.activeInput === input;
        const classes = [
          "inbtn",
          empty ? "empty" : "",
          noVideo ? "novideo" : "",
          pending === input ? "switching" : "",
        ]
          .filter(Boolean)
          .join(" ");
        const label = empty ? "—" : escapeHtml(store.inputName(kvmSwitch, input));
        const title = empty
          ? ` title="No source detected — switch anyway"`
          : noVideo
            ? ` title="No video — PC asleep?"`
            : "";
        return `<button class="${classes}" aria-pressed="${active}"${title} data-input="${input}" data-focus="${kvmSwitch.id}-${input}"><span class="n tnum">${input}</span><span class="lab">${label}</span></button>`;
      })
      .join("");
    const note = store.notes.get(kvmSwitch.id);
    const degraded = kvmSwitch.signalCheck?.status === "degraded" ? kvmSwitch.signalCheck : null;
    const failure = kvmSwitch.outputFailure;
    return `<div class="card" data-switch="${kvmSwitch.id}">
      <div class="sw-head"><div class="sw-name">${escapeHtml(kvmSwitch.name)} <span class="kind">${escapeHtml(kvmSwitch.key)}</span></div><div class="pills">${
        failure ? warnIcon(failure.reason) : degraded ? warnIcon("Signal not as expected") : ""
      }${pill(kvmSwitch, pending !== null)}</div></div>
      <div class="inputs">${buttons}</div>
      ${kvmSwitch.state === "on" ? this.signal(kvmSwitch) : ""}
      ${note ? `<p class="note" role="status">${escapeHtml(note)}</p>` : ""}
    </div>`;
  }

  // The live signal, then, when degraded, a row per mismatch (a wrong link's FRL rate and DSC are implied) and the fix.
  // A failing output's reason and fix, or an active input with no video, in its place.
  private signal(kvmSwitch: KvmSwitch): string {
    const failure = kvmSwitch.outputFailure;
    if (failure) {
      return `<p class="sig out" role="status">${escapeHtml(failure.reason)}</p><p class="fix">${escapeHtml(failure.hint)}</p>`;
    }
    const active = kvmSwitch.inputs.find((i) => i.input === kvmSwitch.activeInput);
    if (active?.source === "noVideo") return `<p class="sig unknown">No video · PC asleep?</p>`;
    const line = signalLine(activeSignal(kvmSwitch));
    const sig = line
      ? `<p class="sig tnum">${escapeHtml(line)}</p>`
      : `<p class="sig unknown">Signal unknown</p>`;
    const check = kvmSwitch.signalCheck;
    if (check?.status !== "degraded") return sig;
    const rows = shownMismatches(check)
      .map(
        (m) =>
          `<li class="k">${FIELD_LABELS[m.field]}</li><li class="v">${escapeHtml(m.actual)} <span class="x">(expected ${escapeHtml(m.expected)})</span></li>`,
      )
      .join("");
    return `${sig}<ul class="mis" role="status">${rows}</ul><p class="fix">${escapeHtml(hints(check).join(" "))}</p>`;
  }

  protected afterRender(): void {
    for (const card of this.queryAll<HTMLElement>("[data-switch]")) {
      const switchId = card.dataset.switch as string;
      card.addEventListener("click", (event) => {
        const button = (event.target as Element).closest<HTMLButtonElement>("[data-input]");
        if (button) void this.app.store.requestInput(switchId, Number(button.dataset.input));
      });
    }
  }
}
