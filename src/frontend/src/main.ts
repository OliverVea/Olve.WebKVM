import "@fontsource/inter/latin-400.css";
import "@fontsource/inter/latin-500.css";
import "@fontsource/inter/latin-600.css";
import "@fontsource/space-grotesk/latin-500.css";
import "@fontsource/space-grotesk/latin-600.css";
import "@fontsource/space-grotesk/latin-700.css";

import { createClient } from "./api-client.js";
import * as auth from "./auth/oidc.js";
import { createKvmApi } from "./kvm/api.js";
import { LiveEvents } from "./kvm/live-events.js";
import { KvmStore } from "./kvm/store.js";
import { registerServiceWorker } from "./pwa/register.js";
import { showUpdateBanner } from "./pwa/update-banner.js";
import { type AuthView, provide } from "./ui/context.js";
import { defineElements } from "./ui/elements.js";

// Every call rides the current access token; a 401 refreshes it and retries once.
const client = createClient(window.location.origin, {
  getToken: auth.getAccessToken,
  onUnauthorized: auth.refresh,
});
const api = createKvmApi(client);
const store = new KvmStore(api);
const live = new LiveEvents(api, store);

const authView: AuthView = {
  isAuthenticated: auth.isAuthenticated,
  userName: () => {
    const user = auth.getUser();
    return user?.name ?? user?.preferred_username ?? user?.email ?? null;
  },
  login: () => void auth.login().catch(() => {}),
  logout: () => auth.logout(),
  onChange: auth.onChange,
};

provide({ store, api, auth: authView });
defineElements();

// A sign-in after the API said the page isn't signed in starts the events over (and with them the snapshot).
auth.onChange(() => {
  if (auth.isAuthenticated() && store.status === "signed-out") live.start();
});

// OIDC first (a redirect callback, or a stored session), but never more than 3 s: with auth disabled or the
// provider down, the panel still loads.
const settled = new Promise((resolve) => setTimeout(resolve, 3000));
void Promise.race([auth.init().catch(() => false), settled]).then(() => live.start());

// The service worker exists only in a build (`bun run dev` has none) and needs a secure context.
if (import.meta.env.PROD && "serviceWorker" in navigator && window.isSecureContext)
  registerServiceWorker({ onUpdate: showUpdateBanner }).catch(() => {});
