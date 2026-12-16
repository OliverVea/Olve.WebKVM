# WebKVM firmware

WebKVM's own firmware for the Seeed XIAO ESP32-C3 inside a KCEVE switch. It replaces the ESPHome builds and talks
to WebKVM over the device link. Design: [docs/design/device-link.md](../docs/design/device-link.md), "Firmware
(Rust)".

| Crate | What |
| --- | --- |
| `protocol/` | The device contract's types, generated from its JSON Schema by typify. Also the firmware logic that doesn't need the chip, tested on the build machine: the setup crypto, the `JP1` decoder, the serial line cutter, the reconnect backoff, the setup network's DNS, the reset-pattern and crash counters, the link session and the firmware receiver. |
| `xiao/` | The ESP-IDF binary (std, `esp-idf-svc`). It depends on `protocol` by path. |

They are two crates, not a workspace, so each keeps its own target.

## Status

- **Built, not yet run on a chip.** Everything in `xiao/` compiles to an image that fits the app slot.
- **Tested on the build machine:**
  - the `protocol` crate's unit tests;
  - the contract's golden examples, round-tripped, with the setup run through as one conversation;
  - the `JP1` decoder replayed against two bench logs from 2026-12-08 (`protocol/tests/bench/`).
- **Still to check on the bench:**
  - Wi-Fi;
  - the setup page and its captive portal on phones;
  - TLS to the link host;
  - OTA and rollback;
  - the switch's lines;
  - P-256 timing.

  See [First flash on a spare XIAO](#first-flash-on-a-spare-xiao).

## What the firmware does

| Part | Where | Behaviour |
| --- | --- | --- |
| Boot | `xiao/src/main.rs` | Reads the reset reason and the OTA slot. Counts short power-ups for the reset pattern and crashes for safe mode (`protocol::boot`). Starts the switch's lines unless in safe mode, then Wi-Fi, then setup or the link. |
| Setup | `wifi.rs`, `portal.rs`, `setup.html` | While unprovisioned, runs the setup network `WebKVM-setup-XXXX` (WPA3-SAE, password `webkvm-setup`, the MAC's last 2 bytes) at 192.168.4.1, next to an idle station. The plain form takes the network (from a scan), its password, the link host and the setup code. A DNS server sends every name to the page, and every other HTTP path redirects there. The device joins the network with the setup network still up, then opens the link with `Setup <code>`. It shows the confirmation code, stores the credential, and says "done". The setup network goes down a minute after "done", or 30 minutes after boot if no setup is under way. |
| Link | `link.rs`, `ws.rs`, `tls_lock.rs` | `wss://<host>/device/link` with subprotocol `webkvm-device.1`, `Authorization: Device …` and ESP-IDF's CA bundle. Each socket gets a new `protocol::link::Session` (hello, welcome, ids and acks). The client pings every 20 s and drops after 10 s without a pong. Reconnects back off from 1 s to 60 s with jitter. A refused credential (401 or 4001), 4002 and 4004 go to the slowest backoff. `esp_websocket_client` is used directly, because `EspWebSocketClient` reports neither the close codes nor a refused upgrade's status. The client reads in its own task while the link thread sends, so every TLS read and write takes one lock (`tls_lock.rs`, esp-tls's calls wrapped at link time), and renegotiation is off: with mbedTLS's dynamic buffers a write during a read used to panic. |
| Presses | `hw.rs`, `protocol/src/press.rs` | K1–K4 on GPIO3–6. The press map says which line selects each input: `4321` by default, because the KCEVE KVM's K1–K4 select inputs 4, 3, 2, 1. A switch wired in another order gets its own with `lines` on the console, kept in NVS through a reset to setup. Each line is open-drain, set released before its output is enabled, and pulled low for 150 ms. One press at a time, with a queue of 4, each answered with `pressed` once released. |
| `JP1` | `hw.rs`, `protocol/src/jp1.rs` | `GPIO1` → GPIO7, `GPIO2` → GPIO10, `SW` → GPIO20: inputs without pulls, sampled every 10 ms. The decoder is the ESPHome lambda, plus an early input: a switch shows about 80 ms into the 1.0 s strobe, where ESPHome waits for its end (about 1.4 s on kvm-poc). A switch to input 1 needs the serial log's `Routing Change` to agree, since `00` is also the KVM going off. Sends `state` on adoption and on each change. |
| Serial log | `hw.rs`, `protocol/src/serial.rs` | UART1 RX on GPIO8 at 115200 with a 4 KB buffer. Lines are cut as ESPHome cut them and numbered per boot. Batches of up to 20 lines go every 250 ms. Up to 200 lines not yet sent, and 16 KiB in all, carry lines across a disconnect: enough for the KVM's boot burst of EDID dumps. The last 50, sent or not, serve `replay-serial`. |
| Logs, health | `logger.rs`, `link.rs` | The firmware's log goes to the USB console and to a RAM ring of up to 100 lines and 6 KiB, each line cut at 240 bytes. The ring sends up to 20 lines a second as `log`, including lines from while the link was down. `health` (signal, heap, chip temperature, uptime) goes every 60 s. |
| OTA | `ota.rs`, `protocol/src/ota.rs` | `firmware` is checked against the running version, the slot size, a press in progress and a running update. Binary frames are written in the WebSocket task, so a slow flash write holds back the socket, not RAM. Progress goes every 16 KiB. The SHA-256 is checked, then ESP-IDF's image checks, then the device sets the boot slot, reports `rebooting` and restarts. The new image boots on trial and is marked valid on `firmware-confirm`; `firmware-reject`, a restart, or 10 minutes without a confirm (30 while unprovisioned) roll it back. A device on trial refuses offers. `firmware-status` reports the SHA-256 of the running app and of the bootloader, read from flash over each image's own length (`protocol/src/image.rs`), and the trial's seconds left. |
| Safe mode | `main.rs`, `protocol/src/boot.rs` | Three crashes in a row (panic or watchdog, each within 60 s of start-up) start safe mode. Only Wi-Fi, the link, logs, health and firmware updates run. The switch's pins stay high-Z, and presses and replay are refused. A clean minute clears the count. |
| Watchdogs | `sdkconfig.defaults`, `sys.rs` | The task watchdog (10 s, panicking) watches the main loop, the link and the press task. The interrupt watchdog is on. Wi-Fi down for 15 minutes on a set-up device restarts it. |
| Reset to setup | `main.rs`, `link.rs`, `console.rs` | Triggered by `reset` from WebKVM, five short power-ups in a row, BOOT held 10 s, or `reset-setup` on the console. It wipes the Wi-Fi, link host, device id and credential (credential first), then restarts. |
| Console | `console.rs` | The XIAO's USB Serial/JTAG: ESP-IDF's log plus `status`, `mem` (the heap, and each task's stack headroom), `lines` (the press map), `log debug` (adds every raw `JP1` change and every `Routing Change` line, stamped in ms), `log info`, `reset-setup`, `restart` and `help`. The log notes the heap at each stage (boot, setup network or station, Wi-Fi up, adopted), each further 8 KB its low-water mark falls, and any failed allocation. |

**Flash storage:**
- NVS namespace `webkvm`:
  - `wifi_ssid`, `wifi_pass`, `link_host`, `device_id`, `credential`;
  - `boot_count` (the reset pattern);
  - `crash_count` and `crash_armed` (safe mode).
- Wi-Fi keeps nothing of its own in flash.
- ESPHome's namespaces are left alone.

## Toolchain

The `xiao` build needs Linux or macOS. These are the user-local steps used on the build machine:
1. **Rust:**
   - `rustup`. `rust-toolchain.toml` pins `nightly-2026-10-19` with `rust-src` and `rustfmt`; the first `cargo`
     call installs it. `esp-idf-sys` formats its bindings with `rustfmt`.
   - `cargo install ldproxy`, the linker wrapper.
   - `cargo install espflash`, for flashing and monitoring on the bench only.
2. **For ESP-IDF:** Python 3 with `venv`, git, CMake and Ninja.
   - The first `cargo build` in `xiao/` downloads ESP-IDF v5.5.6 (the ESPHome builds' version) and its RISC-V GCC
     into `xiao/.embuild` (about 5.5 GB).
   - **If `python3 -m venv` fails for want of `ensurepip`** (Debian and Ubuntu without `python3-venv`), make the
     venv ESP-IDF expects yourself, then build again:

     ```sh
     python3 -m venv --without-pip xiao/.embuild/espressif/python_env/idf5.5_py3.12_env
     curl -sS https://bootstrap.pypa.io/get-pip.py | xiao/.embuild/espressif/python_env/idf5.5_py3.12_env/bin/python
     ```
3. **The pipeline** builds on Espressif's `espressif/idf` v5.5.6 image, pinned by digest, which brings ESP-IDF: the
   build then uses it (`ESP_IDF_TOOLS_INSTALL_DIR=fromenv`) instead of downloading its own (CONTRIBUTING.md,
   "Firmware").

## Build and test

The contract's JSON Schema must be compiled first. `protocol/build.rs` reads `artifacts/device/device-link.json`,
or the file `WEBKVM_DEVICE_SCHEMA` names:

```sh
cd src/spec && bun install && bun run compile:device
```

**Host tests:**

```sh
cd firmware/protocol && cargo test
```

**Firmware:** `tools/firmware-build.sh <out-dir>` builds the release ELF, then makes `firmware.bin` and
`firmware.json` from it, and the `-next` twin in `next/`, as WebKVM ships them:

```sh
tools/firmware-build.sh /tmp/firmware
```

- **The version** is `tools/firmware-version.sh`'s (the crate's version plus a hash of the firmware's inputs), or
  `WEBKVM_VERSION` when set. It isn't compiled in: `tools/firmware-image.py` writes it into the ESP-IDF app header
  of each image, and the firmware reports the header's version. So one ELF gives images that differ only in their
  version, and the same inputs give the same bytes (the header has no build date).
- **The image** is made with ESP-IDF's own `elf2image` flags: the ESPHome builds' flash settings and chip
  revisions (`tools/firmware-image.py`).
- **The size is checked:** the script fails when the image is bigger than an app slot.

### Emulated OTA tests

`tools/firmware-emu.py` runs an image on [esp-emu](https://github.com/espressif/esp-emulator) (v1.5.0) against a
WebKVM. It sets a device up from the host (the device's half of the key exchange), writes the credential into the
emulated flash's NVS (the emulator can't join the setup network, which is WPA3-only), boots the old image and has
WebKVM update it to the one it ships. Resets stand in for power cuts: mid-download, after the boot slot is set,
during the trial and right after the confirm. After each it reads otadata back (`read-region`), checks the device
came back on the right image, and that it takes the next update. A held update's case checks the app and bootloader
hashes the device reports against the files. The `downloads` case runs 25 whole transfers in a row (`--downloads`),
each held and rejected back, and times each: reads and writes on the TLS link overlap all through a transfer, and a
race between them panicked about one transfer in five on 0.1.0+6cc5015cf1ec. A panic on the console (`Guru
Meditation`) fails the run at once, with its register dump; the downloads case counts its panics and goes on, then
fails if there was any. In the pipeline, `firmware-emu` runs the release image against beta, beside `beta-test`, and is skipped when it passed before on the same release and `-next` images, esp-emu and harness.
Locally, with a WebKVM on the bench image (below) and `Auth:Disable=true` on a free port (not 5000–5299 on the build
machine, which the pipelines' test slots use):

```sh
tools/firmware-emu.py --emu <esp-emu> --api http://127.0.0.1:5480 --link-host 10.0.2.1:5480 \
  --old /tmp/bench/next --new-dir /tmp/bench --new-version <bench version>
```

The emulator's gateway (10.0.2.1) is the host's 127.0.0.1. It doesn't cover a brownout during a flash write (a
reset is clean), real Wi-Fi, or the ESPHome bootloader the switches' XIAOs run: the emulated flash boots this build's.

### The virtual XIAO

Beta has an emulated XIAO for good: the device switch `virtual-xiao`, which `beta-device` updates on every push
before the real test XIAO. It is the same esp-emu as above, run by `src/deploy/helm/files/virtual-xiao/virtual_xiao.py`
in its own pod in `apps-beta` (the chart's `virtualXiao`, on in `values-beta.yaml` only), with its 4 MB flash on a
volume: copied there every minute and when the pod stops, so each update starts from what the last one left, A/B
slots, trial, confirm and rollback included. The first time, on an empty volume, it sets the switch up from the host
as `firmware-emu.py` does (with beta's machine token, as a switch that reads its state) on an image of
`virtualXiao.seedFirmware` from the firmware registry; if the switch is later removed from beta, it sets it up again
on the image it runs. A panic on its console is in the pod's log with its dump, and WebKVM sees the next boot's
reset reason, which `beta-device` checks.

Its pins are on a KVM twin (`kvm_twin.py`, on esp-emu's co-simulation socket and UART1 bridge): a low pulse of
50 ms to 1 s on K1–K4 (GPIO3–6) selects input 4, 3, 2 or 1; JP1 (GPIO7, GPIO10, GPIO20) then shows the input's two
bits with a 1.0 s `SW` strobe, and UART1 gets `Routing Change PortN=>TxA`. So `beta-device` presses every input
through WebKVM on every run and reads it back on JP1 and the serial log. `firmware-emu` stays beside it for what
needs the emulator's control port: the resets that stand in for power cuts.

### Bench image without TLS

**Bench only.** For a local WebKVM without a certificate (e.g. `dotnet run` on the LAN), build with
`WEBKVM_BENCH_PLAIN_WS=1`: the link then dials `ws://<host>/device/link` with no TLS, and the console warns
`BENCH IMAGE` at every boot. Give it a version of its own, so WebKVM shows what it is:

```sh
WEBKVM_BENCH_PLAIN_WS=1 WEBKVM_VERSION=0.1.0-bench-ws tools/firmware-build.sh /tmp/bench
```

The bench image also takes `crash` on the console, which panics, so three in a row test safe mode.

Never ship it: a release build leaves the variable unset and dials `wss://`. Build without it again before making a
release image, since cargo reuses the build directory.

## Size

- **The release image is 1,289,680 bytes,** 70.3% of one 1.75 MiB app slot (`0x1C0000` = 1,835,008 bytes), with
  545,328 bytes to spare. The figure is for 2026-12-08.
- **`tools/firmware-build.sh` checks the size** and fails on an image bigger than a slot.
- **Three things keep the image small:**
  - typify's pattern checks run in `protocol/src/pattern.rs`, not the `regress` engine (about 150 KB).
    `protocol/build.rs` rewrites them, and fails on a pattern that module can't check.
  - `build-std-features = ["optimize_for_size"]` drops std's backtrace symboliser.
  - mbedTLS is built as a TLS client only.
- **Without these, the first build came to 1,827,440 bytes,** 7.5 KB under the limit.

## Memory

- **The heap is about 267 KB at boot.** On the C3, IRAM comes out of the same SRAM, so code kept in IRAM costs
  heap.
- **Measured on kvm-poc (2026-12-08),** with `mem` on the console and the heap lines in the log:

  | Case | Free | Lowest since boot |
  | --- | --- | --- |
  | Setup network up | 154 KB | — |
  | Setup over `ws` (bench), through adoption | 103 KB | 64 KB |
  | Setup over `wss`, through adoption, two runs | 95 KB | 62 KB and 76 KB |
  | Set up, `wss` link up, idle | 141 KB | 122 KB |

- **What uses it:**
  - each WPA3 join on the setup network takes 40 to 80 KB for a moment, and the setup flow makes several;
  - a TLS handshake takes about 50 KB for a moment, and an open TLS link about 30 KB;
  - starting Wi-Fi and the switch's tasks takes about 75 KB, and the setup network with its page 37 KB more.
- **What keeps the margin:**
  - every stack is about twice the most its task used (`sdkconfig.defaults`, and the threads' own sizes in the code);
  - mbedTLS takes its buffers only while in use, and frees the CA and key data after the handshake;
  - Wi-Fi's code runs from flash;
  - the serial store (200 lines, 16 KiB) and the log ring (100 lines, 6 KiB) are capped in bytes.
- **Before these,** a `wss` setup fell to 948 bytes free and a handshake failed for want of heap (`-0x2700`). The
  log warns when the lowest falls under 16 KB, and names every failed allocation.

The partition table (`xiao/partitions.csv`) and the boot settings match the ESPHome builds. The flash size, mode
and frequency, the chip revisions, rollback, and the table at `0x8000` were checked against `desk-kvm`'s
`sdkconfig`. So the two OTA into each other.

## First flash on a spare XIAO

This is a bench step, and it is not done yet. Use a **spare** XIAO on the bench, not one inside a switch.
**USB-C must never be plugged into a XIAO powered from a switch.** The XIAO's 5 V pad is its USB VBUS with no
diode. On the carrier board, pull the LINK shunt (J3) and unplug the switch harness (J2) first.

1. **Flash ESPHome to the spare XIAO by USB,** as for any ESPHome node. Check that it comes up on Wi-Fi.
2. **Make a setup in WebKVM** (Add device) and note the setup code and the link host.
3. **OTA the Rust image through ESPHome:**

   ```sh
   esphome upload <node>.yaml --device <host> --file firmware/xiao/target/webkvm-xiao.bin
   ```

   ESPHome takes the OTA password from `ESPHOME_OTA_PASSWORD`. ESPHome's bootloader now boots the Rust app on
   trial. Watching the USB console during this test is fine, because the spare XIAO is powered from USB only.
4. **Check the first boot:**
   - The console shows `WebKVM firmware … on ota_1 (on trial)`, or `ota_0`.
   - The network `WebKVM-setup-XXXX` appears.
   - `status` prints the boot state.
5. **Run the setup.** Join the network with a phone (password `webkvm-setup`). The page should open by itself. If
   it doesn't, browse to `http://192.168.4.1/`. Fill in the form, then type the 6-digit code into WebKVM.
   When the device joins the home Wi-Fi, its setup network moves to the home network's channel, so the phone may
   drop off it for a moment; the page should pick up again.
   Check:
   - the page says "done";
   - the console shows `this image is marked valid`;
   - WebKVM shows the device and its firmware;
   - the setup network goes down a minute later.
6. **Check the rollback.** Flash ESPHome again, OTA the image again, and don't run the setup. It should roll back
   to ESPHome after 30 minutes. A restart during the trial rolls back at once.
7. **Check the rest:**
   - Five short power-ups (under 5 s each, 2 s off between) start setup again.
   - BOOT held 10 s does the same.
   - P-256 time at setup (the setup log's timestamps).
   - Free heap in `health`.

Once this passes, the migration of the three switches follows the design's "Migration of the three XIAOs".
