import { BaseElement, escapeHtml } from "../base-element.js";
import { context } from "./context.js";
import { LiveElement } from "./live-element.js";
import { base } from "./styles.js";

/** The page a hash shows: the panel (`#/`), Settings (`#/settings`) or Add device (`#/add-device`). */
export type Route = "panel" | "settings" | "add-device";

export function routeOf(hash: string): Route {
  if (hash === "#/settings") return "settings";
  if (hash === "#/add-device") return "add-device";
  return "panel";
}

/** `<auth-bar>` — who is signed in and Log out; Log in only once the API said the page isn't signed in. */
export class AuthBar extends LiveElement {
  static readonly tagName = "auth-bar";

  private stopAuth: (() => void) | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this.stopAuth = this.app.auth.onChange(() => this.refresh());
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.stopAuth?.();
    this.stopAuth = null;
  }

  protected styles(): string {
    return `${base}
      :host { display: flex; align-items: center; gap: 12px; }
      .who { font-size: .84rem; color: var(--muted); }
      .apply { font-size: .8rem; padding: 6px 12px; }
    `;
  }

  protected template(): string {
    const { auth, store } = this.app;
    if (auth.isAuthenticated()) {
      return `<span class="who">${escapeHtml(auth.userName() ?? "Signed in")}</span><button class="link" data-logout>Log out</button>`;
    }
    return store.status === "signed-out" ? `<button class="apply" data-login>Log in</button>` : "";
  }

  protected afterRender(): void {
    this.query("[data-login]")?.addEventListener("click", () => this.app.auth.login());
    this.query("[data-logout]")?.addEventListener("click", () => this.app.auth.logout());
  }
}

/**
 * `<kvm-app>` — the page: the header, then the panel (switches; machines, profiles and the serial log), Settings or
 * Add device, by the URL's hash. It renders on a route change only; the components inside follow the store.
 */
export class KvmApp extends BaseElement {
  static readonly tagName = "kvm-app";

  private route: Route | null = null;
  private readonly onHash = () => this.show(routeOf(location.hash));

  connectedCallback(): void {
    context();
    window.addEventListener("hashchange", this.onHash);
    this.onHash();
  }

  disconnectedCallback(): void {
    window.removeEventListener("hashchange", this.onHash);
  }

  private show(route: Route): void {
    if (route === this.route) return;
    this.route = route;
    this.render();
  }

  protected styles(): string {
    return `${base}
      .wrap { max-width: 1080px; margin: 0 auto; padding-block: 22px 48px; }
      header.top { display: flex; align-items: baseline; justify-content: space-between; gap: 12px; margin-bottom: 6px; flex-wrap: wrap; }
      .brand { display: flex; align-items: baseline; gap: 10px; }
      .brand h1 { font-size: 1.5rem; letter-spacing: -.02em; }
      .brand .dot { width: 9px; height: 9px; border-radius: 50%; background: var(--accent); align-self: center; }
      nav { display: flex; align-items: center; gap: 16px; font-size: .88rem; }
      nav a { font-weight: 600; text-decoration: none; }
      .grid { display: grid; grid-template-columns: 1.35fr 1fr; gap: 18px; margin-top: 18px; align-items: start; }
      @media (max-width: 760px) { .grid { grid-template-columns: 1fr; } }
      .page { margin-top: 18px; }
      .gap { margin-bottom: 18px; }
      h2.later { margin-top: 18px; }
    `;
  }

  protected template(): string {
    const nav =
      this.route === "panel"
        ? `<a href="#/settings">Settings</a>`
        : `<a href="#/">← Back to the panel</a>`;
    return `<div class="wrap">
      <header class="top">
        <div class="brand"><span class="dot"></span><h1>WebKVM</h1></div>
        <nav>${nav}<auth-bar></auth-bar></nav>
      </header>
      ${this.view()}
    </div>`;
  }

  private view(): string {
    if (this.route === "settings") return `<div class="page"><settings-view></settings-view></div>`;
    if (this.route === "add-device") return `<div class="page"><add-device></add-device></div>`;
    return `<div class="grid">
      <section><h2>Switches</h2><switch-list></switch-list></section>
      <section>
        <h2>Machines</h2><target-list kind="machines" class="gap"></target-list>
        <h2>Profiles</h2><target-list kind="profiles"></target-list>
        <h2 class="later">Serial log</h2><log-panel></log-panel>
      </section>
    </div>`;
  }
}
