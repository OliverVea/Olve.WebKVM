# src/frontend/ — vanilla Web Components + TypeScript

WebKVM's control panel: a no-framework, **vanilla Web Components** app in **TypeScript**, consuming the
backend through a client generated from the contract (DESIGN §2). The panel shows the switches (an input
button each: the active one pressed, the one being switched to pulsing, one with no source dashed), the
machines ("Switch all here"), the profiles (Apply, "New profile from current inputs") and one switch's live
serial log. Settings adds, changes and removes switches, machines and profiles; Add device sets up a XIAO
running WebKVM's firmware. Light and dark follow the system.

## Stance (why it looks like this)

- **Vanilla custom elements, ES modules.** Each component is a standalone `HTMLElement`. No
  React/Vue/Svelte, no always-on reactive runtime.
- **Explicit render — no automatic re-rendering.** The shared
  [`BaseElement`](src/base-element.ts) provides ergonomics only (shadow root, typed
  attribute helpers, a string-template `render()`); it never re-renders on its own.
  Components call `render()` themselves after a state change. *(Hard rule — DESIGN §2.1.)*
- **Litify-later, per component.** A component that outgrows this can `bun add lit` and switch
  *its own* base to `LitElement` for auto-rerender + diffing, while the rest stay vanilla.
  Auto-rerender is always opt-in, never the baseline.
- **TypeScript, with a build step.** DESIGN §2.6 floated plain JS ("no build step"); this
  template uses vanilla TS + Vite so the generated client is consumed with full types.

## Layout

```
src/frontend/
├─ index.html                 the page: the colour tokens (light, dark) and <kvm-app>
├─ vite.config.ts             dev server + API proxy
├─ src/
│  ├─ main.ts                 entry: the fonts, OIDC, the store and its live events, the service worker
│  ├─ base-element.ts         BaseElement — the explicit-render seam + escapeHtml
│  ├─ api-client.ts           client factory (+ optional Bearer auth), unwrap and ApiError (+ Retry-After)
│  ├─ kvm/
│  │  ├─ api.ts               KvmApi: the calls the panel makes, over the generated client
│  │  ├─ store.ts             KvmStore: the snapshot, the events after it, the requests it waits on
│  │  ├─ live-events.ts       follows GET /api/events: Last-Event-ID, backoff, a watchdog, 401 stops
│  │  ├─ messages.ts          refusals in plain words (503 kvm-off, kvm-starting, xiao-unreachable)
│  │  └─ fake-api.ts          test support: a fake KvmApi and test switches
│  └─ ui/
│     ├─ kvm-app.ts           <kvm-app> the page and its routes (#/, #/settings, #/add-device); <auth-bar>
│     ├─ switch-list.ts       <switch-list> a card per switch
│     ├─ target-list.ts       <target-list kind="machines|profiles">
│     ├─ log-panel.ts         <log-panel> one switch's serial log
│     ├─ settings-view.ts     <settings-view> switches, machines and profiles: add, change, remove
│     ├─ add-device.ts        <add-device> the setup code, the steps, the 6-digit confirmation
│     ├─ live-element.ts      LiveElement: a BaseElement that re-renders when the store changed its markup
│     ├─ context.ts, elements.ts, styles.ts   the app context, the element definitions, shared CSS
│     └─ fake-app.ts          test support: the context over a fake API, mount()
```

Components follow the store through `LiveElement`: after each store change a component renders only if its
markup changed, keeping focus (`data-focus`) and the pulse of a switching input. That is still explicit render:
the component, not a framework, decides. The log panel appends new lines instead of drawing the log again.

The SPA is an installable web app (PWA); how its service worker caches and updates is in
[CONTRIBUTING.md](../../CONTRIBUTING.md#the-installable-app-pwa).

```
src/frontend/
├─ public/                    copied into dist/ as is: manifest.webmanifest, icons/
├─ vite-plugin-sw.ts          writes dist/sw.js after the build
└─ src/
   ├─ pwa/                    registers /sw.js, the update flow and <update-banner>; the sw.js generator
   └─ sw/                     the service worker: shell.js, and extensions.js for a service's handlers
```

## Run it

```bash
bun install
(cd ../spec && bun install && bun run build)   # the generated client
bun run dev                                     # http://localhost:5173
```

The dev server proxies `/api` to the backend. Point it
at a running API:

```bash
# against the beta pod (port-forward), matching the default proxy target:
kubectl -n apps-beta port-forward svc/olve-webkvm 18080:80
bun run dev

# or against a local `dotnet run`, or the tailnet host:
VITE_API_TARGET=http://localhost:5080 bun run dev
VITE_API_TARGET=https://olve-webkvm-beta.ovea.pro bun run dev
```

Every `/api` call but `GET /api/auth-config` needs a login — click **Log in** to run the OIDC
flow (see below); the access token is then attached as a Bearer token automatically (otherwise
calls return `401`).

## Authentication (OIDC + PKCE)

Login is a hand-rolled, dependency-free **Authorization Code + PKCE** flow in
[`src/auth/oidc.ts`](src/auth/oidc.ts) (built on `fetch` + Web Crypto):

- **Config is fetched at runtime** from `GET /api/auth-config` (`{ authority, clientId, scopes }`)
  — *not* baked into the bundle, so one build serves beta and prod, each pointing at its own
  Dex. The authority's `.well-known/openid-configuration` supplies the authorize/token URLs.
- **Log in** → PKCE challenge → redirect to Dex (and on to GitHub) → back to `/callback` → code exchanged for
  tokens. The **access token** is kept in memory; the **refresh token** in `localStorage` so a
  reload doesn't force re-login. Tokens refresh **proactively** (before expiry) and on a **401**
  (refresh + retry once). **Log out** clears local state (and ends the provider's session when it has an end-session endpoint; Dex has none).
- Storage is isolated to `store()`/`load()` in `oidc.ts` — swap it (memory-only, or a
  backend-for-frontend httpOnly cookie, which is strictly safer) without touching the flow.

> **Security note.** A SPA that holds tokens in the browser is exposed to XSS exfiltration of the
> refresh token. That's the accepted SPA tradeoff; the safer option is a BFF where the backend
> holds tokens and the browser only gets an httpOnly session cookie.

### The provider this needs

Deployed, the SPA signs in through the chart's **bundled Dex** (`auth.mode: dex`), served under `/dex` on
the app's own host, with GitHub as the upstream. The chart registers the SPA as Dex's public (PKCE, no
secret) static client, `olve-webkvm` (`auth.clientId`), with `https://<host>/callback` as its
redirect URI; `dex.extraRedirectURIs` adds more (e.g. `http://localhost:5173/callback` for a local Vite
against a deployed Dex). Scopes are `openid profile email offline_access` (the last yields a refresh
token), plus `groups` when `auth.allow.orgs` is set. A signed-in user outside `auth.allow` gets `403`.
With `auth.bundled: false` the SPA signs in through an existing Dex at `auth.issuer` instead, where the
same client and redirect URI must be registered.

## Build

```bash
bun run build      # tsc --noEmit (type-check) + vite build → dist/
bun run preview    # serve the built bundle
```

By default this template is **served same-origin**: the [root `Dockerfile`](../Dockerfile) has a
Node stage that runs this build and copies `dist/` into the API's `wwwroot`, so the deployed
backend serves the SPA at `/` and the JSON API at `/api/`, same-origin.

## Test

Unit tests use [Vitest](https://vitest.dev/) with a `happy-dom` environment (custom elements
get a real shadow DOM). Tests live **next to the source** they cover (`*.test.ts`) and are
opt-in — they're not part of `bun run build`, and Vite excludes them from the bundle.

```bash
bun run test          # run once
bun run test:watch
```

The tests cover `BaseElement` (including the "no auto-render on attribute change"
hard rule), `escapeHtml`, `api-client.ts` over generated calls with a faked `fetch` (the
bearer token, 401 → refresh → retry once, problems → `ApiError`), the store (snapshot and buffered
events, requests, logs), the live events (reconnects, backoff, 401) and each component over
`kvm/fake-api.ts`. happy-dom misreads `<option selected>` set through `innerHTML`, so a select names its
value in `data-value` and `LiveElement` sets it.

## Lint & format

Lint *and* format are both handled by [Biome](https://biomejs.dev/) — one dependency-light
binary instead of ESLint + Prettier — configured in [`biome.json`](biome.json).

```bash
bun run lint       # check lint + format, no writes (this is the CI gate)
bun run format     # apply safe lint fixes + formatting
```

Test files may non-null-assert the shadow DOM (`el.shadowRoot!`), so `noNonNullAssertion` is relaxed there.

## Continuous integration

Pushes are gated on the frontend: the pipeline's `test` step runs `bun run lint`, `bun run test` and
`bun run build` here after the contract's build has generated the client. A failure blocks the deploy.
`tools/check.sh` runs the same locally. A headless service deletes this folder, the frontend's lines
in those two places (marked DELETE-WITH-THE-FRONTEND) and the Dockerfile's frontend stage.

## The API client

The client is generated by [Hey API](https://heyapi.dev) from the contract's OpenAPI document into
`../artifacts/clients/ts` (gitignored), imported as `@api/index` and `@api/client` (aliased in
`vite.config.ts` and `tsconfig.json`). Regenerate it after a contract change, and before the first
typecheck, test or build of a fresh checkout:

```bash
cd ../spec && bun run build
```

Components call the generated functions with the client from `api-client.ts`, through `unwrap`,
which returns the body or throws an `ApiError` carrying the status and the contract's problems.
