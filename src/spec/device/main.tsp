// The device contract: what a XIAO running WebKVM's own firmware and the service say to each other.
// Separate from the public API: its own namespace and compile (src/spec/device/tspconfig.yaml), JSON Schema out
// (artifacts/device/device-link.json) for the firmware's Rust types and C# records (artifacts/device-generated/)
// for the service, its own route and device credentials. It shares only Shared.KvmInput and Shared.KvmPower with
// the public contract. Design: docs/design/device-link.md.
import "@typespec/json-schema";
import "@olivervea/typespec-csharp";
import "../shared/kvm.tsp";

using JsonSchema;

/**
 * One WebSocket per device, opened by the device: `GET /device/link` upgraded with the subprotocol
 * `webkvm-device.1`, which names this contract's version. The upgrade carries the device's credential,
 * `Authorization: Device <credential>` (the 32 bytes the device got in `credential`, as base64url without
 * padding), or while it is being set up the one-time setup code, `Authorization: Setup <setup code>` (as the owner
 * typed it, `XXXX-XXXX`; the service ignores case and the dash). Without either, or with one the service doesn't
 * accept, the upgrade answers 401 and no socket opens.
 *
 * Golden examples of every message, and the setup key exchange worked through with fixed values, are in
 * `src/spec/device/examples/`.
 *
 * Every text frame is one JSON message: a `DeviceMessage` from the device, a `ServiceMessage` from the service,
 * told apart by `type`. Each side numbers the messages it sends 1, 2, 3 … per connection (`id`); an answer names
 * the message it answers (`replyTo`). Binary frames carry only firmware, after a `firmware` offer the device
 * accepted: a 4-byte big-endian offset, then the bytes at that offset.
 *
 * Liveness is the WebSocket's own ping and pong, from both sides: each pings every 20 s and gives up on a pong
 * that hasn't come within 10 s, closing the socket. The service shows the device's switch `unavailable` while no
 * socket of it is open. The device reconnects after 1 s, doubling to at most 60 s, plus up to 20 % jitter.
 *
 * Close codes beyond the standard ones: `CloseCode`.
 */
@jsonSchema
@Olve.CSharp.emitTypes
namespace DeviceLink;

// The shared types become schemas of their own here (one Rust type each), without the public compile knowing.
@@jsonSchema(Shared.KvmInput);
@@jsonSchema(Shared.KvmPower);

/** A message's number: 1, 2, 3 … per connection, counted separately by each side. */
scalar MessageId extends uint32;

/** The device's random number for this boot, 4 hex digits: a new one means the XIAO restarted. */
@pattern("^[0-9a-f]{4}$")
scalar BootId extends string;

/** Base64url without padding. */
@pattern("^[A-Za-z0-9_-]+$")
scalar Base64Url extends string;

/** Codes the service closes a socket with, besides the standard ones (1000, 1001 when it stops, …). */
enum CloseCode {
  /** The credential or setup code is unknown, revoked or expired: the device stops using it. */
  credentialRefused: 4001,

  /** The service doesn't speak this version of the contract. */
  protocolUnsupported: 4002,

  /**
   * The setup was cancelled in WebKVM, its confirmation code was typed wrong too often, or a second socket used
   * the same setup code (both sockets are closed: the code may have leaked).
   */
  setupCancelled: 4003,

  /** A newer socket of the same device replaced this one. */
  replaced: 4004,
}

/** Why the XIAO last started, as ESP-IDF reports it. */
enum ResetReason {
  powerOn,
  brownout,
  software,
  watchdog,
  panic,
  other,
}

/** Which of the two app slots the firmware runs from, and whether it is still on trial after an update. */
model OtaSlot {
  slot: "ota_0" | "ota_1";

  /**
   * True while a new image is on trial: from its first boot until the service confirms it (`firmware-confirm`).
   * Firmware from before `firmware-confirm` marks itself valid at `welcome` instead.
   */
  pendingVerify: boolean;
}

// ---- device → service ------------------------------------------------------------------------------------

/** First message on every socket. */
model Hello {
  type: "hello";
  id: MessageId;

  /** The contract version the device speaks; the same as the subprotocol's. */
  protocol: int32;

  /** The firmware's version, the WebKVM version it was built with. */
  firmware: string;

  chip: "esp32c3";
  bootId: BootId;
  resetReason: ResetReason;
  uptimeSeconds: uint32;
  ota: OtaSlot;

  /**
   * True when the device started in safe mode, having crashed soon after starting 3 times in a row: only the
   * link, its own log and firmware updates run; no presses, state or serial log.
   */
  safeMode: boolean;
}

/**
 * The switch's state from its status lines (JP1), sent after `hello` and on every change. The device isn't told
 * whether its switch has JP1 wired, so it always sends this; unwired lines float, and the service ignores `state`
 * from a switch whose `readsState` is false.
 */
model StateReport {
  type: "state";
  id: MessageId;
  power: Shared.KvmPower;

  /** The input while `on`; null otherwise. */
  input: Shared.KvmInput | null;
}

/** The device released the button line of a `press`: the press is done on its side. */
model Pressed {
  type: "pressed";
  id: MessageId;
  replyTo: MessageId;
  input: Shared.KvmInput;
}

/** The answer to a message that needs one and has no answer of its own. */
model Ack {
  type: "ack";
  id: MessageId;
  replyTo: MessageId;

  /** False when the device refused it; `reason` says why. */
  ok: boolean;

  reason?: string;
}

/** One line of the switch's serial log, as the device cut it. */
model SerialLine {
  /** 1, 2, 3 … per boot: a gap means lines were lost. */
  seq: uint32;

  /**
   * Printable ASCII; any other byte as `\xNN` (upper-case hex), CR and NUL dropped. The device cuts a line once it
   * reaches 200 characters, so an escape at the end can make it 203.
   */
  @maxLength(800)
  text: string;
}

/** Lines of the switch's serial log (its controller's debug output), a batch at a time. */
model SerialLines {
  type: "serial";
  id: MessageId;
  bootId: BootId;
  lines: SerialLine[];

  /** True when the lines are a replay of the device's last 50, answering `replay-serial`. */
  replay: boolean;
}

enum LogLevel {
  error,
  warn,
  info,
  debug,
}

model LogLine {
  uptimeSeconds: uint32;
  level: LogLevel;
  tag: string;
  text: string;
}

/** The device's own log lines, a batch at a time; the service writes them to its logs. */
model DeviceLog {
  type: "log";
  id: MessageId;
  lines: LogLine[];
}

/** Sent every 60 s. */
model Health {
  type: "health";
  id: MessageId;

  /** Wi-Fi signal, dBm. */
  rssi: int32;

  freeHeapBytes: uint32;

  /** The lowest free heap since boot. Firmware from before it leaves it out. */
  minFreeHeapBytes?: uint32;

  chipTemperatureCelsius: float32;
  uptimeSeconds: uint32;
}

enum FirmwarePhase {
  receiving,
  verifying,
  rebooting,
  failed,
}

/** Progress of a `firmware` offer, at least every 64 KiB received. */
model FirmwareProgress {
  type: "firmware-progress";
  id: MessageId;
  replyTo: MessageId;
  phase: FirmwarePhase;
  receivedBytes: uint32;
  reason?: string;
}

/** Hex. */
@pattern("^[0-9a-f]{64}$")
scalar Sha256Hex extends string;

/**
 * What the device runs: sent on every device socket right after `welcome`, and again once it has taken a
 * `firmware-confirm`. Each hash covers an image as it lies in flash, from its header to the end of its appended
 * SHA-256, which are the bytes of its image file: `appSha256` is the `sha256` of the `firmware` offer that installed
 * the running image, and `bootloaderSha256` the SHA-256 of the `bootloader.bin` that was flashed. A hash is null when
 * the device can't read that image as an ESP image. Firmware from before it never sends it.
 */
model FirmwareStatus {
  type: "firmware-status";
  id: MessageId;

  /** The running app image. */
  appSha256: Sha256Hex | null;

  /** The second-stage bootloader at flash offset 0, which carries out rollbacks. */
  bootloaderSha256: Sha256Hex | null;

  /** Whether the running image is on trial now (`OtaSlot.pendingVerify`). */
  pendingVerify: boolean;

  /**
   * While on trial: the seconds left before the device stops waiting for `firmware-confirm`, marks the image invalid
   * and restarts into the previous one. Null otherwise.
   */
  trialSecondsLeft: uint32 | null;
}

/** Setup only: the device's half of the key exchange, answering `setup-commit`. */
model SetupKey {
  type: "setup-key";
  id: MessageId;
  replyTo: MessageId;

  /** An ephemeral P-256 public key, uncompressed (65 bytes). */
  publicKey: Base64Url;

  /** 16 random bytes. */
  nonce: Base64Url;
}

/**
 * Every message the device sends, told apart by `type`: each variant's name is its `type`. `@oneOf` gives the
 * JSON Schema `oneOf`; `@discriminated` names `type` as the discriminator for the C# emitter (a polymorphic
 * record), and leaves the JSON Schema as it is.
 */
@oneOf
@discriminated(#{ envelope: "none", discriminatorPropertyName: "type" })
union DeviceMessage {
  hello: Hello,
  state: StateReport,
  pressed: Pressed,
  ack: Ack,
  serial: SerialLines,
  log: DeviceLog,
  health: Health,
  `firmware-progress`: FirmwareProgress,
  `firmware-status`: FirmwareStatus,
  `setup-key`: SetupKey,
}

// ---- service → device ------------------------------------------------------------------------------------

/** The answer to `hello`. */
model Welcome {
  type: "welcome";
  id: MessageId;
  replyTo: MessageId;
  protocol: int32;

  /** True on a setup socket (opened with a setup code): the setup messages follow. */
  setup: boolean;
}

/** Press the button of an input: pull its line low for 150 ms. The device answers `pressed` once released. */
model Press {
  type: "press";
  id: MessageId;
  input: Shared.KvmInput;
}

/** Send the last 50 serial lines again, marked as a replay. */
model ReplaySerial {
  type: "replay-serial";
  id: MessageId;
}

/**
 * New firmware. The device answers `ack`; once ok, binary frames bring the image in order, and the device
 * reports `firmware-progress`. It writes the image to its other app slot, checks the size and SHA-256, and boots it
 * on trial. The image stays on trial until the service sends `firmware-confirm`. `firmware-reject`, a crash, a
 * watchdog reset, any restart, or 10 minutes without a confirm (30 while unprovisioned) send the device back to the
 * old image. The device refuses an offer of the version it runs, and any offer while its own image is on trial.
 */
model FirmwareOffer {
  type: "firmware";
  id: MessageId;
  version: string;
  sizeBytes: uint32;

  /** Hex. */
  @pattern("^[0-9a-f]{64}$")
  sha256: string;
}

/** Forget the Wi-Fi, the service's address and the credential, and start over as an unprovisioned XIAO. */
model ResetToSetup {
  type: "reset";
  id: MessageId;
}

model Restart {
  type: "restart";
  id: MessageId;
}

/**
 * Keep the image on trial: the device marks it valid, so the bootloader no longer goes back to the old one. It
 * answers `ack`, then sends `firmware-status`. `ack` with `ok: false` when its image isn't on trial.
 */
model FirmwareConfirm {
  type: "firmware-confirm";
  id: MessageId;
}

/**
 * Drop the image on trial: the device answers `ack`, marks the image invalid and restarts into the old one. `ack`
 * with `ok: false` when its image isn't on trial.
 */
model FirmwareReject {
  type: "firmware-reject";
  id: MessageId;
}

/**
 * Setup only, right after `welcome`: a commitment to the service's half of the key exchange, so it can't pick
 * them after seeing the device's: SHA-256 of its public key (65 bytes) followed by its nonce (16 bytes).
 */
model SetupCommit {
  type: "setup-commit";
  id: MessageId;
  commitment: Base64Url;
}

/**
 * Setup only, answering `setup-key`: the service's public key and nonce. The device checks them against the
 * `setup-commit` and closes the socket if they don't match. Both sides now derive, from the device's key `Pd` and
 * nonce `Nd` and the service's `Ps` and `Ns` (raw bytes):
 *
 * - the 6-digit confirmation code: the first 4 bytes of SHA-256(`webkvm-setup-v1` ‖ Pd ‖ Ps ‖ Nd ‖ Ns) as a
 *   big-endian unsigned number, mod 1 000 000, written with leading zeros; the device shows it on its setup page
 *   and the owner types it into WebKVM;
 * - the sealing key for `credential`: HKDF-SHA256 with the P-256 ECDH shared secret (its x-coordinate, 32 bytes)
 *   as input, Nd ‖ Ns as salt and `webkvm-credential-v1` as info, 32 bytes long.
 */
model SetupReveal {
  type: "setup-reveal";
  id: MessageId;
  replyTo: MessageId;

  /** An ephemeral P-256 public key, uncompressed (65 bytes). */
  publicKey: Base64Url;

  /** 16 random bytes. */
  nonce: Base64Url;
}

/**
 * Setup only: the owner typed the right code. The device's credential, sealed with the key both sides derived
 * from the exchange (AES-256-GCM, with `deviceId` as associated data), so only this device can read it and
 * `deviceId` can't be swapped. The device stores it with `deviceId`, answers `ack`, and uses it from its next
 * socket on; this socket carries on as the device's.
 */
model Credential {
  type: "credential";
  id: MessageId;
  deviceId: string;

  /**
   * A 12-byte nonce, then the AES-256-GCM ciphertext of the 32-byte credential under the sealing key, with
   * `deviceId` (UTF-8) as associated data, then the 16-byte tag.
   */
  sealed: Base64Url;
}

/** Every message the service sends, told apart by `type` as `DeviceMessage` is. */
@oneOf
@discriminated(#{ envelope: "none", discriminatorPropertyName: "type" })
union ServiceMessage {
  welcome: Welcome,
  press: Press,
  `replay-serial`: ReplaySerial,
  firmware: FirmwareOffer,
  reset: ResetToSetup,
  restart: Restart,
  `firmware-confirm`: FirmwareConfirm,
  `firmware-reject`: FirmwareReject,
  `setup-commit`: SetupCommit,
  `setup-reveal`: SetupReveal,
  credential: Credential,
}
