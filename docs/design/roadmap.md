# Olve.WebKVM — Roadmap

> What is being built next, stated or agreed by the owner.

## Tracker

| Milestone | Feature | Status | Shipped in |
| --- | --- | --- | --- |
| Switches | Switches as runtime configuration (create, replace, remove through the API; persisted) | Built, not deployed | — |
| Switches | `unavailable` next to `unknown` | Built, not deployed | — |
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
