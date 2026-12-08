import * as auth from "./auth/oidc.js";
import { escapeHtml } from "./base-element.js";

import { registerServiceWorker } from "./pwa/register.js";
import { showUpdateBanner } from "./pwa/update-banner.js";

// --- auth bar: log in / who's-logged-in + log out ---
const bar = document.querySelector<HTMLElement>("#auth");

function renderAuthBar(): void {
  if (!bar) return;
  if (auth.isAuthenticated()) {
    const u = auth.getUser();
    const who = u?.name ?? u?.preferred_username ?? u?.email ?? "Signed in";
    bar.innerHTML = `<span class="who">${escapeHtml(who)}</span><button id="logout">Log out</button>`;
    bar.querySelector<HTMLButtonElement>("#logout")?.addEventListener("click", () => auth.logout());
  } else {
    bar.innerHTML = `<button id="login">Log in</button>`;
    bar
      .querySelector<HTMLButtonElement>("#login")
      ?.addEventListener("click", () => void auth.login());
  }
}

auth.onChange(renderAuthBar);

// Bootstrap OIDC — completes the redirect callback if this load is one, otherwise restores a
// persisted session — then reflect the result.
auth
  .init()
  .then(renderAuthBar)
  .catch(() => renderAuthBar());

// The service worker exists only in a build (`bun run dev` has none) and needs a secure context.
if (import.meta.env.PROD && "serviceWorker" in navigator && window.isSecureContext)
  registerServiceWorker({ onUpdate: showUpdateBanner }).catch(() => {});
