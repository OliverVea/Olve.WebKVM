import { BaseElement } from "../base-element.js";
import { type AppContext, context } from "./context.js";

/**
 * A component that follows the store: {@link refresh} after each store change renders only when its markup
 * changed, so a pulse keeps running and a button keeps focus while unrelated things change. Still explicit
 * render: nothing renders but `refresh()`.
 */
export abstract class LiveElement extends BaseElement {
  protected app!: AppContext;
  private markup: string | null = null;
  private unsubscribe: (() => void) | null = null;

  connectedCallback(): void {
    this.app = context();
    this.unsubscribe = this.app.store.subscribe(() => this.refresh());
    this.refresh();
  }

  disconnectedCallback(): void {
    this.unsubscribe?.();
    this.unsubscribe = null;
  }

  /** Renders when the markup changed; keeps focus on the control that had it (`data-focus`). */
  refresh(): void {
    const markup = this.template();
    if (markup === this.markup) return;
    this.markup = markup;
    const focused = (this.root.activeElement as HTMLElement | null)?.dataset?.focus;
    this.render();
    // A select shows the value its markup names in `data-value`: set as a property, never left to `selected`.
    for (const select of this.queryAll<HTMLSelectElement>("select[data-value]")) {
      select.value = select.dataset.value ?? "";
    }
    if (focused) this.query<HTMLElement>(`[data-focus="${CSS.escape(focused)}"]`)?.focus();
  }

  /** Forces the next refresh to render, e.g. after local state changed. */
  protected invalidate(): void {
    this.markup = null;
    this.refresh();
  }
}
