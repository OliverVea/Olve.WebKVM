// Test support: the app context over a fake API, and a component mounted in the page. Only tests import it.
import type { KvmApi } from "../kvm/api.js";
import { fakeApi, settle } from "../kvm/fake-api.js";
import { KvmStore } from "../kvm/store.js";
import { type AuthView, provide } from "./context.js";
import { defineElements } from "./elements.js";

/** Signed out, or signed in as `name`. */
export function fakeAuth(name: string | null = null): AuthView {
  return {
    isAuthenticated: () => name !== null,
    userName: () => name,
    login: () => {},
    logout: () => {},
    onChange: () => () => {},
  };
}

/** Provides a store over `api` (a fake answering only `overrides`) and defines the elements. */
export function fakeApp(overrides: Partial<KvmApi> = {}, auth: AuthView = fakeAuth()) {
  const api = fakeApi(overrides);
  const store = new KvmStore(api);
  store.loaded = true;
  provide({ store, api, auth });
  defineElements();
  return { api, store };
}

/** `<tag attributes>` in the page, rendered, and its shadow root. */
export async function mount(tag: string, attributes: Record<string, string> = {}) {
  document.body.replaceChildren();
  const element = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  document.body.append(element);
  await settle();
  return { element, root: element.shadowRoot as ShadowRoot };
}

/** Sets a form control's value and tells the form, as typing or picking would. */
export function fill(control: HTMLInputElement | HTMLSelectElement, value: string): void {
  control.value = value;
  control.dispatchEvent(new Event("input", { bubbles: true }));
  control.dispatchEvent(new Event("change", { bubbles: true }));
}
