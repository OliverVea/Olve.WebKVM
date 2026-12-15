# Olve.WebKVM — Device link and firmware

> Status: **approved by the owner**, 2026-12-08, with the recommended answers to the open questions; the device
> link is LAN-only for now (owner, the same day). The service side is built: `/device/link`, device setup, the
> per-device credentials, the `device` connection kind, reset and update (`CONTRIBUTING.md`, "The device link").
> The firmware is next. The spec is in `src/spec/` (`device/`, `shared/`, `device-setups.tsp`, `switches.tsp`,
> `events.tsp`).
> Decisions already made are in [architecture.md](architecture.md); the milestones are in [roadmap.md](roadmap.md).

## Summary

- **Each XIAO runs WebKVM's own firmware**, written in Rust on ESP-IDF (`esp-idf-svc`). It is one generic image:
  nothing about the switch, the network or WebKVM is compiled in. The XIAO is single-purpose. Every integration,
  Home Assistant included, goes through WebKVM's public API and event stream, never through the device.
- **The device dials WebKVM on the home LAN.** It opens one TLS WebSocket (`wss://<link host>/device/link`) and
  keeps it open. The socket carries JSON messages, modelled as two unions in a TypeSpec contract of their own. The
  socket is the availability signal: no socket means `unavailable`. There is no broker.
- **The link is LAN-only for now.** It is served by the cluster's Traefik on the node's LAN address, with a Let's
  Encrypt certificate for a LAN host name. There is no public host and no Cloudflare edge, so the edge trust
  question is gone. Internet and VPN access are on the roadmap.
- **Setup uses a code in each direction.** A reset or new XIAO hosts a setup Wi-Fi network. Its setup page asks
  for the home Wi-Fi (from a scan), its password, WebKVM's link host and a one-time setup code from WebKVM's Add
  device page. The device connects with that code. Its page then shows a 6-digit confirmation code derived from a
  key exchange, and the owner types it into WebKVM. A match makes WebKVM issue a per-device credential, sealed to
  the device. The device hosts setup Wi-Fi again only after an explicit reset.
- **Reset to setup** comes from WebKVM (a command), or from the switch itself: five short power-ups in a row.
  Normal use can't produce that pattern.
- **The firmware has what ESPHome gave for free:**
  - OTA through WebKVM, with automatic rollback;
  - a safe mode;
  - watchdogs;
  - a factory reset;
  - its logs and the switch's serial log, sent to WebKVM;
  - a USB serial console, for the bench only.
- **The runtime configuration from switch-config stays.** A switch gains a `connection` that depends on its
  firmware: an `esphome` address that is typed in, or a `device` identity that setup creates. The ESPHome HTTP
  driver stays as the interim driver until all three XIAOs run the new firmware.
- **The device contract is its own TypeSpec compile.** It is emitted as JSON Schema for the Rust types (typify)
  and, after a proposed change to `@olivervea/typespec-csharp`, as C# records. Only `KvmInput` and `KvmPower` are
  shared with the public contract.
- **MQTT is the alternative we didn't take.** It would add a broker to run, expose and keep in sync with
  WebKVM's credentials, and buy nothing once Home Assistant goes through WebKVM.

## Owner decisions so far

| Area | Decision |
| --- | --- |
| Firmware | Own firmware in Rust, replacing ESPHome; one generic image; setup-time provisioning. |
| Integrations | The XIAO is single-purpose: Home Assistant and everything else go through WebKVM's API, never the device. |
| Contract | The device interface is its own contract (its own spec, namespace, output, route and credentials), kept out of the public OpenAPI document and the SPA's client. Only types that mean the same on both sides are shared. |
| Transport | One TLS WebSocket per device, carrying message unions modelled in TypeSpec. No REST + SSE for the device. |
| Reach | The home LAN only, for now ("just use local connection for now", 2026-12-08). Internet and VPN access come later (roadmap). |
| Setup | Setup Wi-Fi plus a plain form (first build). A setup code goes from WebKVM to the device, and a confirmation code from the device to WebKVM. Setup Wi-Fi only after an explicit reset: there is no automatic fallback hotspot. |
| Vision | QR provisioning, and automatic machine recognition (roadmap, Vision). |
| Runtime config | The switch-config work stays as WebKVM's runtime configuration area, with a firmware-specific connection part per switch. |
| C# types | Fix the owner's emitter rather than work around it (see [The emitter change](#the-emitter-change-olveutilities)). |
| Firmware must-haves | OTA with automatic rollback, safe mode or recovery for a sealed board, watchdog, factory reset, remote logs through WebKVM, a local USB serial debug route. |

## Overview

```
 XIAO (own firmware) ──wss /device/link──▶ Traefik on the node ──▶ WebKVM ◀── SPA, Home Assistant, scripts
   on the home Wi-Fi                        LAN address :443         (public API /api/*, over Tailscale)
                                            (TLS ends here)
```

- **Device link:** `GET /device/link`, upgraded to a WebSocket, on a LAN host that exposes that path and nothing
  else.
- **Public API:** unchanged in kind. It stays on the Tailscale-private host, and it is where switches are
  configured and devices are set up.

### Reaching WebKVM on the LAN

Found in Olve.Homelab and the cluster (2026-12-08):

- **Traefik is already on the LAN.** k3s's bundled Traefik is a `LoadBalancer` Service exposed by klipper-lb
  (`svclb-traefik`) on the node's LAN address, ports 80 (`web`) and 443 (`websecure`). Olve.Homelab adds the
  node's Tailscale address as an external IP. LAN clients reach Traefik there and arrive SNATed by klipper-lb.
- **There is no LAN DNS to use.** The cluster has no mDNS, and nothing in the homelab repos runs a LAN DNS server
  (no Pi-hole, AdGuard or dnsmasq config). A XIAO resolves names through the router's DHCP-given DNS, which
  answers from public DNS. The existing `-private` hosts resolve to the node's Tailscale address, which a XIAO
  can't reach.
- **Certificates come from Let's Encrypt by DNS-01** (cert-manager's `letsencrypt-prod` issuer, Cloudflare
  solver). So a certificate can be issued for a name whatever address it points at, and the XIAO verifies it
  with ESP-IDF's CA bundle.

**The route: a LAN host in public DNS pointing at the node's LAN address.** This is one more `apps` entry in
Olve.Homelab, the same pattern as the `-private` hosts, which publish the Tailscale address:

| Field | Value |
| --- | --- |
| `host` | A LAN name, e.g. `kvm-link.ovea.pro` |
| `externalDnsTarget` | The node's LAN address (external-dns writes the A record) |
| `cloudflareProxied` | `false` |
| `clusterIssuer`, `tlsSecretName` | `letsencrypt-prod`, a secret of its own |
| `forwardAuthMiddleware` | `""`: the device link has its own auth |
| `paths` | `[/device/link]` only; every other path 404s |

- **TLS stays on.** The XIAO connects to `wss://webkvm-lan.…/device/link` and verifies Traefik's Let's Encrypt
  certificate. No pinning, and no plain `ws://`. The one exception is a bench image for a local WebKVM without a
  certificate, built with a switch that no release sets (firmware README, "Bench image without TLS").
- **What could break it** (open question 3):
  - Some routers drop public DNS answers that point at private addresses (DNS rebind protection). The check: from
    a LAN machine, the name must resolve to the node's LAN address. If the router drops it, either allow the
    domain in the router, or have the firmware fall back to a public resolver for the link host.
  - The node's LAN address must be stable: a DHCP reservation or a static address.
  - Traefik's `websecure` entry point has `readTimeout` set to 600 s in Olve.Homelab. Check on the bench that a
    socket outlives it. If it doesn't, the device reconnects within about a second each time, and a dedicated
    entry point without the timeout fixes it.
- **Rejected for the LAN:**
  - A `.local` name over mDNS: no public CA issues a certificate for it, so the XIAO would need a pinned
    certificate.
  - Connecting to the bare LAN address while verifying the certificate against the host name: it needs a
    common-name override in the WebSocket client, which `esp-idf-svc` may not expose, and a name is clearer for
    the owner.
  - Plain `ws://`: not needed, since a verifiable certificate is available.

## Runtime configuration

The switch-config work is WebKVM's runtime configuration area. Switches are persisted through the snapshot store
and edited through the public API. The web app comes later, mock first.

**What stays as built**
- Switches as runtime configuration: `POST`, `PUT` and `DELETE /api/switches`, persisted in `switches.json`.
- The catalog and the per-switch request queue.
- A taken key answers 409. `Idempotency-Key` works on create.
- `unavailable` next to `unknown`, and `readsState`.
- The events: `switch.added`, `switch.changed` and `switch.removed`. Removing a switch fails its waiting and
  pressing requests, tagged `switch-removed`.
- The ESPHome driver, and the shared ESPHome credential pair in configuration.

**What changes (in the spec draft)**

| Change | Why |
| --- | --- |
| `address` → `connection: { kind: "esphome", address }` on `KvmSwitch`, `NewSwitch` and `SwitchSettings` | The firmware-specific part of a switch. **A breaking wire change.** Nothing is deployed, so no client breaks. |
| A new connection kind, `connection: { kind: "device", deviceId, firmware, updateAvailable, needsSetup }` | A device switch is created by setup (`POST /api/device-setups`) and never typed in. `POST /api/switches` still adds ESPHome switches only. `PUT` can't set a device switch's connection (400). |
| The global `Kvm:Driver` → each switch's `connection.kind` picks the driver | ESPHome and device switches run side by side during the migration. `Kvm:Driver=InMemory` stays as the tests' override. |
| `DELETE` on a device switch revokes its credential | The device is told to reset to setup, now if it is connected, else when it next connects. |
| `POST /api/switches/{id}/device/reset` and `…/device/update` | Reset to setup, and offer the firmware this service ships (`?hold=true` leaves the new image on trial). |
| `POST /api/switches/{id}/device/confirm` and `…/device/reject`, `GET /api/switches/{id}/device` | Keep or drop the image on trial; the device's latest boot (reset reason, slot, trial, app and bootloader SHA-256, heap) and the latest update's phase. Memory only. |
| `activeInput` is `Shared.KvmInput \| null` | The same wire (an integer from 1 to 4); the type is shared with the device contract. |
| `device-setup` events on `GET /api/events` | The Add device page follows a setup live. |

**Later:** service-level settings, such as how long setup codes live or whether firmware updates are automatic.
These would sit at `/api/settings`, in their own spec file, persisted the same way. Until then they are
configuration keys with defaults.

## Device setup (first build)

### Flow

1. **Add device in WebKVM.** The owner fills the Add device form: key, name, input count and `readsState`, plus
   `switchId` to set up the device of an existing switch. The form calls `POST /api/device-setups`. The answer
   carries a one-time **setup code** (`XXXX-XXXX`, 8 characters of Crockford base32, 40 bits) and the **link
   host**. The setup is `waiting` and expires in 30 minutes. Setups live in memory only.
2. **Join the device's setup Wi-Fi** (`WebKVM-setup-XXXX`) from a phone or a laptop. The setup page opens by
   itself, as a captive portal (see [Phones](#phones-on-a-network-with-no-internet)), or at `http://192.168.4.1/`.
3. **Fill in the setup page's plain form:**
   - the home Wi-Fi network, picked from a scan (rescan, or type a hidden network's name);
   - its password;
   - the link host;
   - the setup code.
4. **The device joins the home Wi-Fi while the setup network stays up** (AP and station at once). A wrong
   password, a missing network or an unreachable host shows on the page with a retry. Nothing reboots, which
   matters for [migration](#migration-of-the-three-xiaos).
5. **The device opens the link** with `Authorization: Setup <setup code>`. The setup becomes `confirming`, and
   the Add device page shows the waiting device (chip, firmware).
6. **Key exchange:** `welcome` (`setup: true`) → `setup-commit` → `setup-key` → `setup-reveal` (see below). Both
   sides now hold a shared key and the same **6-digit confirmation code**. The device's page shows it in large
   digits.
7. **The owner types the code into WebKVM** (`POST /api/device-setups/{id}/confirm`) within 5 minutes.
   - A wrong code answers 400 with the attempts left. The third wrong code cancels the setup and closes the
     socket (4003).
   - A second socket with the same setup code cancels the setup and closes both sockets, since the code may
     have leaked.
8. **On a match**, WebKVM makes the device's credential: 32 random bytes, stored only as a SHA-256 hash. It sends
   them sealed with the shared key (`credential`).
   - The device stores the credential with its `deviceId` and answers `ack`.
   - WebKVM creates the switch, or re-links `switchId` and revokes that switch's old credential.
   - The setup becomes `ready`.
   - The socket carries on as the device's own.
   - The device's page shows "done" and the setup network goes down a minute later.

The home Wi-Fi password is typed once, on the device's own page. It is stored only on the device and never
reaches WebKVM.

### The confirmation code comes from the key exchange

This works like Bluetooth's numeric comparison, with a commitment so neither side can choose its values after
seeing the other's. Like the OAuth device flow, the code is short-lived, attempts are few, and a mismatch cancels.

| Step | Message | Content |
| --- | --- | --- |
| 1 | service → `setup-commit` | `C = SHA-256(Ps ‖ Ns)`: a commitment to the service's ephemeral P-256 key `Ps` and 16-byte nonce `Ns` |
| 2 | device → `setup-key` | the device's ephemeral key `Pd` and nonce `Nd`, in the clear |
| 3 | service → `setup-reveal` | `Ps`, `Ns`; the device checks them against `C` and closes the socket on a mismatch |
| 4 | both | `Z = ECDH(Pd, Ps)`; `code = BE32(SHA-256("webkvm-setup-v1" ‖ Pd ‖ Ps ‖ Nd ‖ Ns)[0..4]) mod 10⁶`; `K = HKDF-SHA256(Z, salt = Nd ‖ Ns, info = "webkvm-credential-v1")` |
| 5 | service → `credential` | AES-256-GCM under `K`, with `deviceId` as associated data (it travels in the clear next to `sealed`): a 12-byte nonce, the ciphertext, the tag |

- **Should the code come from the key exchange? Yes.**
  - A device that only got hold of the setup code shows its own code on its own page. The owner reads the code
    from the real device, so a rogue device can't be adopted. A random code would give that much too.
  - Deriving the code from the keys also stops an active man in the middle. Each of the attacker's two legs has
    different keys, so the two sides show different codes. Because the service commits first, the attacker can't
    grind a match: one try in a million, and 3 tries cancel.
  - A random code relayed by the attacker would match while the attacker held the keys that seal the credential.
- **Why seal the credential when the link is TLS:**
  - With the link on the LAN, TLS ends at the cluster's own Traefik, so no third party sees the plaintext.
    Sealing still keeps the credential out of reach of anyone holding a mis-issued certificate for the link host.
  - It also keeps setup safe without change once internet access comes (roadmap). A third-party TLS terminator,
    such as a Cloudflare Tunnel, would then see the plaintext.
  - After setup, the device presents the credential at each upgrade as a bearer token over TLS.
- **What the C3 needs:**
  - P-256 ECDH, SHA-256, HKDF and AES-256-GCM. The RustCrypto crates (`p256`, `sha2`, `hkdf`, `aes-gcm`) are
    portable and host-testable; mbedTLS in ESP-IDF is the alternative.
  - Random numbers from `esp_fill_random`, which is a true RNG while Wi-Fi is on, as it is during setup.
  - SHA and AES have hardware acceleration on the C3. P-256 runs in software: a one-off cost of a fraction of a
    second (measure it on the bench).
  - No extra hardware is needed.

### Setup network security

| Question | Proposal |
| --- | --- |
| When is it up | Only while the device is unprovisioned (new, or after a reset), for 30 minutes after each boot. After that the device idles until the next power-up. It never starts because the home Wi-Fi was lost: a provisioned device keeps retrying its saved network. |
| Password | **WPA3-SAE with a fixed, documented password** (`webkvm-setup`). The password only keeps passers-by out. SAE keeps the traffic private from a passive listener, even one who knows the password. It doesn't stop a look-alike network with the published password, which could collect the home Wi-Fi password typed into the plain-HTTP page. That risk is accepted because the setup network runs only after an explicit reset, for at most 30 minutes, and an attacker must be in radio range at that moment. WPA2-PSK only as a fallback if the C3's SAE SoftAP or a phone fails, because with a known WPA2 password a captured handshake decrypts the session. An open network is rejected: the page has no TLS, since no browser trusts a certificate the device makes for itself. |
| Setup code | One-time, 40 bits, expires in 30 minutes, compared in constant time. Unknown codes answer 401, and failed upgrades are rate-limited service-wide (e.g. 10 a minute). LAN clients all reach the service SNATed by klipper-lb, so a per-address limit can't tell them apart. With 40 bits and 30 minutes, guessing stays out of reach either way. |
| Confirmation code | 6 digits, 5 minutes, 3 attempts; a mismatch cancels. |
| Credential | 256 bits, stored hashed, revocable: removing the switch or resetting the device revokes it. The device presents it as a bearer token at each upgrade, over TLS to the cluster's Traefik. Revoked credentials are kept as tombstones, so a device that was offline gets `reset` when it next connects. An unknown credential answers 401, and the device keeps retrying at its slowest backoff. It never goes to setup on its own. |
| Reset | Wipes the Wi-Fi, the link host, the `deviceId` and the credential. It leaves the app, the rollback state and ESPHome's own storage alone. |

### Phones on a network with no internet

- **Android with mobile data on** treats a Wi-Fi network with no internet as not validated and keeps its default
  route on mobile data, so a browser tab to `192.168.4.1` can go the wrong way. Its captive-portal sign-in
  screen, however, is bound to the Wi-Fi network.
- **iOS** shows a captive-portal sheet when its probe is answered. Otherwise it asks whether to "Use Without
  Internet".
- **So the device answers the phones' connectivity probes the way ESPHome's captive portal does:** every DNS name
  resolves to `192.168.4.1`, and every HTTP path leads to the setup page. The phone then opens the page itself, on
  the setup network.
- **Leaving the sheet is fine.** Once the owner has read the code, the iOS sheet may close and drop the setup
  network. The device's link runs over the home Wi-Fi.
- **Verify this with a spike on one Android and one iOS phone** before building the page (open question 4).

## Reset to setup

| Trigger | How | Can normal use trigger it? |
| --- | --- | --- |
| WebKVM | `POST /api/switches/{id}/device/reset`, or removing the switch. WebKVM revokes the credential at once and sends `reset` now or on the next connection. | Only by an owner's action in WebKVM. |
| Power-cycle pattern (**recommended physical trigger**) | Five power-ups in a row, each lasting under 5 seconds and each followed by at least 2 seconds unplugged, with the fifth left on. The firmware counts a boot only when ESP-IDF reports `POWERON` as the reset reason, and the boot has run long enough (about 0.5 s) to write the count. Staying up 5 s clears the count, as does any other reset reason (brownout, watchdog, panic, software). The 2 s off-time lets `VBUS` drain: plugged back in too soon, the XIAO may report `BROWNOUT`, which clears the count. Bench-check this (open question 6). | No, as the next bullets explain. |
| Bench only, lid off | Hold the XIAO's BOOT button for 10 s after start-up, or type `reset-setup` on the USB serial console. | No: it needs the lid off. |

Why normal use can't trigger the power-cycle pattern:
- **The XIAO is powered from the switch's `JP1` `VBUS`, which is up whenever the barrel jack is in, even when
  the switch is soft-off.** So a power cycle means pulling the jack or switching the power strip. The power
  button and remote never cut the XIAO's power.
- **Plug chatter or a sagging supply can't add up to a reset.** Contact chatter makes boots too short to count. A
  sagging supply resets as `BROWNOUT`, which clears the count.
- **It can't collide with the bench procedure.** The bench proof of concept's test was three 12 V cycles with the
  switch used in between. That is fewer than five, and each cycle stayed on far longer than 5 s.
- **Flash wear is negligible:** one NVS write per boot, and one to clear.

**Rejected: an input-switching pattern seen through `JP1`.**
- Hotkeys from a connected PC, the remote and the front buttons all switch inputs. Normal use, or a machine, can
  produce any input sequence.
- It needs `JP1` wired (`readsState`) and the switch powered on.
- `JP1` shows only the active input, not which button was pressed.

## The device contract

`src/spec/device/main.tsp` (namespace `DeviceLink`) is compiled on its own: `src/spec/device/tspconfig.yaml`, with
`bun run compile:device`. Its output is one bundled JSON Schema, `artifacts/device/device-link.json`. It is not
part of `openapi.json` (checked: the draft's OpenAPI document has no device types) or the SPA's client.

### Transport

| Aspect | Design |
| --- | --- |
| Route | `GET /device/link`, upgraded to a WebSocket, on the LAN link host (see [Reaching WebKVM on the LAN](#reaching-webkvm-on-the-lan)). Outside `/api/`: it isn't the JSON API. |
| Auth at the upgrade | `Authorization: Device <credential>` (base64url), or during setup `Authorization: Setup <setup code>`. Anything else answers 401 and no socket opens. Not the JWT scheme: a device has no user. |
| Version | The subprotocol `webkvm-device.1` (`Sec-WebSocket-Protocol`) and `protocol: 1` in `hello` / `welcome`. A service that doesn't speak the device's version closes with 4002. **`hello`, `welcome`, `firmware`, `firmware-progress` and the binary frames never change across versions**, so a device on any version can always be updated. |
| Framing | One JSON message per text frame, told apart by `type`. Binary frames carry firmware only: a 4-byte big-endian offset, then up to 4 KiB of the image. |
| Ids and acks | Each side numbers its messages 1, 2, 3 … per connection (`id`). An answer names what it answers (`replyTo`). A `press` is answered in-band by `pressed` once the button is released, or by `ack` with `ok: false` and a `reason`. `firmware`, `reset`, `restart`, `replay-serial` and `credential` are answered by `ack`. State, serial, log and health messages need no answer. Nothing is resent after a reconnect: a press in flight when the socket drops fails, as switch-config fails a `pressing` request, because a resent press could press twice. |
| Liveness | WebSocket ping and pong from both sides, every 20 s, with a 10 s timeout. Missing a pong closes the socket. The pings also keep any proxy that closes idle sockets from doing so, such as Cloudflare (about 100 s) once internet access comes. No socket means the switch is `unavailable`. After `hello` it is `unknown` until a `state` arrives, and stays `unknown` when `readsState` is false. |
| Reconnect | 1 s, doubling to 60 s, plus up to 20 % jitter. Reset to 1 s after a socket has lasted 60 s. |
| Replacement | A new socket from the same device closes the old one (4004). |
| Close codes | 4001 credential refused, 4002 protocol unsupported, 4003 setup cancelled, 4004 replaced. Also the standard 1000, 1001 (service stopping) and 1007 (malformed JSON). An unknown `type` is logged and ignored, for forward compatibility within a version. |

### Messages

| Device → service | When | Answer |
| --- | --- | --- |
| `hello` | First on every socket: protocol, firmware version, chip, `bootId` (random per boot), reset reason, uptime, OTA slot and `pendingVerify`, `safeMode` | `welcome` |
| `state` | After `hello` and on every change: `power` (`Shared.KvmPower`), `input` (`Shared.KvmInput \| null`). The device isn't told `readsState`, so it always reads `JP1` and sends `state`; where `JP1` isn't wired its lines float, and the service ignores `state` for a switch whose `readsState` is false (see Liveness). | — |
| `pressed` | The button line of a `press` was released | — |
| `ack` | Answers a message that has no answer of its own | — |
| `serial` | Lines of the switch's serial log, numbered per boot, batched every 250 ms or 20 lines; `replay` for the last 50 | — |
| `log` | The firmware's own log lines (info and up), including those from while it was disconnected (a RAM ring of up to 100 lines and 6 KiB): every second, and at once after a `kvm` line (an input change or a press) | — |
| `health` | Every 60 s: RSSI, free heap, the lowest free heap since boot, chip temperature, uptime | — |
| `firmware-progress` | During an update, at least every 16 KiB: receiving, verifying, rebooting, failed | — |
| `firmware-status` | After `welcome` on a set-up socket, and after a confirm: the SHA-256 of the running app image and of the bootloader (each over its image's own length), `pendingVerify` and the trial's seconds left | — |
| `setup-key` | Setup only: the device's half of the key exchange | `setup-reveal` |

| Service → device | When | Answer |
| --- | --- | --- |
| `welcome` | Answers `hello`; `setup: true` on a setup socket | — |
| `press` | Press an input's button (low for 150 ms) | `pressed` or `ack` false |
| `replay-serial` | Send the last 50 serial lines again | `serial` (`replay: true`) |
| `firmware` | Offer an image: version, size, SHA-256 | `ack`, then binary frames and `firmware-progress` |
| `reset` | Reset to setup | `ack`, then the device wipes and reboots |
| `restart` | Reboot | `ack` |
| `firmware-confirm` | Keep the image on trial | `ack` (false when not on trial), then `firmware-status` |
| `firmware-reject` | Drop the image on trial | `ack` (false when not on trial), then the device restarts into the old image |
| `setup-commit`, `setup-reveal`, `credential` | Setup only (above) | `setup-key`, —, `ack` |

### Firmware updates over the link

1. `POST /api/switches/{id}/device/update` (or later an automatic policy) makes WebKVM send `firmware` with the
   version, size and SHA-256 of the image it ships.
2. The device answers `ack`. It refuses with `ok: false` while a press is in progress, when the image is too big
   for a slot, when it already runs that version, or while its own image is on trial.
3. WebKVM sends binary frames in order, keeping at most 16 KiB unacknowledged (`firmware-progress.receivedBytes`
   acknowledges). This bounds the device's buffers. The window is the device's progress interval, so the device
   sends each `firmware-progress` while no frame is in flight: firmware up to 0.1.0+6cc5015cf1ec panics when it
   writes during a TLS read (about one transfer in five with a 64 KiB window), and this window gets it updated.
4. The device writes to its other app slot (`EspOta`). It then checks the size, the SHA-256 and ESP-IDF's own
   image checks, sets the boot slot, reports `rebooting` and restarts.
5. The new image boots on trial (`pendingVerify`). It marks itself valid (`esp_ota_mark_app_valid_cancel_rollback`)
   only on `firmware-confirm` from WebKVM. WebKVM sends it as soon as the device is back on the new image, unless
   the update was offered with `hold`: then it waits for `POST …/device/confirm` or `…/device/reject`. An image
   on trial that no held update waits on (one installed through ESPHome, or from before WebKVM restarted) is
   confirmed when the device connects.
   - On `firmware-reject`, a crash, a hang (watchdog), any restart, or no confirm within 10 minutes, it restarts,
     and the bootloader goes back to the previous image.
   - While unprovisioned (as in migration), the deadline is the setup network's 30 minutes.
6. WebKVM follows the update per device (`GET …/device`, `update.phase`): `sending`, `rebooting`, `trial`, then
   `confirmed`, `rejected` or `rolledBack` (back on the old image without a reject), or `failed` before the
   restart. One update, confirm or reject runs at a time per device, and a device on trial takes no new offer.

`connection.firmware` shows the result, and `connection.updateAvailable` shows when the shipped image differs.

### Shared types

`src/spec/shared/kvm.tsp` (namespace `Shared`) holds the only types both contracts use. They mean the same on
both sides.

| Type | Public contract | Device contract |
| --- | --- | --- |
| `KvmInput` (integer 1–4) | `KvmSwitch.activeInput` | `state.input`, `press.input`, `pressed.input` |
| `KvmPower` (`starting`, `on`, `off`) | Not used | `state.power` |

- **The public `SwitchState` stays its own enum.** It adds `unknown` and `unavailable`, which are the service's
  view of the link, not the switch's power. The service maps `KvmPower` onto `SwitchState`.
- **The device contract makes the shared types definitions of their own** with `@@jsonSchema(Shared.…)`. The
  public compile doesn't see that.

## Contract tooling

### Rust types: JSON Schema → typify

- **Checked with typify 0.4.3 on this draft's bundle,** with named variants and `safeMode`. It refuses the raw
  bundle ("external references are not supported").
- **A short normalisation step makes it work** (about 60 lines in the firmware's `build.rs`):
  1. hoist `$defs` into `definitions`;
  2. rewrite the `X.json` and `#/$defs/X` references to `#/definitions/X`;
  3. turn `const: "x"` into `enum: ["x"]`;
  4. inline the union variants into the `oneOf`.
- **Result:** `#[serde(tag = "type")] pub enum DeviceMessage { Hello { … }, StateReport { … }, … }`, and the same
  for `ServiceMessage`, which is what the firmware wants. typify makes `KvmInput` a `NonZeroU64`, which checks
  only the minimum, so the firmware swaps in its own type that checks 1–4 on decode.
- **Without step 3 or 4** typify falls back to untagged enums.
- **Not progenitor:** it generates HTTP clients from OpenAPI, and the device contract is neither HTTP operations
  nor OpenAPI.
- **The firmware build reads `artifacts/device/device-link.json`.** Nothing generated is committed, so the
  pipeline compiles the spec before the firmware, and `build.rs` fails with a clear message if the schema is
  missing.

### C# types

- **The owner's emitter generates nothing for the device contract today: checked, 0 records.** It collects models
  only from HTTP operations, and the device contract has none.
- **Given operations that reference the two unions,** it already renders exactly what the service needs (checked
  with a throwaway probe):
  - `[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]` abstract records `DeviceMessage` and
    `ServiceMessage`;
  - a `[JsonDerivedType]` per variant, each a sealed record without its `type` property;
  - `KvmPower` as a string enum;
  - entries in the JSON source-generation context.
- **So the fix is about which types it collects, not how it renders them.** The draft already marks both unions
  `@discriminated(#{ envelope: "none", discriminatorPropertyName: "type" })` with named variants. That leaves the
  JSON Schema output as it was (checked).

### Golden fixtures

- **`src/spec/device/examples/<message>.json`:** at least one example per message type, binary frames aside.
- **Both sides read them:**
  - a TUnit test deserialises each example into the generated union, serialises it back and compares the JSON
    semantically;
  - `cargo test` in `firmware/protocol` does the same with serde.
- **Both tests also check that every variant of each union has an example.** C# reads the `[JsonDerivedType]`
  list; Rust uses an exhaustive match.
- **Two more fixed vectors for the setup crypto:** the code and the sealed credential, from fixed keys and
  nonces. Both the C# and the Rust tests check them, so the two implementations can't drift.

## The emitter change (Olve.Utilities)

`@olivervea/typespec-csharp` lives in Olve.Utilities (`src/typespec-csharp/`), next to its runtime package
`Olve.TypeSpec`.

**Proposal:** a decorator that marks types for emission whether or not an operation reaches them. It is
`@Olve.CSharp.emitTypes`, on a namespace (every model, enum and named union declared in it) or on one model,
union or enum.

**Why not trigger on `@TypeSpec.Events.events` unions?** In this emitter `@events` means a server-sent event
stream, and those unions get `IServerSentEvent` and `EventType`. Device messages aren't SSE events, and their real
shape is a discriminated union.

**What the device contract would get** (`prefix: DeviceLink`, `namespace: Olve.WebKVM.DeviceLink`):
- `DeviceLinkModels.g.cs` with the records, enums and the two polymorphic unions;
- `DeviceLinkJsonContext.g.cs` with every one of them as a `[JsonSerializable]` root;
- no `DeviceLinkApi.g.cs`.

**Why it is AOT-safe:**
- Source-generated polymorphism needs no reflection.
- The context already sets `AllowOutOfOrderMetadataProperties = true`, so `type` needn't come first. Rust's serde
  writes it first anyway.
- An unknown `type` throws `JsonException` when read. The hub catches it, logs it and ignores the message.

### Files and the shape of the change

| File | Change |
| --- | --- |
| `src/typespec-csharp/lib/main.tsp` | `extern dec emitTypes(target: Namespace \| Model \| Union \| Enum);` with its doc and an example. |
| `src/typespec-csharp/src/decorators.js` | `$emitTypes` stores the target in a new state map. `$decorators["Olve.CSharp"]` gains it, and a `getEmitTypeRoots(program)` reads the map. |
| `src/typespec-csharp/src/lib.js` | The state key `emitTypes`. No new diagnostic: a marked union without `@discriminated(#{ envelope: "none" })` gets the existing `unsupported-type` warning and `JsonElement`, as today. |
| `src/typespec-csharp/src/collect.js` | A "type roots" pass after the operations and before the validators and the JSON roots. It walks each marked namespace with `navigateTypesInNamespace` (`includeTemplateDeclaration: false`) and runs each declared model, enum and named union through the existing `csType` at read visibility. A message has one shape both ways. The existing `registerUnion` / `enumType` / `modelType` do the rest, and `jsonTypes` already includes every registered type. With no `@service`, the default prefix becomes the first marked namespace's name. |
| `src/typespec-csharp/src/index.js` | Write `<prefix>Api.g.cs` only when the contract has operations. |
| `src/typespec-csharp/src/render.js` | No change: the probe showed the current rendering is right. |
| `src/typespec-csharp/test/fixtures/messages.tsp`, `test/snapshots/messages/` | A marked namespace with no `@service` and no operations. It has two discriminated unions, a numeric enum, an enum from another namespace, a nullable, an array of models, and a model no union uses. A snapshot test asserts no diagnostics and only the Models and JsonContext files. |
| `src/typespec-csharp/test/fixtures/unsupported.tsp` | An untagged union in a marked namespace, asserting `unsupported-type`. |
| `tests/Olve.TypeSpec.AotSmoke/` | Also emit the messages fixture, and round-trip one message of each union through the generated context under Native AOT, reading one with `type` last. |
| `src/Olve.TypeSpec/build/Olve.TypeSpec.targets` | An optional `Root` metadata on `TypeSpecContract`: the folder that holds `package.json` and `node_modules`, where the install and the compile run, and whose `**/*.tsp` are the inputs. It defaults to the contract's folder, as today. The device contract sits in `src/spec/device/` and imports `../shared/`, but its packages are in `src/spec/`. The existing `TypeSpecInstallCommand` / `TypeSpecCompileCommand` overrides aren't enough: install and compile would still run in `device/`, and the inputs would still be `device/**/*.tsp`, so an edit to `../shared/kvm.tsp` wouldn't trigger a rebuild. `tsp compile device/main.tsp` run from `src/spec/` finds `device/tspconfig.yaml` by itself (checked). The "one `TypeSpecContract` per project" rule stays: WebKVM puts the device types in their own project. |
| `src/typespec-csharp/README.md`, `src/Olve.TypeSpec/README.md`, `olve-packages/skills/olve-typespec/SKILL.md` | Document `@emitTypes`, a types-only contract and `Root`. Add them to the skill's "Supported" list. |

### Release and the version WebKVM moves to

**How Olve.Utilities releases, per its `CLAUDE.md` and `.github/workflows/`:**
1. A pull request to `main`, which GitHub requires. Its checks:
   - the .NET tests on Ubuntu and Windows, with a dry-run pack;
   - the emitter's `npm run check` (lint, format, snapshot tests);
   - the Native AOT smoke test.
2. Agents merge their own pull request once the checks pass, with a rebase merge. Commit subjects are single-line
   conventional commits, e.g. `feat(typespec-csharp): emit types no operation references`.
3. The push to `main` runs the tests again. Commitizen then bumps the version, writes the changelog, tags `v…`
   and makes a GitHub release.
4. Both packages publish from the tag at the same version: `Olve.TypeSpec` to NuGet (trusted publishing), and
   `@olivervea/typespec-csharp` to npm, its `package.json` version set from the tag.

**Version:** `major_version_zero` is on, so a `feat` bumps the minor: **0.63.2 → 0.64.0**, or the next minor if
something else is released first.

**WebKVM then moves:**
- `Directory.Packages.props` `Olve.TypeSpec` and `src/spec/package.json` `@olivervea/typespec-csharp`, both
  0.63.2 → 0.64.0 (and `bun.lock`).
- `src/spec/device/main.tsp` imports the emitter and marks `@Olve.CSharp.emitTypes` on `DeviceLink`.
- `src/spec/device/tspconfig.yaml` adds the C# emitter (`namespace: Olve.WebKVM.DeviceLink`,
  `prefix: DeviceLink`, its own output folder).
- A new project, `src/backend/Olve.WebKVM.DeviceLink/`, with
  `<TypeSpecContract Include="../../spec/device/main.tsp" Root="../../spec/" GeneratedDir="…" />`. The service
  references it.

The release needs a push and a pull request in Olve.Utilities, which this design task doesn't do. It is part of
the build, after the owner approves. The device side of WebKVM waits for it; there are no hand-written stand-ins.

## WebKVM service side

| Part | Design |
| --- | --- |
| Endpoint | Mapped by hand: `app.Map("/device/link", …)`. It checks the `Authorization` header first, then `AcceptWebSocketAsync(new WebSocketAcceptContext { SubProtocol = "webkvm-device.1", KeepAliveInterval = 20 s, KeepAliveTimeout = 10 s })`. `KeepAliveTimeout` (.NET 9+) aborts the socket when a ping gets no pong. WebSockets and the source-generated JSON context are Native-AOT-safe. |
| **STANDARDS exception** | "Every endpoint MUST be a contract operation" and the JWT fallback policy don't fit a WebSocket upgrade. TypeSpec's HTTP library can't express one, and a device has no user. The device link is a hand-mapped endpoint with its own scheme (device credential or setup code), allowed anonymous at the JWT layer. **Needs the owner's approval as a written exception** in `docs/STANDARDS.md`. |
| Device hub | A singleton keeping one connection per device. It numbers what it sends, correlates answers by `replyTo` with timeouts, maps `state` onto the switch's observed state, and makes a switch `unavailable` when its socket closes. |
| Driver | `DeviceKvmDriver` implements the existing driver interface over the hub. A press sends `press` and waits up to 2 s for `pressed`. Each switch's `connection.kind` picks `EspHomeKvmDriver` or `DeviceKvmDriver`. |
| Stores | `devices.json` through the snapshot store: `deviceId`, credential hash, `switchId`, created, last firmware, and `revokedAt` for tombstones. Setups stay in memory. |
| Events | `device-setup` on `GET /api/events`; `switch.changed` when `connection.firmware`, `updateAvailable` or `needsSetup` changes. |
| Logs | `log` and `serial` lines go to the service's logs, scoped by switch key, `deviceId` and `bootId`. Reading the serial log through the API is a later feature. `health` can become metrics when OTLP export is on. |
| Firmware image | Built in the same pipeline run and copied into the service's image with its version and SHA-256. `updateAvailable` compares it with each device's `firmware`. |
| Configuration | `Devices:LinkHost` (shown on the Add device page) and `Devices:SetupCodeLifetime`. Neither is secret. Device credentials are generated and stored hashed, never configured. |
| Replicas | One. The hub is in memory, as the request queue already is. |
| Chart and routes | The chart has no Ingress (routes live in Olve.Homelab), so nothing WebSocket-specific goes in the chart beyond a termination grace period that lets sockets close with 1001. In Olve.Homelab: a LAN host for the link with `paths: [/device/link]` only, its DNS record pointing at the node's LAN address, and a Let's Encrypt certificate (see [Reaching WebKVM on the LAN](#reaching-webkvm-on-the-lan)). Traefik proxies WebSockets without extra configuration. Check that a socket outlives the `websecure` `readTimeout` (open question 3). Beta gets its own LAN host the same way. |

## Firmware (Rust)

### Stack: std with esp-idf-svc

| Need | std + `esp-idf-svc` | no_std `esp-hal` + embassy |
| --- | --- | --- |
| Wi-Fi station + AP, scan | `EspWifi` (APSTA) | `esp-wifi` / `esp-radio`: possible |
| TLS with a CA bundle | mbedTLS with ESP-IDF's certificate bundle (`crt_bundle_attach`) | `embedded-tls`: TLS 1.3, limited certificate validation |
| WebSocket client | `EspWebSocketClient` over `esp_websocket_client`: headers, subprotocol, `ping_interval_sec`, `pingpong_timeout_sec` | No maintained client with TLS: to be written |
| OTA with rollback | `EspOta`, ESP-IDF's bootloader rollback | Newer crates; bootloader integration by hand |
| NVS, HTTP server, watchdog, logging | `EspNvs`, `EspHttpServer`, the task watchdog, `EspLogger` | To be assembled |

**std is clearly the better fit:** every hard part is a maintained ESP-IDF component. no_std would buy a smaller
image and async throughout, but the link, TLS and OTA would need to be built by hand.

### Toolchain (ESP32-C3, RISC-V)

- **Rust nightly** (pinned in `rust-toolchain.toml`) with `rust-src`. The target `riscv32imc-esp-espidf` is tier 3
  and needs `build-std = ["std", "panic_abort"]`. The C3 needs no Xtensa fork (`espup` is for Xtensa chips only).
- **`ldproxy` as the linker, and `espflash`** to flash and monitor over USB.
- **`esp-idf-sys` builds ESP-IDF itself** and downloads it and its RISC-V GCC on the first build. It needs Python
  3, git, CMake and Ninja.
- **The pipeline builds with Espressif's `espressif/idf-rust` image**, pinned by tag.
- **`.cargo/config.toml`:**
  - `target = "riscv32imc-esp-espidf"`;
  - `linker = "ldproxy"`;
  - `runner = "espflash flash --monitor"`;
  - `rustflags = ["--cfg", "espidf_time64"]`;
  - `MCU = "esp32c3"` and a pinned `ESP_IDF_VERSION`.
- **`sdkconfig.defaults`:**
  - app rollback on (`CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE`);
  - the certificate bundle;
  - the custom partition table;
  - the task watchdog;
  - SoftAP SAE;
  - the console on the C3's USB Serial/JTAG.

### Where it lives

- **`firmware/` in the WebKVM repo.** The contract, the service and the firmware change together, the fixtures
  are shared directly, and the firmware's version is WebKVM's version.
- **`firmware/protocol/`:** a host-testable library with `cargo test` on the build machine. It holds:
  - the generated message types;
  - the setup crypto;
  - the `JP1` decoder;
  - the serial line cutter;
  - the reconnect backoff;
  - the reset-pattern counter.
- **`firmware/xiao/`:** the ESP binary, which depends on `protocol` by path.
- **They are two crates, not a workspace,** so each keeps its own target.
- **The firmware's tasks:** link, `JP1` monitor, serial reader, press executor, health, OTA writer, the setup web
  server while unprovisioned, and the USB console.

### What it ports from the ESPHome configuration

| Function | From ESPHome | In the firmware |
| --- | --- | --- |
| Presses | K1–K4 on GPIO3–6 (D1–D4), open-drain, active low, 150 ms; `Input N` pressed KN | The same pins and timing. Each input presses the line that selects it (`protocol::press`): on the KCEVE KVM K1–K4 select inputs 4, 3, 2, 1, so ESPHome's `Input N` selected input 5 − N. One press at a time; answered with `pressed`. |
| `JP1` state | `GPIO1` → GPIO7 (D5), `GPIO2` → GPIO10 (D10), `SW` → GPIO20 (D7); inputs, no pulls. Settle 30 ms. Input = (g1 ? 2 : 0) + (g2 ? 1 : 0) + 1. `starting` until a strobe completes (`SW` low under 2.5 s, then high) or `SW` is high with no edge for 3 s. An input shows once `SW` is high and stable for 100 ms. `off` once `SW` is low for 2.5 s or more. Re-checked every 250 ms. | The same state machine, in `protocol` with an injected clock and tested on the host; it sends `state` on change. One addition: while it shows an input, a switch shows about 80 ms into the strobe, once the lines have held still for 50 ms after the 30 ms settle (the bits take the new code as `SW` falls); the strobe's end confirms it, or corrects it. A switch to input 1 shows early only when the serial log's `Routing Change` names input 1 too (read about 10 ms after the fall on kvm-poc), since `00` is also the KVM going off, which prints none; otherwise it waits for the strobe's end. "Ours" (our own press within 5 s) moves to the service, which knows its presses. |
| Serial log | UART RX only on GPIO8 (D8), 115200, pull-up, 4 KB buffer. Cut at LF; CR and NUL dropped; non-printables as `\xNN` (upper-case hex); cut at 200 bytes (an escape at the cut can make a line 203 characters); an unterminated tail after 1 s idle. A ring of 50 for replay. A queue of 100 paced at 150 ms. | The same cutting, numbered per boot, sent in batches (`serial`). The 150 ms pacing goes: it existed only for ESPHome's entities. `Routing Change PortN` (input 4 − N) and EDID dumps stay in the lines; the service can parse them later if a switch without `JP1` needs it. |
| Boot report | `debug` reset reason, `version`, `uptime` | `hello`: reset reason, firmware, `bootId`, uptime, OTA slot, `safeMode`. |
| Health | `wifi_signal`, `internal_temperature`, `uptime`, `wifi_info` | `health` every 60 s. |
| Restart | A restart button | `restart`. |
| Safe mode | `safe_mode` | Safe mode (below). |
| Web server, API, OTA, captive portal | ESPHome's components | The link, OTA over the link, and the setup page. |

### Must-haves ESPHome gave for free

| Must-have | Design |
| --- | --- |
| OTA with automatic rollback | Two app slots and bootloader rollback (above). A new image is marked valid only on WebKVM's `firmware-confirm`. It restarts if none comes within 10 minutes (30 while unprovisioned), or on `firmware-reject`, so the bootloader goes back. |
| Safe mode / recovery | Three crashes in a row (panic or watchdog reset within 60 s of start-up) start the firmware in safe mode. Only Wi-Fi, the link, its log and firmware updates run, and `hello.safeMode` tells WebKVM. A clean minute clears the count. Crash loops in a new image are the rollback's job. For a sealed board that can't reach WebKVM at all: the power-cycle reset, then setup again. |
| Watchdog | The ESP-IDF task watchdog (10 s) on the main loop, the link and the press task; the interrupt watchdog. Wi-Fi down for 15 minutes restarts the device, which doesn't go to setup. |
| Factory reset | Reset to setup (above): from WebKVM, the power-cycle pattern, or on the bench. |
| Remote logs | `log` messages through the link (a RAM ring carries the lines from a disconnected spell). The reset reason in `hello`; the switch's serial log in `serial`. |
| Local debug over USB | A console on the C3's USB Serial/JTAG: ESP-IDF's log plus `status`, `mem`, `lines`, `log debug`, `reset-setup` and `restart`. **Bench only.** The XIAO's 5 V pad is its USB VBUS with no diode, so USB-C must never be plugged in while the XIAO is powered from the switch. On the carrier board, pull the LINK shunt and unplug the switch harness first. |

### Storage and image size

- **NVS namespace `webkvm`:** `wifi_ssid`, `wifi_pass`, `link_host`, `device_id`, `credential`, `boot_count`
  (the reset pattern) and `crash_count` (safe mode).
- **ESPHome's own NVS data is left alone,** so a rollback to ESPHome still finds its settings.
- **The partition table is the ESPHome builds'** (checked on all three nodes):
  - `otadata`, `phy_init`;
  - two app slots of `0x1C0000` (1.75 MiB);
  - `nvs` of `0x70000`;
  - the table at `0x8000`.
- **The release image must fit in 1.75 MiB.** The release profile uses `opt-level = "s"`, LTO, one codegen unit
  and `panic = "abort"`. Measure the first build (open question 10).

## Migration of the three XIAOs

The ESPHome builds already have bootloader rollback and the same two slots. So the Rust image can go on through
ESPHome's own OTA: `esphome upload --file <image> --device <host>` takes a prebuilt image (checked on ESPHome
2026.11.2), with the OTA password from `ESPHOME_OTA_PASSWORD`.
- **The first Rust boot is on trial.** WebKVM confirms it once setup is done. If it doesn't get there, it restarts
  and the bootloader goes back to ESPHome, which is a safe fallback.

**Manual list, per XIAO:**
1. **Once, on a spare XIAO first.** Flash ESPHome by USB, OTA the Rust image through ESPHome, then complete setup.
   Also check:
   - that the image is marked valid;
   - that an image which never connects rolls back to ESPHome;
   - that ESPHome's bootloader, built with ESP-IDF 5.x, boots the Rust app (the main open risk).
2. **In WebKVM,** Add device with the existing switch's `switchId`, which keeps its id and history. Note the setup
   code.
3. **OTA the Rust image to the XIAO** through ESPHome from the LAN. It boots unprovisioned and hosts setup Wi-Fi.
4. **Complete setup** within 30 minutes. The switch's connection becomes `device`.
5. **Check** that presses and state work, and that `connection.firmware` shows the version.
6. **Remove the node** from the ESPHome dashboard and from Home Assistant's ESPHome integration.
7. **After the last XIAO,** remove the ESPHome driver's credentials from WebKVM's configuration.

## Alternatives considered

### Transports, each with setup-time device configuration

| | MQTT through a broker | **Device dials WebKVM (WSS)** | WebKVM dials the device (HTTP Digest) |
| --- | --- | --- | --- |
| LAN | Yes | Yes | Yes |
| VPN | The XIAO can't run Tailscale: the broker must be on the LAN or public | The device dials out to a public host | Only where WebKVM's network reaches the device |
| Internet | The broker must be exposed: raw 8883 can't go through the Cloudflare HTTP tunnel, so MQTT over WSS through it, or a port forward | Through the existing tunnel, one path | No: inbound to each device |
| Custom firmware on ESPHome | Small: the `mqtt` component exists, and ESPHome 2026.11.2's `MQTTClientComponent` has setters (`set_broker_address`, `set_username`, `set_password`, `set_client_id`, `set_ca_certificate`, …) a custom component could fill at setup time | Large: ESPHome has no WebSocket client component (only `sendspin` uses `esp_websocket_client` inside) | Little for the transport; per-device passwords at setup time need custom work |
| Availability | Last will and birth messages through the broker | The socket, ping and pong | Polling, or the device's event stream |
| Per-device credentials | The broker's users and ACLs (Mosquitto dynamic security): a second identity store to keep in sync with WebKVM | WebKVM issues, hashes and revokes: one store | Digest needs the password in clear on WebKVM's side, for every device |
| Debugging | `mosquitto_sub`, MQTT Explorer | `websocat`, the logs, the golden fixtures | `curl --digest`, ESPHome's web UI |
| Home Assistant | MQTT discovery would be natural, but is moot: Home Assistant goes through WebKVM's API | Through WebKVM's API | Through WebKVM's API |
| New moving parts | A broker: its exposure, users, persistence; MQTTnet's Native AOT support unverified | None | None, but LAN only |

**Skip MQTT? Yes.**
- With all integrations behind WebKVM's API, MQTT's strengths are unused: fan-out to many consumers and Home
  Assistant discovery.
- Its costs stay: a broker to run and expose, and a second credential store.
- The direct WebSocket uses infrastructure that already exists: Traefik on the LAN today. A path-scoped
  Cloudflare Tunnel host can carry it later, when internet access comes.

**What the MQTT design looked like, for the record:**
- Mosquitto with the dynamic security plugin: a user and ACL per device, created at adoption, topics under
  `webkvm/<deviceId>/…`.
- A last will for availability.
- MQTT over WSS through the tunnel for reach.
- MQTTnet in the service.

### REST + SSE for the device

- **The shape:** the device as another HTTPS client, with POSTs for state and logs and an SSE stream for
  commands. It would have reused the existing toolchain.
- **Rejected by the owner** for one socket.
- **The `openapi3` gap doesn't matter for the device:** that emitter writes an SSE response without its event
  schema (`streams-not-supported`: item schemas need OpenAPI 3.2), but the device contract emits JSON Schema, not
  OpenAPI.

### Others

| Alternative | Why not |
| --- | --- |
| Keep ESPHome with a custom WebSocket component | All the protocol work in C++ inside ESPHome's component model, with no shared types with the contract. |
| no_std `esp-hal` + embassy | See [Stack](#stack-std-with-esp-idf-svc). |
| QR provisioning in the first build | Moved to the Vision: the plain form comes first. |
| A front-panel reset pattern via `JP1` | See [Reset to setup](#reset-to-setup). |
| A random confirmation code | Doesn't stop a man in the middle (above). |
| Flash or NVS encryption | One-way eFuses with a risk of bricking a sealed board. Revocation covers a stolen board. Not in the first build. |

## Open questions (with recommendations)

1. **The STANDARDS exception for `/device/link`** (hand-mapped, its own auth). Recommend: approve, and write it into
   `docs/STANDARDS.md` with the build.
2. **The emitter change in Olve.Utilities** (`@emitTypes`, `Root`; release 0.64.0). Recommend: approve. The device
   side waits for it.
3. **The LAN link host** (decided: LAN only for now). A LAN name in public DNS pointing at the node's LAN
   address, with a Let's Encrypt certificate and only `/device/link` routed. Check three things before building:
   - that the home router passes the answer (no DNS rebind protection dropping it). If it drops it, allow the
     domain in the router, or have the firmware use a public resolver for the link host;
   - that the node's LAN address is fixed;
   - that a socket through Traefik outlives the `websecure` entry point's 600 s `readTimeout`. Run it for an
     hour; if it is cut, a dedicated entry point without the timeout fixes it.
4. **Phones on the setup network:** answer captive-portal probes, as ESPHome does. Recommend: a short spike with
   one Android (mobile data on) and one iOS phone before building the page.
5. **Setup network password:** WPA3-SAE with a documented password, WPA2 fallback. Recommend: yes. Check SoftAP
   SAE on the C3 in the same spike.
6. **Physical reset:** five power-ups in a row, each under 5 s with at least 2 s off. Recommend: yes, plus the
   bench-only BOOT and console triggers. On the bench, check that each short power-up reports `POWERON`, not
   `BROWNOUT`, and how long `VBUS` takes to drain. The KVMs' `JP1` `VBUS` behaviour is known. The USB 3.0
   switch's power arrangement is not measured yet, so check the pattern there too before relying on it.
7. **Firmware updates:** offered by the owner (`POST …/device/update`), or automatic after a deploy? Recommend:
   manual first; automatic later, one device at a time.
8. **Firmware in `firmware/` of the WebKVM repo, versioned with WebKVM, built by the pipeline** with the
   `espressif/idf-rust` image. Recommend: yes.
9. **The breaking change `address` → `connection.address`.** Recommend: take it now, before the first deploy.
10. **Image size and bootloader compatibility:** measure the first build against 1.75 MiB, and prove on a spare
    XIAO that ESPHome's bootloader runs the Rust app. Recommend: both before touching a sealed board.
11. **The serial log in WebKVM:** the service's logs only in the first build, with an API to read it later.
    Recommend: yes.
12. **One replica:** the hub is in memory. Recommend: stay single-replica, as today.
13. **The trust model (falls away for now).**
    - The question was whether a third-party TLS terminator (the Cloudflare edge) is trusted with the device's
      bearer credential and with sending `firmware` or `reset`.
    - With the link LAN-only, TLS ends at the cluster's own Traefik, so the question doesn't arise. The spec
      draft's bearer credential at the upgrade stands.
    - It comes back with internet access (roadmap). The choice then is between trusting the edge, and proof of
      possession at the upgrade (an HMAC after a 401 challenge) plus HMACs on `firmware` and `reset`.

## Sources

- esp-idf-svc WebSocket client: https://docs.rs/esp-idf-svc/latest/esp_idf_svc/ws/client/
- Rust's ESP-IDF targets: https://doc.rust-lang.org/rustc/platform-support/esp-idf.html
- ESP-IDF OTA and app rollback (ESP32-C3): https://docs.espressif.com/projects/esp-idf/en/stable/esp32c3/api-reference/system/ota.html
- ESP-IDF certificate bundle: https://docs.espressif.com/projects/esp-idf/en/stable/esp32c3/api-reference/protocols/esp_crt_bundle.html
- ESP-IDF random numbers: https://docs.espressif.com/projects/esp-idf/en/stable/esp32c3/api-reference/system/random.html
- ASP.NET Core 9 release notes (WebSocket keep-alive timeout): https://learn.microsoft.com/aspnet/core/release-notes/aspnetcore-9.0
- ASP.NET Core WebSockets: https://learn.microsoft.com/aspnet/core/fundamentals/websockets
- typify: https://github.com/oxidecomputer/typify
- TypeSpec JSON Schema emitter: https://typespec.io/docs/emitters/json-schema/reference/
- Cloudflare WebSockets: https://developers.cloudflare.com/network/websockets/
- OAuth 2.0 Device Authorization Grant: https://www.rfc-editor.org/rfc/rfc8628
- HKDF: https://www.rfc-editor.org/rfc/rfc5869
