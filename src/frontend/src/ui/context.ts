import type { KvmApi } from "../kvm/api.js";
import type { KvmStore } from "../kvm/store.js";

/** Who is signed in, and how to sign in and out: `auth/oidc.ts` in the app, a fake in tests. */
export interface AuthView {
  isAuthenticated(): boolean;
  userName(): string | null;
  login(): void;
  logout(): void;
  /** Calls `listener` after each sign-in, refresh and sign-out; returns the unsubscribe. */
  onChange(listener: () => void): () => void;
}

/** What every component reads: the store, the API for writes, and the sign-in. */
export interface AppContext {
  store: KvmStore;
  api: KvmApi;
  auth: AuthView;
}

let current: AppContext | null = null;

/** Set once before the components are created. */
export function provide(context: AppContext): void {
  current = context;
}

export function context(): AppContext {
  if (!current) throw new Error("The app context is not set: call provide() first.");
  return current;
}
