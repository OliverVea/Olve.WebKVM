
## Switches

| Area | Decision |
| --- | --- |
| Configuration | Switches are runtime configuration, managed through the API (`POST`, `PUT` and `DELETE /api/switches`) and persisted through the snapshot store (`switches.json`), never appsettings. A key is unique: a taken one answers 409. Creating accepts an `Idempotency-Key`. |
| Device link | Each switch has its XIAO's `address` (http or https, host and port only; not a secret) and `readsState`. The XIAOs' credentials are one shared pair in configuration (a Secret when deployed), never in the API. A switch with `readsState: false` is done once its XIAO takes the press, its state unknown. |
| State | `unavailable` (the service is not connected to the XIAO) next to `unknown` (connected, no state), as Home Assistant has them. A request to an unavailable switch answers 503 `xiao-unreachable`. Removing a switch fails its waiting and pressing requests (`switch-removed`) and streams `switch.removed`. |
| Deploy | Through Olve.Pipelines, from a public GitHub repo (`OliverVea/Olve.WebKVM`); not set up yet. |
# Olve.WebKVM — Architecture

> Technical decisions, stated or agreed by the owner. The next milestones are in [roadmap.md](roadmap.md).
> The repo setup comes from the `olve-api` template; how to build it is in [CONTRIBUTING.md](../../CONTRIBUTING.md).

## Stack

| Area | Decision |
| --- | --- |
| Installable app | The template's `--pwa` option (on by default) makes the SPA a PWA: a manifest, icons, a service worker that caches the app shell and offers each new build. Web Push is not the template's: it belongs to a service, Olve.Push. |
| Template parity | The template lists its cross-cutting features, each with a check, in `template-features.json`; each service records the template version it synced with and its opt-outs (with a reason) in `.template.json`; `tools/template-parity.ts` reports the gaps and never gates. Features that flow up from a service carry their origin. |
| Sign-in | A bundled Dex per service (GitHub upstream, under `/dex` on the service's host), as in Olve.Pipelines: an allow-list, and machine tokens in place of client credentials. The pipeline's `auth` can point at an existing Dex instead (`bundled: false`). |

## Switches

| Area | Decision |
| --- | --- |
| Configuration | Switches are runtime configuration, managed through the API (`POST`, `PUT` and `DELETE /api/switches`) and persisted through the snapshot store (`switches.json`), never appsettings. A key is unique: a taken one answers 409. Creating accepts an `Idempotency-Key`. |
| Device link | Each switch has its XIAO's `address` (http or https, host and port only; not a secret) and `readsState`. The XIAOs' credentials are one shared pair in configuration (a Secret when deployed), never in the API. A switch with `readsState: false` is done once its XIAO takes the press, its state `unknown`. |
| State | `unavailable` (the service is not connected to the XIAO) next to `unknown` (connected, no state), as Home Assistant has them. A request to an unavailable switch answers 503 `xiao-unreachable`. Removing a switch fails its waiting and pressing requests (`switch-removed`) and streams `switch.removed`. |
| Deploy | Through Olve.Pipelines, from a public GitHub repo (`OliverVea/Olve.WebKVM`); not set up yet. |
