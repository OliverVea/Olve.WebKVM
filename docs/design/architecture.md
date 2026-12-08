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
| Device link | Each switch has a `connection` and `readsState`. An ESPHome switch's connection is its XIAO's `address` (http or https, host and port only; not a secret); the XIAOs' ESPHome credentials are one shared pair in configuration (an optional Secret when deployed), never in the API; without them the service starts and its ESPHome switches stay unavailable, so a deployment with only device switches needs no Secret. A device switch's connection is its device, made by device setup. A switch with `readsState: false` is done once its XIAO takes the press, its state `unknown`. |
| State | `unavailable` (the service is not connected to the XIAO) next to `unknown` (connected, no state), as Home Assistant has them. A request to an unavailable switch answers 503 `xiao-unreachable`. Removing a switch fails its waiting and pressing requests (`switch-removed`) and streams `switch.removed`. |
| Presets | A named set of inputs for some or all of the switches, applied in one go, is a **preset** (`/api/presets`, `presets.json`). "Profile" is left to the `wkvm` CLI's instance profiles, as in `pl` and `reg`. |
| CLI | `wkvm`, built as `pl` and `reg` are (bun on the generated client), shipped only from each instance (`/download`, `/install.sh`, `/install.ps1`); switching doesn't wait unless `--wait` is given ([cli.md](cli.md)). Nothing depends on it. |
| Deploy | Through Olve.Pipelines, from a public GitHub repo (`OliverVea/Olve.WebKVM`); not set up yet. |

## Devices (decided; the service side is built, the firmware isn't)

The design and what is still open: [device-link.md](device-link.md).

| Area | Decision |
| --- | --- |
| Firmware | WebKVM's own XIAO firmware in Rust, one generic image configured at setup, replacing ESPHome; the ESPHome driver stays until then. The XIAO is single-purpose: Home Assistant and every other integration go through WebKVM's API. |
| Device contract | Its own TypeSpec contract (namespace, compile, output, route, device credentials), out of the public OpenAPI document and the SPA's client; only the types that mean the same on both sides are shared. |
| Transport | One TLS WebSocket per device, opened by the device, carrying message unions; no broker. |
| Reach | The home LAN only, for now. The link is served by the cluster's Traefik on the node's LAN address, under a LAN host name with a Let's Encrypt certificate, with only `/device/link` routed. Internet and VPN access are on the roadmap. |
| Setup | The device's setup Wi-Fi with a plain form and a one-time setup code from WebKVM, confirmed the other way by a code the device shows; setup Wi-Fi again only after an explicit reset. |
