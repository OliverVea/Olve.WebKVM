import { escapeHtml } from "../base-element.js";
import type { SwitchLogLine } from "../kvm/types.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

const storageKey = "webkvm.log-switch";

function remembered(): string | null {
  try {
    return localStorage.getItem(storageKey);
  } catch {
    return null;
  }
}

function remember(switchId: string): void {
  try {
    localStorage.setItem(storageKey, switchId);
  } catch {
    // A private window: the choice lasts this page only.
  }
}

function clock(at: string): string {
  const d = new Date(at);
  const z = (n: number) => String(n).padStart(2, "0");
  return `${z(d.getHours())}:${z(d.getMinutes())}:${z(d.getSeconds())}`;
}

/**
 * `<log-panel>` — one switch's log as it arrives: the switch picked in its header (remembered per browser), and
 * whether the live events are streaming. New lines are appended, never the whole log redrawn, and it keeps to the
 * bottom while you're there.
 */
export class LogPanel extends LiveElement {
  static readonly tagName = "log-panel";

  private shown: string[] = [];
  private shownSwitch: string | null = null;

  private selected(): string | null {
    const { store } = this.app;
    const wanted = remembered();
    if (wanted && store.switches.has(wanted)) return wanted;
    return store.switchList()[0]?.id ?? null;
  }

  override refresh(): void {
    super.refresh();
    this.syncLines();
  }

  protected styles(): string {
    return `${base}
      .log { background: var(--surface); border: 1px solid var(--line); border-radius: var(--radius); overflow: hidden; }
      .lh { display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 11px 14px; border-bottom: 1px solid var(--line); }
      .lh h3 { font-size: .86rem; min-width: 0; }
      .lh select {
        appearance: none; font-family: var(--font-head); font-size: .86rem; font-weight: 700; color: var(--fg);
        background: transparent; border: none; padding: 0 16px 0 0; width: auto; cursor: pointer;
        background-image: linear-gradient(45deg, transparent 50%, var(--faint) 50%), linear-gradient(135deg, var(--faint) 50%, transparent 50%);
        background-position: calc(100% - 7px) 55%, calc(100% - 3px) 55%; background-size: 4px 4px; background-repeat: no-repeat;
      }
      .stream {
        font-family: ui-monospace, "SFMono-Regular", Menlo, Consolas, monospace; font-size: .74rem; line-height: 1.7;
        padding: 10px 14px; max-height: 240px; min-height: 3.4em; overflow: auto; color: var(--muted);
      }
      .stream div { white-space: pre-wrap; overflow-wrap: anywhere; }
      .stream b { color: var(--fg); font-weight: 600; }
      .stream .t { color: var(--faint); }
    `;
  }

  protected template(): string {
    const { store } = this.app;
    const switches = store.switchList();
    const selected = this.selected();
    const pill = {
      streaming: `<span class="pill on"><span class="d"></span>streaming</span>`,
      connecting: `<span class="pill busy"><span class="d"></span>connecting…</span>`,
      reconnecting: `<span class="pill busy"><span class="d"></span>reconnecting…</span>`,
      "signed-out": `<span class="pill off"><span class="d"></span>signed out</span>`,
    }[store.status];
    const title =
      switches.length > 1
        ? `<select aria-label="Switch" data-focus="pick" data-value="${selected}">${switches
            .map((s) => `<option value="${s.id}">${escapeHtml(s.key)}</option>`)
            .join("")}</select>`
        : escapeHtml(switches[0]?.key ?? "");
    return `<div class="log"><div class="lh"><h3>${title}</h3>${pill}</div><div class="stream" role="log"></div></div>`;
  }

  protected afterRender(): void {
    this.shown = [];
    this.shownSwitch = null;
    this.query<HTMLSelectElement>("select")?.addEventListener("change", (event) => {
      remember((event.target as HTMLSelectElement).value);
      this.syncLines();
    });
  }

  private line(line: SwitchLogLine, key: string): string {
    return `<span class="t">${clock(line.receivedAt)}</span>  <b>${escapeHtml(key)}</b> ${escapeHtml(line.text)}`;
  }

  private syncLines(): void {
    const stream = this.query<HTMLElement>(".stream");
    const switchId = this.selected();
    if (!stream || !switchId) return;
    const { store } = this.app;
    void store.showLog(switchId);
    const key = store.switches.get(switchId)?.key ?? "";
    const lines = store.logs.get(switchId) ?? [];
    const atBottom = stream.scrollTop + stream.clientHeight >= stream.scrollHeight - 8;

    // Append when the lines shown are still the start of the log (less any the log dropped from its front);
    // otherwise (another switch, a log read again, older lines filled in) draw it again.
    const last = this.shownSwitch === switchId ? this.shown.at(-1) : undefined;
    let from = -1;
    for (let i = lines.length - 1; last !== undefined && i >= 0; i--) {
      if (lines[i]?.id === last) {
        from = i;
        break;
      }
    }
    if (from < 0 || from + 1 > this.shown.length) {
      stream.replaceChildren();
      from = -1;
    } else {
      for (let dropped = this.shown.length - (from + 1); dropped > 0; dropped--)
        stream.firstElementChild?.remove();
    }
    const added = lines.slice(from + 1);
    for (const line of added) {
      const div = document.createElement("div");
      div.innerHTML = this.line(line, key);
      stream.append(div);
    }
    this.shown = lines.map((l) => l.id);
    this.shownSwitch = switchId;
    if (added.length && (atBottom || from < 0)) stream.scrollTop = stream.scrollHeight;
  }
}
