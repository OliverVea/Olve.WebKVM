# Olve.WebKVM — Roadmap

> What is being built next, stated or agreed by the owner.

## Tracker

| Milestone | Feature | Status | Shipped in |
| --- | --- | --- | --- |
| Switches | Switches as runtime configuration (create, replace, remove through the API; persisted) | Built, not deployed | — |
| Switches | `unavailable` next to `unknown` | Built, not deployed | — |
| Switches | Each input's source and the output's monitor, read from the serial log (the API has both; the UI shows an input with no source) | Built, not deployed | — |
| Switches | Signal check: the live HDMI signal per input and output from the serial log, an optional expected signal per machine and switch, and a warning when they differ ([signal-check.md](signal-check.md)) | Built | — |
| Control panel | The web UI: switches, machines ("Switch all here"), presets, input labels and the live switch log, light and dark; Settings and Add device | Built, not deployed | — |
| CLI | `wkvm`: every API operation as a command, installed from the instance, with Gherkin scenarios ([cli.md](cli.md)) | Built | — |
| Deploy | WebKVM through Olve.Pipelines (public repo, chart storage volume, secrets) | Planned | — |
| Devices | Own XIAO firmware (Rust) on a device link (one TLS WebSocket, LAN only for now), setup with a code each way, OTA with rollback ([device-link.md](device-link.md)) | Design approved; the service side built, not deployed; the firmware next | — |
| Devices | Internet and VPN access to the device link: devices away from the home LAN (a path-scoped public host; the edge trust question returns) | Planned, after the LAN link | — |
| Devices | C# types for contracts without operations: `@Olve.CSharp.emitTypes` in Olve.Utilities | Built | Olve.Utilities 0.64.0 |

## Vision

Not planned yet; kept so the design leaves room for it.

- **QR provisioning.** WebKVM's Add device page shows a QR code that fills in the device's setup page, all but
  the home Wi-Fi password, which is still typed once on the device and never reaches WebKVM. Phones' camera apps
  and the setup network's missing internet need working out first ([device-link.md](device-link.md)).
- **Automatic machine recognition.** WebKVM tells which machine sits on each input by itself, from what the switch
  shows, never from software on the machines. (Wording to confirm: the earlier entry wasn't found.)
- **Cabling and signal diagnostics from the serial log.** The KC-KVM842's controller logs HDMI events while it
  runs, not only at boot (seen 2026-12-08): a monitor on the output (`PlugTxHpdAntiDither`, `PlugTxEdid`, then the
  EDID read with its modes), a source locking on an input (`PortN:Lock`, `RxReceiving`) and video going out
  (`PlugTxTransmitVideo`). `PortN` is input 4 − N; `Port4` is the output. WebKVM could turn these into plain
  warnings: no monitor on the output; nothing on input N; a source on input N but no signal (asleep). Swapped HDMI
  in and out cables would show at once: at the bench, the log had no output events at all until the monitor went
  into HDMI OUT. The device link already carries the serial log (`serial`), so this is parsing in the service. It
  feeds automatic machine recognition (above): which inputs have a machine on them, and whether it is awake.
  Reading the sources and the monitor is built (tracker); the warnings are not.
- **Continuous delivery to every XIAO.** Every pipeline run builds the XIAO firmware, ships it in the service
  image ([device-link.md](device-link.md#webkvm-service-side), "Firmware image"), and the deployed service rolls it
  out over the air to every linked XIAO by itself, through the existing update over the link with its rollback and
  safe mode ([Firmware updates over the link](device-link.md#firmware-updates-over-the-link)). Beta's XIAOs get a
  new image first; prod's get it only after the beta tests pass, as the service itself does.
- **No unknown signal after a restart.** The KVM logs its signal only when a link changes, so after the service
  or the XIAO restarts the signal is unknown until the next change. Candidate ways, none chosen:
  - an optional PC-side helper reports its own signal (Windows and the AMD driver: colour format, depth, HDR,
    range) to WebKVM; optional only, as nothing may depend on software on the machines;
  - the XIAO asks the KVM to re-print its state, which needs a command path into the KVM that doesn't exist today;
  - the XIAO caches the last known signal across restarts, marked as stale;
  - a future carrier reads the HDMI link's status directly.
