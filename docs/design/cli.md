# Olve.WebKVM — the `wkvm` CLI

> Agreed by the owner on 2026-12-09. WebKVM's Profile object is renamed **Preset**.

A command-line client for WebKVM, built the way Olve.Pipelines' `pl` and Olve.Regression's `vr` are built. It is
an optional tool for the owner's own machines and for agents. Nothing depends on it: a switched machine (the
work laptop) still needs nothing installed.

## Decisions

| Area | Decision |
| --- | --- |
| Name | `wkvm`. The config file is `~/.wkvm`, and the variables are `WKVM_CONFIG`, `WKVM_PROFILE`, `WKVM_API_URL` and `WKVM_TOKEN`. (`kvm` clashes with qemu's `/usr/bin/kvm`, just as `reg` avoided `rg`.) |
| "Profile" | Profile means the CLI's instance profile, as in `pl` and `vr`: `--profile`, `WKVM_PROFILE` and `wkvm profile list`. WebKVM's own Profile object is renamed **Preset** across the contract, backend, UI, docs and tests (see [The rename](#the-rename)). |
| Waiting | Commands that switch don't wait by default; `--wait` opts in. This matches `pl trigger` and `vr submit`. |
| Scenarios | Gherkin scenarios, as in `vr`. The features (`src/cli/scenarios/features/*.feature`) need the owner's approval, like a spec. |

## Shape

| Area | Plan |
| --- | --- |
| Stack | Bun + TypeScript on the contract's generated Hey API client (the one the SPA uses), compiled with `bun build --compile` into one binary per platform. The same stack as `pl` and `vr`. |
| Ported from | `vr`'s `src/cli`, itself ported from `pl`: `args`, `help`, `output`, `errors`, `api` (`call()`), `profiles` (lock file, token refresh), `auth/` (OIDC browser and device flow, terminal QR code), `registry`, and `update`. The behaviour stays the same, so `pl --help`, `vr --help` and `wkvm --help` read alike. |
| Grammar | `wkvm <noun> <verb> [operands] [--options]`, as in `pl` and `vr`, plus a few top-level shortcuts for daily use, as `pl trigger` and `vr submit` are. Global options can come before or after the command: `--profile`, `--api-url`, `--token`, `--json`, `--verbose`/`-v` and `--help`/`-h`. `wkvm --version` prints the version, and `wkvm help [noun]` prints help. |
| Coverage | Every API operation has a command, as `vr`'s "CLI first" rule requires. |
| Names, not ids | A `<switch>` is its `key`. A `<machine>` or `<preset>` is its name, matched without regard to case. An `<input>` is its number or its label on that switch. The CLI resolves each through the list call. A UUID is accepted wherever a name is. |

## Commands

```bash
# sign-in and instances (as pl and reg)
wkvm login [--device | --browser] [--api-url <url>] [--profile <name>]   # OIDC against the instance's Dex (GitHub)
wkvm login --check [--profile <name>]       # is the login good? asks the server: the user and instance (0), or run wkvm login (1)
wkvm logout
wkvm profile list                           # the profiles in ~/.wkvm: instance, logged in, selected
wkvm update [--olve-only]                   # replace this wkvm, then the olve beside it, with the profile's server build

# daily use (shortcuts)
wkvm switches                               # = wkvm switch list
wkvm switch <switch> <input> [--wait [--timeout 30s]]   # = wkvm switch to …; e.g. wkvm switch desk-kvm 2, wkvm switch desk-kvm work-pc
wkvm all <machine> [--wait]                 # = wkvm machine switch …: "Switch all here"
wkvm apply <preset> [--wait]               # = wkvm preset apply …
wkvm machines | wkvm presets | wkvm devices  # = <noun> list
wkvm log <switch> [-f] [--source serial|xiao] [--after <line>]   # the switch's log; -f follows switch.log events
wkvm watch [--json]                         # live events (GET /api/events) until Ctrl+C, like pl watch

# switches (ESPHome switches; a device switch comes from wkvm device add)
wkvm switch list                            # key, name, state, active input, each input's label and source, output
wkvm switch get <switch>
wkvm switch to <switch> <input> [--wait]    # POST /api/switches/{id}/requests; prints the request id
wkvm switch add <key> --name <n> --inputs <1-4> --address <http://…> [--reads-state] [--label <input>=<text> …]
wkvm switch set <switch> [--key …] [--name …] [--inputs …] [--address …] [--reads-state true|false] [--label …] [--clear-labels]
wkvm switch remove <switch>

# requests
wkvm request get <request>                  # GET /api/switch-requests/{id}; kept a few minutes
wkvm wait <request>… [--timeout 30s]        # until each is done, failed or superseded

# machines and presets (named sets of inputs)
wkvm machine list | get <machine> | remove <machine>
wkvm machine add <name> --input <switch>=<input> …          # e.g. --input desk-kvm=2 --input desk-switch=2
wkvm machine set <machine> [--name …] [--input <switch>=<input> …]
wkvm machine switch <machine> [--wait]
wkvm preset list | get <preset> | remove <preset>
wkvm preset add <name> (--input <switch>=<input> … | --current)   # --current: the switches' active inputs, like the UI's "from current inputs"
wkvm preset set <preset> [--name …] [--input …]
wkvm preset apply <preset> [--wait]

# devices (XIAOs on WebKVM's own firmware)
wkvm device list                            # device switches: key, firmware, update available, needs setup
wkvm device add <key> --name <n> --inputs <1-4> [--reads-state] [--switch <switch>] [--wait]
wkvm device setup <setup>                   # GET /api/device-setups/{id}
wkvm device confirm <setup> <code>
wkvm device cancel <setup>
wkvm device reset <switch>                  # back to setup Wi-Fi; its credential is revoked at once
wkvm device update <switch> [--hold]        # offer the firmware this service ships; --hold leaves it on trial
wkvm device status <switch>                 # GET /api/switches/{id}/device: boot, trial, hashes, heap, latest update
wkvm device confirm-update <switch>         # keep the image on trial
wkvm device reject-update <switch>          # drop it: the device restarts into its old image
```

- **Default verb.** `switch` is a noun with verbs, but `wkvm switch desk-kvm 2` also works: when the word after it
  is not one of its verbs, the command is `switch to`. A switch keyed like a verb (`list`) is reached with
  `wkvm switch to list 2`.
- **Without `--wait`**, a command that switches prints the request id, or one line per switch with its request
  id for a machine or a preset, and exits 0 once the API accepted it (202). `wkvm wait <request>…` and
  `wkvm request get` follow up.
- **`--wait`** (and `wkvm wait`) follows `GET /api/events` (`switch-request`) and re-checks with
  `GET /api/switch-requests/{id}`, as `pl wait` does: the events nudge, and the API decides. One switch exits 0
  when `done`, and 1 when `failed` (printing the problem) or `superseded` (a newer request replaced it). For a
  machine or a preset, a `superseded` switch doesn't fail the batch (the contract), and any `failed` one does.
  `--timeout` (default 30 s) exits 124.
- **503.** The command fails with exit 1, naming the tag (`kvm-off`, `kvm-starting`, `xiao-unreachable`) and any
  `Retry-After`. A machine or preset prints one line per switch that can't take requests. With `--wait`,
  `kvm-starting` (about 3 s) is retried within `--timeout`.
- **`device add`** creates the setup and prints the setup id, the setup code (`XXXX-XXXX`) and the link host to
  type into the device's setup page. `wkvm device confirm <setup> <code>` finishes it. With `--wait`, it instead
  waits for `confirming` (`device-setup` events), prompts for the 6-digit code the device shows, confirms it (a
  wrong code prompts again while attempts are left) and waits for `ready`.
- **`log -f`** prints the log, then each `switch.log` event's lines. On `resync`, or after a reconnect, it reads
  `GET …/log?after=<last line>` again. When `complete` is false it prints a "lines missing" marker.

## Auth

- **People:** `wkvm login` reads `GET /api/auth-config` (anonymous) for the Dex issuer, client id and scopes, then
  signs in to WebKVM's bundled Dex, which sends the user on to GitHub. The browser flow (auth code + PKCE) uses a
  loopback redirect on ports **48670–48674**, next to `pl`'s 48650–4 and `vr`'s 48660–4. `--device` uses the
  device flow (RFC 8628) with a URL and QR code to approve, and it is chosen by itself over SSH or on a headless
  machine. `offline_access` gives a refresh token, so tokens renew themselves. `Auth:Allow` still decides who gets
  in: a 403 prints "this account isn't on the server's allow list".
- **The central Dex:** an instance whose authority is the central Dex (`https://auth.ovea.pro/dex`, beta
  `https://auth-beta.ovea.pro/dex`) has no `wkvm` login of its own. `wkvm login` records it in the profile
  (`shared`) and in the shared Olve session (`~/.olve`, owned by the `olve` command, the `@olivervea/olve-session` package), and says to run
  `olve login` until that session covers it. Commands then take a token from the session, minted for WebKVM's
  audience alone. `wkvm logout` on such a profile points at `olve logout`.
- **Checking a login:** `wkvm login --check` refreshes an expiring token, then asks the server with one cheap
  authenticated GET (the switch list). Signed in, it prints the user from the token's claims (`preferred_username`,
  else `name`, `email`, `sub`; a machine token is named by where it came from) and the instance, and exits 0.
  Otherwise (no token, 401, 403) it says to run `wkvm login` and exits 1. `--json` prints `{ ok, user, instance }`.
- **Chart change needed:** the Dex static client lists only `<origin>/callback` today. It gains
  `/device/callback` and the five loopback `http://127.0.0.1:<port>/callback` URIs, as `vr`'s chart has them.
  This is a feature for the template too: offer it upstream (template parity).
- **Machines (agents, scripts, the pipeline):** `WKVM_TOKEN` or `--token` takes a machine token `olve-webkvm_…`.
  Its sha256 sits in `Auth:Tokens:<name>` per instance, as it does for `vr` (`pl` has no machine tokens). The owner
  makes and sets each token, and its value never enters the repo or a transcript. The pipeline already has one
  per stage (`PIPELINE_TOKEN_BETA`, `PIPELINE_TOKEN_PROD`).
- A profile's token is sent only to the server it logged in to (as in `pl`). An `--api-url` for another server
  needs `--token`.

## Profiles and config

`~/.wkvm` (or `$WKVM_CONFIG`) has the same shape and locking as `~/.pl` and `~/.reg`: one profile per instance,
each with its URL, tokens and last login flow. The profile is `--profile <name>`, else `$WKVM_PROFILE`, else
`default`.

| Profile | Instance |
| --- | --- |
| `default` | `https://kvm-private.ovea.pro` (used when the profile has no URL, as `vr` defaults to its prod) |
| `beta` (convention) | `https://kvm-beta.ovea.pro`: `wkvm login --profile beta --api-url https://kvm-beta.ovea.pro` once |

## Output and exit codes

- Results go to stdout and progress goes to stderr. Errors print as `error: <problem>`, one line per `Problem` in
  the API's answer.
- `--json` prints the API payload as is: `KvmSwitch[]`, the request receipt, or the final `SwitchRequest`(s) after
  a wait. Without it, the output is the human view: tables with left-aligned columns two spaces apart
  (`output.ts`).
- Exit codes are the same as `pl`'s and `vr`'s: `0` ok; `1` the operation failed (refused, 503, network, or with a
  wait a failed or superseded request); `2` usage; `124` `--timeout`; `130` Ctrl+C.

## Code

```
src/cli/
├── package.json, tsconfig.json   # paths: @api/* → ../../artifacts/clients/ts (the contract's client)
├── src/
│   ├── main.ts, cli.ts, registry.ts, args.ts, help.ts, output.ts, errors.ts, api.ts, profiles.ts, auth/   # from reg
│   ├── resolve.ts                # key / name / label → id, through the list calls
│   ├── events.ts                 # /api/events with Last-Event-ID, resync; shared with the SPA's kvm/live-events.ts where it fits
│   ├── wait.ts                   # requests and device setups: events nudge, GET decides
│   └── commands/                 # one file per noun: login, profile, switch, request, machine, preset, device, log, watch, update; index.ts = help order
├── test/                         # bun test, fakeFetch (as reg)
└── scenarios/                    # Gherkin features + steps.ts + world.ts (as reg)
```

- **Generated, not hand-written:** `cd src/spec && bun run build` writes the Hey API client to
  `artifacts/clients/ts`, and the build already makes it for the SPA. Every server call is a generated operation
  through `call()`, with no hand-built `/api/` URLs (`tools/check.sh` rejects them, as `pl`'s does). A contract
  change reaches the CLI in the same change as its handler, before the UI (`vr`'s order: spec → backend → CLI → UI).
- **Downloads are a contract change:** `src/spec/distribution.tsp` gains `GET /download/{asset}`, `/install.sh` and
  `/install.ps1`, anonymous, as `vr`'s are. The backend gains `Distribution/` (handlers, install scripts).

## Release and install

As `vr` does it (not `pl`'s GitHub releases):

- The Dockerfile gains a `cli` stage that compiles `wkvm-linux-x64`, `wkvm-linux-arm64`, `wkvm-darwin-arm64`,
  `wkvm-darwin-x64` and `wkvm-win-x64.exe` into the image's `cli/`. Every deploy therefore serves the `wkvm` that
  matches its API. The version stamp is `WKVM_VERSION`: the pipeline run's version, which the build step passes
  as the image's `VERSION` arg (`versionArg`). The server is published with the same `-p:Version`, so
  `wkvm --version` and the server (its startup log and telemetry) name the same run. A local image build reads
  `image`.
- Install from the instance:
  - Windows: `irm https://kvm-private.ovea.pro/install.ps1 | iex` installs to
    `%LOCALAPPDATA%\Programs\wkvm\wkvm.exe` (`WKVM_INSTALL_DIR` overrides) and adds it to the user PATH.
  - Linux/macOS: `curl -fsSL https://kvm-private.ovea.pro/install.sh | sh` installs to `~/.local/bin/wkvm`.
  - `wkvm update` replaces the binary with the profile's server build, then the `olve` beside it (so olve never
    lags); `--olve-only` replaces olve alone, which is how `olve update` updates through wkvm. `olve update --all`
    runs `wkvm update` with every other Olve CLI's (the `@olivervea/olve-session` README, "Updating").
- The pipeline needs no new step. `test` (`tools/check.sh --full`) gains the CLI's `format:check`, `typecheck` and
  `bun test`, and the image build compiles the binaries.

## Tests

- **Unit:** `bun test` in `src/cli` with `fakeFetch`. It covers:
  - parsing and help;
  - name, label and default-verb resolution;
  - the receipt without `--wait`;
  - each wait's exit codes: done, failed, superseded, a batch with one superseded, a 503 per tag, `kvm-starting`
    retried, and timeout;
  - event resync;
  - `device add --wait`'s prompt loop;
  - profiles, login and refresh, as in `vr`'s tests.
- **Scenarios:** Gherkin features describe how `wkvm` behaves for its users: switching, machines and presets,
  waiting, checking the login, device setup, and the log. `scenarios/steps.ts` defines each sentence, and a sentence with no definition
  fails its scenario. `tools/cli-scenarios.sh <url>` installs `wkvm` from that server, as `vr`'s does, and runs
  them with a machine token; without a URL they skip.
  - `tools/api-image.sh` runs them against the image on the InMemory driver, where presses are allowed: there
    `wkvm switch --wait` is checked end to end.
  - `beta-test` runs them against beta with `PIPELINE_TOKEN_BETA`, under CONTRIBUTING's rules: only `apitest-` switches
    with `.invalid` addresses, or fake devices, and never `API_MAY_PRESS`. On beta, switching is checked through
    its 503 `xiao-unreachable` path, and device setup through a fake device.
  - `prod-test` checks the download and the install scripts, read-only.

## The rename

WebKVM's Profile object becomes Preset, so that "profile" means only the CLI's instance profile. The rename comes
before the CLI, so the CLI never has a `profile` noun for it. It is a breaking wire change. Its only client today
is the SPA, which ships in the same image, so nothing outside breaks.

| Where | What changes |
| --- | --- |
| Contract | `profiles.tsp` → `presets.tsp`. The types `Profile`, `ProfileId`, `ProfileSettings` and `ProfileCreated` are renamed, and so are the routes `/api/profiles…` → `/api/presets…` and the events `profile.changed`/`profile.removed` → `preset.changed`/`preset.removed`. Doc comments in `switches.tsp`, `switch-requests.tsp` and `events.tsp` change too.  |
| Backend | `Profiles/` → `Presets/`: the record, the handlers and `ProfileCreateReplays`. Also `TargetServices` (store, catalog noun `"profile"`, snapshot key), `TargetSnapshots`, `AppJsonContext`, `SwitchReferences`, `SwitchRequestBatch`, `SwitchTarget` and `ChangeEventRegistration`. |
| UI | The store, API calls, types, the fake API and messages (`src/frontend/src/kvm/`), and `kvm-app`, `target-list` (`kind="profiles"`), `settings-view`: "Profiles", "Apply", "New profile from current inputs". |
| Tests | The API tests (`TargetSetTests`, `TargetWire`), the unit tests (`TargetSetCatalogTests`, `MachineHandlerTests`, `ChangeEventRegistrationTests`, `SwitchSnapshotTests`), the frontend tests, and the screenshot fixtures (`tools/screenshots/fixtures.ts`, `GET /api/profiles`). The screenshots are looked at again. |
| Docs | CONTRIBUTING (layout, persistence, the events and the endpoint table), `src/frontend/README.md`, and the roadmap's Control panel row. |
| Untouched | OIDC's `profile` scope (`openid profile email`) and the firmware's Cargo release profile are other meanings of the word. |

**Stored data.** The store's snapshot is `profiles.json` in `Storage:Directory` (the chart's data volume), and it
becomes `presets.json`. The prod volume has no data in it today, and beta holds only test data. So the rename ships
with no migration code:

1. Before the deploy, check that prod's `profiles.json` is absent or `[]`, by listing the volume, without printing
   other files.
2. The new build reads only `presets.json`.
3. After the deploy, delete the leftover `profiles.json` on prod and beta.

If prod holds data by then, the deploy needs a short downtime and a rename of the file in step 1. Its JSON shape
(id, name, inputs) is unchanged.

## Differences from `pl` and `vr`

| Difference | Why |
| --- | --- |
| The binary is `wkvm`, not the service's short name. | `kvm` clashes with qemu's `/usr/bin/kvm`, as `rg` did for `reg`. |
| A default verb (`wkvm switch desk-kvm 2`), plus plural aliases (`wkvm switches`) and `wkvm apply`. | The owner's daily commands stay short. Noun-verb still works everywhere. |
| A default instance (prod), as `vr` has; `pl` has none. | One prod instance, and the commands are made for the desk. |
| Waits follow SSE as `pl wait` does, where `vr wait` polls. | WebKVM's events already carry every request and setup change. |
| Shipped only from the instance, as `vr` is; `pl` also attaches to GitHub releases. | The binary always matches the deployed API, and no release job is needed. |
