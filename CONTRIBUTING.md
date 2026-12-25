# Contributing

## Project structure

```
src/
├── spec/                               The API contract (TypeSpec, one .tsp per area); bun run build → artifacts/ (gitignored):
│                                       openapi.json, the server's generated C# and the Hey API TypeScript client
├── backend/
│   ├── Olve.WebKVM/              The server (minimal API on the generated surface, Native AOT)
│   │   ├── Configuration/              Host, logging, auth, telemetry, API wiring, the error writer
│   │   ├── Switches/                   The switches (runtime configuration through the API, persisted), their observed state (SwitchMonitor) and endpoints
│   │   ├── Requests/                   Switch requests: accepted (202), pressed one at a time per switch, in memory; several at once (SwitchRequestBatch)
│   │   ├── Targets/                    What machines and presets share: the catalog that checks and writes them, create replays
│   │   ├── Machines/                   Machines: a computer and the input it sits on in each switch; "Switch all here"
│   │   ├── Presets/                    Presets: an input per switch for any of them, applied at once
│   │   ├── Drivers/                    IKvmDriver, the XIAO link: in-memory, and ESPHome (the XIAOs' web servers)
│   │   ├── Streaming/                  GET /api/events: the broadcaster and the store-change registration that feeds it
│   │   ├── Stores/                     EntityStore snapshot persistence
│   │   ├── Distribution/               The wkvm downloads and install scripts (/download, /install.sh, /install.ps1)
│   │   └── Health/                     /health
│   ├── Olve.WebKVM.UnitTests/    Unit tests (TUnit + Rocks)
│   └── Olve.WebKVM.ApiTests/     API tests over HTTP (TUnit): in-process, or API_BASE_URL
├── frontend/                           Vanilla Web Components + TypeScript SPA (bun), served from the server's wwwroot
├── cli/                                The wkvm CLI (bun, compiled per platform into the image's cli/); scenarios/ holds its Gherkin features
└── deploy/helm/                        The chart: a ClusterIP Service, no Ingress
.pipelines/                             The Olve.Pipelines pipeline (beta, then prod)
docs/design/                            Architecture and roadmap
docs/STANDARDS.md                       MUST/SHOULD rules for API behaviour, code and tests
tools/check.sh                          The checks; the pipeline's test step runs --full
tools/api-image.sh                      The API tests against the Docker image, or --native the AOT binary (the AOT check)
tools/screenshots.sh                    The SPA's screenshots, every layout and theme (tools/screenshots/: the views, the fake API)
tools/firmware-test.sh                  The firmware's host tests (firmware/protocol)
tools/cli-scenarios.sh                  Installs wkvm from a server and runs its scenarios against it
tools/recordings/                       Recorded answers the CLI's unit tests replay (beta's Dex discovery)
tools/version.cs                        CalVer versions
tools/template-parity.ts                What the olve-api template has that this repo lacks (Template parity)
.template.json                          The template version this repo synced with, and its opt-outs
```

## Build and run

Needs the .NET 11 SDK and [bun](https://bun.sh) (the contract and the frontend).

```bash
dotnet build && dotnet test                             # compiles src/spec/ first (bun)
dotnet run --project src/backend/Olve.WebKVM      # localhost:5000, on the InMemory driver (Development)
cd src/frontend && bun install && bun run dev           # the SPA on Vite, proxying /api
tools/check.sh [--full|--fix|--changed]                 # what the pipeline checks; --fix formats first
```

Against the real XIAOs, run with `--Kvm:Driver EspHome` and their web server credentials in user secrets
(`dotnet user-secrets set "Kvm:EspHome:Username" …` and `"Kvm:EspHome:Password"`, from
`src/backend/Olve.WebKVM`): the same pair as the firmware's `web_server` `auth`. Mind what a request
does there: it presses a real switch's button.

Switches are runtime configuration, never appsettings: add each through the API (`POST /api/switches` with
`key`, `name`, `inputCount`, the XIAO's `address` and `readsState`), change it with `PUT`, remove it with
`DELETE`. A new instance has none.

`git config core.hooksPath .githooks` runs `tools/check.sh --hook` before every push; Claude Code runs it
from the `PreToolUse` hook in `.claude/settings.json`. The hook checks only what changed against the
upstream branch (`--changed`): a docs-only push checks nothing, a backend-only push skips the frontend.
`--full` limits a test run to 15 minutes and dumps a test host that is silent for 5, naming the hung
tests.

### Configuration

Sources, highest first: command-line args (`--Port 9090`), user secrets (`dotnet user-secrets set "Key"
"value"`), environment variables, `appsettings.{Environment}.json`, `appsettings.json`.

| Key | Default | Description |
|-----|---------|-------------|
| `Host` | `localhost` | Listen address |
| `Port` | `5000` | Listen port |
| `Auth:Authority` | — | OIDC issuer (deployed: the bundled Dex, `https://<host>/dex`) |
| `Auth:Audience` | — | JWT audience (the Dex client id) |
| `Auth:FrontendAuthority`, `Auth:FrontendAudience` | — | The SPA's issuer and client id when they differ; also trusted |
| `Auth:Allow:{Subjects,Users,Orgs,Emails}:<n>` | — | Who may sign in (GitHub logins, orgs or `org:team`, verified emails, `sub`); empty = any valid token |
| `Auth:Tokens:<name>` | — | sha256 (hex) of a machine token (`olve-webkvm_…`), which acts as `<name>` past the allow-list |
| `Auth:Disable` | `false` | Every endpoint anonymous (the chart's `auth.mode: none`) |
| `Auth:SigningKey` | — | Local HS256 key (bypasses OIDC, for dev and tests) |
| `Logging:Console:FormatterName` | `simple` | `json` for JSON lines (the chart sets it) |
| `PublicUrl` | — | The origin the install scripts download `wkvm` from (the chart sets it); unset = the request's own |
| `Cli:Directory` | `cli/` beside the app | Where the `wkvm` binaries for `/download` are; missing = every download 404 |
| `OpenTelemetry:Endpoint` | — | OTLP endpoint (traces, metrics and logs under `/v1/…`); unset or empty = no exporter |
| `OpenTelemetry:Protocol` | gRPC | `http` for OTLP over HTTP/protobuf |
| `OpenTelemetry:Headers` | — | OTLP headers, `k1=v1,k2=v2`, e.g. a backend's API key |
| `Storage:Mode` | `Ephemeral` | `Ephemeral` (in-memory) or `Persistent` (snapshot to disk) |
| `Storage:Directory` | `data` | Directory for `Persistent` snapshots |
| `Kvm:Driver` | `EspHome` | The driver of ESPHome switches: `EspHome` (the XIAOs' ESPHome web servers) or `InMemory` (no hardware: `appsettings.Development.json` and the tests). EspHome never falls back: without its credentials the service starts and its ESPHome switches stay unavailable (one of the two alone stops startup). Device switches always go through the device link |
| `Kvm:InMemory:Simulate` | `false` | With `Kvm:Driver=InMemory`: each switch acts like a KC-KVM842 (sources on inputs 1 to 3, none on 4, a monitor on the output, the controller's serial log, 1.2 s per press), for demos and UI review |
| `Kvm:EspHome:Username`, `Kvm:EspHome:Password` | — | The XIAOs' web server Basic auth, one pair for all and never in the API; user secrets locally, the chart's optional Secret deployed. Needed only for ESPHome switches |
| `Devices:LinkHost` | the request's host | The device link's host the Add device page shows (`linkHost`); unset, the host `POST /api/device-setups` came through. Not a secret |
| `Devices:SetupCodeLifetime` | `00:30:00` | How long a setup code lives |
| `Devices:FirmwareDirectory` | `firmware`, next to the app | The device firmware this service ships: `firmware.bin` and `firmware.json` (`{"version": …, "sha256": …}`). None there, none offered |

**Telemetry.** Deployed, the app writes JSON log lines to stdout and the homelab's node collector ships
them to OpenObserve; the app holds no telemetry credentials. OTLP export is off by default; the chart's
`telemetry` value turns it on (`exporter: otlp`, `endpoint`, `protocol`, and `headers` from a Secret).

**Persistence.** The switches are an in-memory `EntityStore` that only `SwitchCatalog` writes (the
switch API), so keys stay unique. `Storage:Mode=Persistent` loads it on startup and saves a debounced JSON
snapshot (`switches.json`) to `Storage:Directory` (`FileSnapshotStore`, wired in `Stores/StorageServices.cs`).
Everything sits behind the `ISnapshotStore` seam (`Stores/`), so moving to S3 or a database is a swap at
registration. With `Ephemeral`, the switches are gone after a restart. A switch's observed state, the switch
requests and the create retries (`Idempotency-Key`) are never persisted: after a restart a switch is
`unavailable` until its XIAO connects, and no press survives. A `switches.json` written before switches had a
`connection` reads each switch's `Address` as an ESPHome connection (`SwitchSnapshots`). The devices persist the
same way (`devices.json`: each device's switch, the SHA-256 of its credential, its last firmware, and `RevokedAt`
for a revoked one, kept as a tombstone); device setups are memory only, so a restart ends every open one.
Machines and presets persist the same way (`machines.json`, `presets.json`), written only by their
`TargetSetCatalog` so names stay unique whatever the case; `SwitchReferences` drops a removed switch from them,
and the inputs a switch no longer has, at startup too. A switch's log is memory only.

**Observed state and live events.** `SwitchMonitor` follows each switch's driver event stream (its current
state first, then each change) into an in-memory observation store: a switch is `unavailable` while the
service isn't connected to its XIAO, and `unknown` while connected without a state (always, for a switch with
`readsState: false`). It follows a switch added later, follows again when a switch's `connection` or `readsState`
changes (unavailable meanwhile), and stops when one is removed. It is the one place that reconnects: after
5 s, doubled for each further attempt that brings nothing, up to 30 s. `GET /api/switches` and the 503 check
read that store; nothing reads a XIAO on a request. Handlers never publish events: `ChangeEventRegistration`
maps the switch, observation and request stores' changes to `switch.state`, `switch.removed` and
`switch-request`, the machine and preset stores' to `machine.changed`/`machine.removed` and
`preset.changed`/`preset.removed`, and each new log line to `switch.log`, and `ChangeBroadcaster` fans them out to `GET /api/events` (ids `<epoch>-<seq>`, no replay,
`resync` for a `Last-Event-ID` it can't vouch for, a client 256 events behind disconnected). Removing a switch
fails its waiting and pressing requests (`switch-removed`) before its `switch.removed`. Startup order: the
registration, then the monitor, then `SwitchReferences`.

**The switch log and signals.** The monitor keeps each switch's log lines in `SwitchLogs` (the last 500 per
switch, this run only, ids `<epoch>-<seq>`): a numbered line a XIAO sends again (on every connect, or its replay
button) is no new line. Each new serial line that isn't a replay goes through `SignalParser`, which reads the
GSV6705's log: `PortN` is input 4 − N and `Port4` the output. An input is `none` after `PlugRxReset` or
`PortN Power Down`, `detected` after `PlugRxDetect`/`PlugRxPlugged` (or `RxFreerun` while receiving), and
`receiving` after `PlugRxInputLock`, `PlugRxStable` or `RxReceiving`. The output is `none` after `PlugTxReset`,
`connected` after `PlugTxVideoUnlocked` (or `PlugTxHpdAntiDither`, `PlugTxEnableTxCore`, `PlugTxEdid`,
`PlugTxEdidManage` from none), and `transmitting` after `PlugTxTransmitVideo` or `PlugTxStable`. Other lines
(`RxDetect`, which every port logs at boot, `Lock h1-1,v0-1`, `Routing Change Port0=>TxA`) change nothing. No
unplug event has been captured yet. The signals are unknown after a connect and while a switch is off or
starting; they are observed, never stored, and shown as `inputs[].source` and `output`.

**The ESPHome driver.** One `GET /events` per switch on its XIAO's web server at the switch's `address`
(`web_server` version 3, `System.Net.ServerSentEvents`), with Basic auth from `Kvm:EspHome`. The "Active
input" text sensor (`common/kvm-jp1-state.yaml`: `starting`, `off`, `1` to `4`) is the switch's state; a XIAO
without it (firmware that doesn't read JP1 yet, e.g. the switch package alone) reports none, so its switch
reads `unknown`. Give such a switch `readsState: false`: its requests are done once the XIAO took the press.
With `readsState: true` and no state yet, a request answers 503 `xiao-unreachable`. Log lines tagged `kvm` and
the "KVM log" serial chunks become `KvmLogLine`s, which the monitor keeps and reads (above). A press is
`POST /button/Input%20N/press`. A stream that sends nothing for 30 s (the XIAO pings every 10 s) ends, and the
switch reads `unavailable` until it reconnects.

**The device link.** A device switch (`connection.kind` `device`) has a XIAO running WebKVM's own firmware,
which dials the service: `/device/link`, a WebSocket mapped by hand (`Devices/DeviceLinkEndpoint.cs`; the
exception in `docs/STANDARDS.md`) carrying the device contract's messages (`src/spec/device/`, generated into
`Olve.WebKVM.DeviceLink`). `RoutingKvmDriver` sends each switch to its kind's driver: ESPHome switches to the one
`Kvm:Driver` names, device switches to `DeviceKvmDriver`, so presses, state, availability and log lines go
through the same request queue, monitor and event stream. `DeviceHub` keeps one socket per device (a newer one
closes the older with 4004), presses (`press`, answered by `pressed`), tells a revoked device to reset, and sends
firmware in 16 KiB windows. `DeviceSetups` runs setup (`/api/device-setups`): a one-time setup code, the
committed key exchange, the 6-digit code the device shows (3 attempts), then the credential, sealed to the
device, after which the switch is created or re-linked. Failed setup codes are limited service-wide to 10 a
minute (`SetupAttempts`). The device's log, serial and health lines go to the service's log, scoped by switch
key, device id and boot id.

## The contract

An API change is a `.tsp` change plus one `[OperationHandler]` class per operation, implementing the
generated `I<Group><Op>Handler` and returning a variant of its response union; a missing handler fails
the build. The server build compiles the contract when it changed (Olve.TypeSpec's `TypeSpecContract`
target, with bun); `-p:SkipSpecGen=true` compiles already-generated files (the Docker build). `AddApi`
and `MapApi` in `Configuration/ApiConfiguration.cs` wire the handlers, and `MapApi` opens the anonymous
routes. The published server serves the OpenAPI document at `/openapi/v1.json`.

The frontend calls the server only through the generated client (`@api/*`, in `artifacts/clients/ts`).
Nothing generated is committed. There is no C# client: the API tests talk raw HTTP.

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| GET | `/` | No | The SPA (`src/frontend/`), served from `wwwroot` |
| GET | `/health` | No | 200 when up |
| GET | `/api/auth-config` | No | Public OIDC settings for the SPA login |
| GET | `/api/switches` | Yes | Every switch with its observed state, by key |
| GET | `/api/switches/{id}` | Yes | One switch |
| POST | `/api/switches/{id}/requests` | Yes | Ask for an input (`{ "input": n }`): 202 with `Location`, or 400/404/503 |
| POST | `/api/switches/{id}/device/reset` | Yes | Reset a device switch's device to setup: 202, or 404/409 |
| POST | `/api/switches/{id}/device/update` | Yes | Offer it the shipped firmware, confirmed once back unless `?hold=true`: 202, or 404/409/503 |
| POST | `/api/switches/{id}/device/confirm` | Yes | Keep the image on trial: 202, or 404/409/503 |
| POST | `/api/switches/{id}/device/reject` | Yes | Drop the image on trial; the device restarts into its old one: 202, or 404/409/503 |
| GET | `/api/switches/{id}/device` | Yes | The device's latest boot (trial, hashes, heap) and latest update, from memory: 200, or 404/409 |
| POST | `/api/device-setups` | Yes | Start setting up a device: 201 with its setup code and link host, or 400/404/409 |
| GET | `/api/device-setups/{id}` | Yes | A setup, never its code |
| POST | `/api/device-setups/{id}/confirm` | Yes | The code the device shows (`{ "code": "123456" }`): 200 `ready`, or 400/404/409 |
| DELETE | `/api/device-setups/{id}` | Yes | Cancel an open setup: 204, or 404 |
| GET | `/api/switches/{id}/log` | Yes | The switch's last 500 log lines, or those `?after=` a line id; `complete: false` when some were missed |
| GET | `/api/switch-requests/{requestId}` | Yes | A request's status, for a few minutes after its last change |
| GET, POST | `/api/machines` | Yes | The machines by name; add one (`Idempotency-Key`): 201, or 400/404/409 |
| GET, PUT, DELETE | `/api/machines/{id}` | Yes | One machine; replace it (400/404/409); remove it (204, or 404) |
| POST | `/api/machines/{id}/requests` | Yes | "Switch all here": 202 with a request per switch, or 400/404/503 with none asked |
| GET, POST | `/api/presets` | Yes | The presets by name; add one (`Idempotency-Key`): 201, or 400/404/409 |
| GET, PUT, DELETE | `/api/presets/{id}` | Yes | One preset; replace it (400/404/409); remove it (204, or 404) |
| POST | `/api/presets/{id}/requests` | Yes | Apply it: 202 with a request per switch, or 400/404/503 with none asked |
| GET | `/api/events` | Yes | Server-sent events: `hello`, `switch.state`, `switch.removed`, `switch-request`, `switch.log`, `machine.changed`, `machine.removed`, `preset.changed`, `preset.removed`, `device-setup`, `resync`, `heartbeat` |
| GET | `/device/link` | Device or setup code | The device link's WebSocket (not a contract operation; `docs/STANDARDS.md`) |
| GET | `/download/{asset}` | No | The `wkvm` binary this server was built with (`wkvm-linux-x64`, `-linux-arm64`, `-darwin-arm64`, `-darwin-x64`, `wkvm-win-x64.exe`), or 404 |
| GET | `/install.sh`, `/install.ps1` | No | Install scripts for that `wkvm`, pointed at `PublicUrl` |
| GET | `/openapi/v1.json` | No | The OpenAPI document |

## The SPA's files

`StaticCaching` (`Configuration/StaticCaching.cs`) sets every SPA file's `Cache-Control`. The image's
files all carry a 1970 mtime, so without it a browser keeps a stale `index.html` for years, and an ETag
(mtime XOR length) can't tell two builds' pages apart: those files ignore the browser's validators and
always answer 200.

| Path | `Cache-Control` |
|------|-----------------|
| `/assets/*` (Vite's content-hashed bundle) | `public, max-age=31536000, immutable` |
| `/icons/*` | `public, max-age=86400` |
| `/sw.js`, `/manifest.webmanifest` | `no-store`: no cache on the way (browser, proxy, CDN) holds back an update |
| Everything else (`/`, `index.html`, client-side routes) | `no-cache` |

## The installable app (PWA)

The SPA is an installable web app: `src/frontend/public/manifest.webmanifest` (name, short name, theme
colours, `display: standalone`), the icons in `public/icons/` (`icon.svg`, 192 and 512 px PNGs, a
maskable 512, the 180 px `apple-touch-icon.png` for iOS; replace them with the service's own), and a
service worker at `/sw.js`.

- **The worker.** The build writes `dist/sw.js` (`vite-plugin-sw.ts`): every built file precached under
  a cache named for the build's version, a hash of the build. It answers the precached files from that
  cache and page loads from the network, with the cached `index.html` as the offline fallback. It never
  touches `/api`, `/dex`, `/callback`, `/health` or `/openapi`, and caches nothing at runtime. On
  activate it deletes older versions' caches. `bun run dev` has no worker.
- **Updates.** A deploy changes `sw.js`; the browser checks it on each load, when the page is shown
  again and hourly. The new worker installs beside the running one and waits; the page shows "A new
  version is available. Reload", and only Reload lets the new worker take over and reloads the page,
  once (`src/frontend/src/pwa/register.ts`).
- **A service's own handlers** (`push`, `notificationclick`, …) go in `src/frontend/src/sw/extensions.js`,
  which the build appends to the shell (`src/sw/shell.js`); leave the shell as it is.

`PwaTests` and `SpaCachingTests` check the served files and their headers against a target that serves
the SPA (`tools/api-image.sh`, beta); in-process they skip. The worker and the update flow have unit
tests in `src/frontend/src/pwa/`.

## Tests

Where each test runs in the pipeline (Deploy), and how long it took in `pl dev run --docker` with the images pulled:

| Stage | Step | What runs | Time | Needs |
|---|---|---|---|---|
| 2 | `test` | `tools/check.sh --full`: the contract, formatting, lint, the button listener's tests, the build, the unit tests, the API tests in process, the frontend's tests | 45 s | |
| 2 | `image-test` | `tools/api-image.sh --native`: the API tests against the AOT binary, on the InMemory driver (presses, fake devices) and the ESPHome driver (fake XIAOs), then the `wkvm` scenarios against the InMemory app | 1.5 min | |
| 2 | `firmware-build` | `tools/firmware-build.sh`: the firmware image and its `-next` twin, or both from the registry when their version was built before | 70 s warm on the build machine; cold in a pod, longer | |
| 2 | `firmware-test` | `tools/firmware-test.sh`: the firmware's host tests | 45 s | `firmware/` in the tree, else skipped |
| 4 | `beta-test` | The API tests against beta's in-cluster Service (fake devices, no presses), the `wkvm` scenarios with wkvm installed from beta (no presses), beta's Dex discovery, the SPA | 30 s | `PIPELINE_TOKEN_BETA` |
| 4 | `firmware-emu` | Beside `beta-test` (it needs the new beta, which offers the image). `tools/firmware-emu.py`: the release firmware on esp-emu against beta, updated from its `-next` twin, with resets mid-download, after the boot slot is set, during the trial and after the confirm, otadata read back after each; 25 transfers in a row, each timed; any panic on the console fails it. Skipped when it passed before on the same release and `-next` images, esp-emu and harness (a marker `emu-passed-<key>` in the firmware registry), as on a server-only push | 12 min; seconds when skipped | `PIPELINE_TOKEN_BETA`; the emulated device dials the link host beta answers its setup with (beta's `Devices:LinkHost`): empty or the in-cluster host it called, the step fails, and with it the run |
| 5 | `beta-device` | Beta's device switches (`devices.beta.units`) in order: the virtual XIAO (`virtual-xiao`, the release firmware on esp-emu in `apps-beta` for good, its flash on a volume, a KVM twin on its pins; Firmware above), then the real test XIAO over Wi-Fi. Each is updated to the shipped firmware with `hold`, then its version, app and bootloader SHA-256, lowest free heap and reset reason are checked, and the image is confirmed, or rejected (back on the old image) and the step fails, leaving the rest. Before the update, a unit's `transfers` held updates (25 on the virtual XIAO), each timed and rejected back, with no crash allowed; on a unit with `kvm` (the virtual XIAO), the input across the restart, JP1 against the serial log, and every input pressed and read back on every run | 1–2 min a unit; 25 transfers about 10 min | `PIPELINE_TOKEN_BETA`; skipped while `devices.beta` is unset |
| 6 | `prod-test` | Read-only smoke test of prod, including the `wkvm` download and install scripts | 2 s | |
| 7 | `prod-devices` | Prod's device switches (`devices.prod.units`) in order, the first the canary and never the USB switch: each updated with `hold`, checked as in `beta-device` plus the input across the restart and `JP1` against the serial log's last `Routing Change` (no presses), then confirmed; the first failure is rejected and stops the rest | 1–2 min a unit | `PIPELINE_TOKEN_PROD` (deploy-prod hashes `pipelineToken.prod` into prod as the `pipeline` machine token, also while `devices.prod` is unset); skipped while `devices.prod` is unset |

A pull request's `ci` runs stage 2 without `build`. Where a new test goes:

- **An endpoint:** an API test (`Olve.WebKVM.ApiTests`). It runs in `test`, `image-test` and `beta-test`, so it uses
  only what it creates and presses only behind `MayPress` (below).
- **A device message:** `FakeDevice` sends it, a `DeviceLinkTests` test checks what the API makes of it.
- **A page or state of the SPA:** the frontend's tests (`src/frontend`), and a view in `tools/screenshots/views.ts`
  with the answers it needs, to look at it (Screenshots; not run by the pipeline).
- **Firmware logic:** a test in `firmware/protocol` (Firmware).
- **A `wkvm` command:** a unit test in `src/cli/tests`, and a scenario in `src/cli/scenarios/features` for what a
  user sees (CLI).
- **The button listener:** a test in `src/deploy/helm/files/button-listener/test_listener.py` (Python's unittest,
  no packages; the chart leaves it out): packets in, log lines and the state file out.

`dotnet test` runs the unit tests and the API tests in-process (`dotnet test -p:RunApiTests=false` for
unit tests only). The API tests (`ApiTarget`) run against any server when `API_BASE_URL` is set:
authenticated tests send `API_TOKEN`, or mint one from `API_SIGNING_KEY`, `API_ISSUER` and
`API_AUDIENCE`; with neither, they skip.

**A test uses only switches it creates.** `TestSwitch` adds one through the API with an `apitest-` key and
an `.invalid` address (a host that never resolves, so on a target that drives XIAOs it stays unavailable)
and deletes it again. A test presses only its own switch, and only where the target drives no hardware: in
process (`ApiFactory` runs the InMemory driver), or when `API_MAY_PRESS=1` (which `tools/api-image.sh` sets
for its InMemory container); against any other target the press tests skip. Never set `API_MAY_PRESS`
against a deployment. Every other API test must stay press-free.

**Device tests use fake devices.** `FakeDevice` connects to `/device/link` and answers as a device would, with
its own hand-written JSON and its own half of the key exchange. `DeviceLinkTests` set devices up and remove
their switches again; they run in process, or when `API_FAKE_DEVICES=1`, which `tools/api-image.sh` sets, and
`beta-test`: it reaches beta's in-cluster Service, which serves `/device/link` without the LAN route, and a fake
device's switch presses only the fake. Each run leaves its removed devices on beta as revoked tombstones: in
memory until the next deploy, or in `devices.json` with `Storage:Mode` `Persistent`.
The firmware transfer runs in process only, where `ApiFactory` ships a test image; against beta, which ships
`firmware-build`'s image, `beta-test` passes its version in `API_SHIPPED_FIRMWARE`, the update the tests expect a
device to be offered. A fake device also sends `log`,
`serial` and `health` lines; nothing reads them through the API yet, so the test checks that the link carries on
after them (in the AOT binary, a message type without its serializer would end it). The unit tests read the
device contract's golden examples (`src/spec/device/examples/`) against its JSON Schema and its C# records,
and check the setup key exchange against `setup-vector.json`.

**The ESPHome driver against a fake XIAO.** `FakeXiao` is a XIAO's ESPHome web server on a real socket (127.0.0.1,
a free port): Basic auth with test credentials, `GET /events` in the firmware's framing, and the input buttons.
`EspHomeTests` add a switch at its address and follow it through the API: its state over the event stream, a press,
and refused credentials. They need the service on the ESPHome driver with the fake's credentials
(`EspHomeTarget`): in process (`ApiFactory(espHome: true)`), or the server `API_ESPHOME_BASE_URL` names, which must
reach the test's 127.0.0.1 (`tools/api-image.sh` starts one); without either they skip. Never point it at a
deployment: its driver would send the real XIAOs' credentials to the fake.

```bash
API_BASE_URL=https://… dotnet test --project src/backend/Olve.WebKVM.ApiTests
tools/api-image.sh           # against the real Docker image (needs Docker)
tools/api-image.sh --native  # against the AOT binary, published here (needs clang and zlib1g-dev; the pipeline's image-test)
```

In-process tests run JIT, so they can't catch what only breaks in the AOT binary (a missing
`[JsonSerializable]`, reflection); run `tools/api-image.sh` when you touch serialization. To add a
dependency (e.g. PostgreSQL), give the in-process host its connection string in
`ApiFactory.ConfigureWebHost` and pass the same setting as an env var in `tools/api-image.sh`. The script starts the app
twice, on the InMemory driver and on the ESPHome driver (for `EspHomeTests`), each on 127.0.0.1 at a free port.

### CLI

`wkvm` (`src/cli/`, [docs/design/cli.md](docs/design/cli.md)) is a bun + TypeScript client on the contract's
generated client, compiled per platform by the Dockerfile's `cli` stage into the image's `cli/`, so each server
serves the `wkvm` that matches its API. The same stage builds `olve`, the shared sign-in for instances on the
central Dex, from the `@olivervea/olve-session` package `src/cli/package.json` pins (published from
Olve.Utilities; a fix there reaches wkvm and olve when that pin is bumped), and the install scripts install both:

```bash
irm https://kvm-private.ovea.pro/install.ps1 | iex            # Windows: %LOCALAPPDATA%\Programs\wkvm, on the user PATH
curl -fsSL https://kvm-private.ovea.pro/install.sh | sh       # Linux/macOS: ~/.local/bin/wkvm
cd src/cli && bun run src/main.ts <command>                   # From source (after cd src/spec && bun run build)
cd src/cli && bun test                                        # Unit tests; the scenarios skip without a server
WKVM_TOKEN=olve-webkvm_… tools/cli-scenarios.sh <url>         # The scenarios, with wkvm installed from <url>
```

The scenarios (`scenarios/features/*.feature`, sentences in `scenarios/steps.ts`) follow the API tests' rules:
each adds its own `apitest-` switch with an `.invalid` address and removes it. `@presses` scenarios run only with
`WKVM_SCENARIO_MAY_PRESS=1`, which only `tools/api-image.sh` sets, against the InMemory app; `@unreachable` ones run
only without it. A new feature is approved by the owner, as a spec change is.

### Screenshots

`tools/screenshots.sh` builds the SPA and shoots each view of `tools/screenshots/views.ts` on a desktop
(1280×800) and a phone (390×844), light and dark, as `<view>.<viewport>.<theme>.png` (by default into
`artifacts/screenshots/`). The SPA is served from its build with its API and sign-in faked (`api.ts`, answering
from `fixtures.ts` or the view's own `api`), at a fixed time, with no service worker and no animation, so a commit
gives the same pixels every time. An API call nothing answers fails the run and is named. A view is an entry in
`views.ts`: its path, whether it is signed in, the answers it needs beyond the fixtures, and what to wait for
before the shot.

```bash
tools/screenshots.sh --docker   # in the Playwright image, independent of this machine's fonts (needs Docker)
tools/screenshots.sh            # here (needs Playwright 1.65.1's Chromium: bunx playwright@1.65.1 install chromium)
```

Look at them before pushing a UI change. The pipeline doesn't shoot them, since nothing would compare them with earlier ones.

### Firmware

`tools/firmware-test.sh` runs the firmware's host tests: it compiles the device contract's JSON Schema, then runs
`cargo fmt --check` and `cargo test --locked` in `firmware/protocol` (the contract's Rust types against its golden
examples, and the logic that doesn't need the chip) on the nightly that `firmware/rust-toolchain.toml` pins, which
rustup installs on first use. It needs bun and rustup. A tree without `firmware/` has nothing to test, and the
pipeline's `firmware-test` is then skipped.

**The deployed image ships the firmware.** `firmware-build` runs `tools/firmware-build.sh` on Espressif's ESP-IDF
v5.5.6 image (pinned by digest in `.pipelines/lib/toolchain.ts`) and puts the image and its `-next` twin into
`firmware/dist/` of the tree; the Dockerfile copies that folder to `Devices:FirmwareDirectory`. Beta and prod run
the same app image, so they offer the same bytes.

- **The firmware's version** is `tools/firmware-version.sh`: the xiao crate's version plus a hash of the firmware's
  inputs and the builder image (`0.1.0+3f9c2a71b0de`). A WebKVM-only change keeps the version, so no device is
  offered an update; any change to the firmware or the device contract gives a new one. The device refuses only
  the version it runs, so an older image (a pinned last-good one) can still be installed.
- **Built once per version:** `firmware-build` keeps each version in the registry next to the app image
  (`<image.repository>-firmware:<version>`, an OCI artifact) and takes it from there when a later run has the same
  inputs.
- **The `-next` twin** is the same build with the version `<version>-next`: a second, different image to install on
  top of the first, for the beta device's second update.

## Deploy

`.pipelines/pipeline.ts` on Olve.Pipelines v2 (pipeline "Olve.WebKVM"); pushing to `main` deploys.
Load the `ovea-olve-pipelines` skill before changing `.pipelines/` or running `pl`, and check a change
with `pl dev describe`.

1. `source` (the pushed commit), then `firmware-build` (the firmware image, Firmware above) ∥ `test`
   (`tools/check.sh --full`) ∥ `image-test` (`tools/api-image.sh --native`: the API suite against the AOT binary,
   with presses, fake devices and the ESPHome driver against fake XIAOs; the chiseled image itself first runs on
   beta; then the `wkvm` scenarios against the InMemory app) ∥ `firmware-test` (`tools/firmware-test.sh`); then
   `build` (kaniko, base images through the homelab pull-through caches) from `firmware-build`'s tree, so the
   image ships the firmware.
2. `deploy-beta` (Helm, `apps-beta`) → `beta-test`: the whole API test suite
   against beta's in-cluster Service with the pipeline's machine token on beta (`PIPELINE_TOKEN_BETA`) and fake devices on its device
   link (`API_FAKE_DEVICES=1`, never `API_MAY_PRESS`), that beta's Dex answers discovery with the issuer the SPA
   is given, and the SPA; then `tools/cli-scenarios.sh` installs `wkvm` from beta and runs its scenarios with
   `PIPELINE_TOKEN_BETA` (never `WKVM_SCENARIO_MAY_PRESS`). Beside it, `firmware-emu` (`tools/firmware-emu.py`, Firmware
   above; skipped when it passed before on the same images, emulator and harness; it fails while beta answers its
   setup with no usable link host, that is while beta's `Devices:LinkHost` is unset), and only once both passed, `beta-device`
   (`.pipelines/devices.ts`: beta's devices, the virtual XIAO first, updated, held, checked, then confirmed or
   rejected; the virtual XIAO's transfers and presses; skipped while `devices.beta` is unset).
3. `deploy-prod` (`apps`) → `prod-test`: read-only smoke test (`/health`, `/api/auth-config`,
   the SPA, the `wkvm` install scripts and download, and an anonymous read and write of the switch API and an
   anonymous `/device/link` answering 401). Then `prod-devices` (`.pipelines/devices.ts`; skipped while
   `devices.prod` is unset): every update there restarts a switch's XIAO. With the config's `buttonListener` set,
   `deploy-prod` also deploys the button listener (`templates/button-listener.yaml`, `files/button-listener/`):
   on the host network of `buttonListener.node`, whose Bluetooth hears the button box, with NET_RAW and NET_ADMIN
   only, its last counter on its own volume (`minCounter` puts a floor under it when the listener moves), switching
   through the release's Service with the `button-listener` machine token. Beta gets none: one adapter, one listener.
   The counter is kept with the ID of the key it was run under (the first 4 bytes of AES-128 of 16 zero bytes under
   the key, logged at start), so a new `BUTTON_BOX_KEY` starts again from `minCounter`. A malformed advert is
   skipped with a `bad advert` line, at most one a minute with a count.

A pull request gets `ci` (`.pipelines/ci.ts`): `source`, then `firmware-build` ∥ `test` ∥ `image-test` ∥
`firmware-test`, deploying nothing; its result is the pull request's `olve/ci` status.

Any failure stops the run before prod; `deployTo=beta` stops after beta. Secrets are by name only
(`GITHUB_TOKEN`, `SSH_PRIVATE_KEY`, `PIPELINE_TOKEN_BETA`, `PIPELINE_TOKEN_PROD`,
`DEX_GITHUB_OAUTH_CLIENT_SECRET_BETA`, `DEX_GITHUB_OAUTH_CLIENT_SECRET_PROD`, `BUTTON_BOX_KEY`, `BUTTON_LISTENER_TOKEN`,
set with `pl secret set`). The pipeline
pins the SDK to an exact version, with no lockfile; Renovate moves the pin.

### Pull requests and Renovate

- **CI** (`ci`, above) runs only for authors in Olve.Pipelines' `ci.authors` config (the owner and
  `olve-renovate[bot]`).
- **Renovate** (self-hosted, an hourly run as the GitHub App `olve-renovate`) works on repos with a
  `renovate.json`. It proposes every update after a 3-day minimum release age, opening pull requests
  only on Mondays and Thursdays, 00:00-03:59 UTC (security updates at any time): one pull request for
  all minor and patch bumps, one per major, and groups that move together (the bun image, the bun
  the pipeline installs and `@types/bun`; the .NET images and `global.json`; `@typespec/*`; the C#
  TypeSpec emitter and `Olve.TypeSpec`). It also reads image strings in `.pipelines/**/*.ts` and
  `values-*.yaml`. The firmware's ESP-IDF (the builder image and the esp-idf crates) moves as one group.
  Only what it can't look up is left out: images by `latest`, by no tag or by a hash, and the Rust
  nightly in `firmware/rust-toolchain.toml` (no datasource), which moves by hand.
- **Auto-merge.** Once every check is green, majors included, Renovate labels its pull request
  `olve-queue` on any later run, whatever the day, and Olve.Pipelines' merge queue tests it on the latest `main` and merges
  it (rebase), so a night's updates can't break `main` together. Dex too, in its own pull request: the chart's bundled Dex isn't deployed here
  (sign-in goes through the central Dex). The label, not GitHub auto-merge, asks for the queue, because private repos
  on the current plan can't use auto-merge. A pull request with a red check stays open: that is a blocker to fix,
  never a reason to hold the update in `renovate.json`.

A fresh deploy needs, per namespace:

- **A route.** The chart has no Ingress: add the app to `Olve.Homelab`'s `values-{beta,prod}.yaml`
  `apps:` list (host `kvm-private.ovea.pro` in prod, `kvm-beta.ovea.pro` in beta; external-dns target `100.100.117.17`). The pipeline's
  checks use the in-cluster Service, so they don't need it.
- **Sign-in.** Each target's `auth` config (`target.<stage>.auth`, complete per stage), the same shape as
  Olve.Pipelines': `mode: dex`, `issuer: https://<host>/dex`, and `allow` (the chart refuses dex without
  one, since GitHub lets anyone sign in). The chart then runs Dex beside the app, which needs:
  - a GitHub OAuth app per stage with callback URL `https://<host>/dex/callback`: its Client ID in the
    `dex.<stage>.githubOAuthApp` config (`clientId`, and
    `clientSecret: { secret: DEX_GITHUB_OAUTH_CLIENT_SECRET_BETA }` / `_PROD`), its client secret as that pipeline secret. The chart renders the Secret Dex reads; each
    deploy reads only its own stage's;
  - a `/dex` route on the app's host in `Olve.Homelab`, to the `olve-webkvm-dex` Service, port 5556.
  `bundled: false` uses an existing Dex at `issuer` instead, and needs neither (leave `dex` and the two
  `DEX_GITHUB_OAUTH_CLIENT_SECRET_*` secrets unset): that Dex must list
  `clientId` (default `olve-webkvm`) as a public static client with `https://<host>/callback` as a
  redirect URI, and load GitHub groups if `allow.orgs` is set. beta-test then checks discovery at `issuer`.
- **The device link's LAN host.** Devices reach the service on the LAN, not over Tailscale: an Olve.Homelab `apps`
  entry per stage whose host resolves to the node's LAN address, with a Let's Encrypt certificate and only
  `/device/link` routed (docs/design/device-link.md, "Reaching WebKVM on the LAN"). The chart sets
  `Devices__LinkHost` to it: `kvm-link.ovea.pro` in `values.yaml`, `kvm-link-beta.ovea.pro` in `values-beta.yaml`
  (the beta target's `values` in the pipeline config).
- **The data volume.** `persistence` (on by default) claims a 1 GiB ReadWriteOnce PVC `olve-webkvm-data` on the
  default storage class, kept on `helm uninstall`, and runs the app with `Storage:Mode` `Persistent` in it: the
  switches, devices and their credentials survive a restart. The deployment then rolls out with `Recreate`.
- **The XIAOs' credentials, only with ESPHome switches.** A Secret `olve-webkvm-esphome` with keys `username` and
  `password` (the ESPHome `web_server` `auth`), which `values.yaml`'s `secrets` maps to `Kvm__EspHome__*`. It is
  optional: without it the pod starts and ESPHome switches stay unavailable; device switches don't need it. The switches themselves are added through the API on each instance; the cluster resolves
  no mDNS, so give each an `address` the pod can reach. Beta and prod reach the same XIAOs; neither ever
  presses one by itself, and the API tests press only switches they created, never on a deployment.
- **The pipeline's machine token.** A random `olve-webkvm_<hex>` per stage as the `PIPELINE_TOKEN_BETA` and
  `PIPELINE_TOKEN_PROD` secrets, and `pipelineToken: { beta: { secret: PIPELINE_TOKEN_BETA }, prod: { secret:
  PIPELINE_TOKEN_PROD } }` in the config: each deploy sets its stage's `Auth:Tokens:pipeline` to its sha256, so the
  token lives only in the secret. beta-test, firmware-emu, beta-device and the virtual XIAO use beta's; prod-devices
  uses prod's. Per instance, never
  in the repo: a generated service would otherwise accept the template's token.

## Versioning

```bash
dotnet run tools/version.cs                                    # 0.0.0-dev+cb9a99b
dotnet run tools/version.cs -- --ci --run-number 42            # 2026.3.28.42+cb9a99b
dotnet run tools/version.cs -- --ci --run-number 42 --rid linux-x64
```

## Template parity

This repo comes from the `olve-api` template. `.template.json` records the template version it last
synced with and the template features it opts out of. `tools/template-parity.ts` compares the repo with
the template's feature manifest (`template-features.json` on the template's `main`) and lists what is
missing, adopted and opted out. It is a report: `tools/check.sh --full` runs it and never fails on it.

```bash
bun tools/template-parity.ts                    # against the template's main
bun tools/template-parity.ts --manifest <path>  # against a template checkout's template-features.json
bun tools/template-parity.ts --strict           # exit 1 when a feature is missing
```

A feature counts as adopted when its check passes. Opting out is the owner's decision, recorded with
its reason:

```json
{
  "template": "olve-api",
  "version": "2026.11.14.23",
  "features": {
    "pwa": "declined: no browser UI yet",
    "frontend-stack": "n/a: Lit by design"
  }
}
```

`declined` is a choice that may change; `n/a` means the feature doesn't fit this service. `adopted` marks
a `manual` feature, one no file check can see. Features the template introduced after `version` are
tagged "new since"; after taking them over (by hand, from the template's diff), raise `version` to the
template version compared against.
