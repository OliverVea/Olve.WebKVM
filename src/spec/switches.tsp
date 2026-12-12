import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switch-requests.tsp";
import "./signals.tsp";
import "./shared/kvm.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(KvmSwitch, "Olve.WebKVM.Switches.KvmSwitch")
scalar KvmSwitchId extends Uuid;

/**
 * A switch's power state as its XIAO reports it. Observed, never stored: after the service restarts
 * every switch is `unavailable` until the service is connected to its XIAO.
 *
 * - `unavailable`: the service is not connected to the switch's XIAO: not yet since the service started or the
 *   switch was added or got a new address, or the XIAO stopped answering.
 * - `unknown`: connected to the XIAO, but no state: the switch doesn't report its state (`readsState` false),
 *   or its XIAO hasn't reported it yet.
 * - `off`: the XIAO answers, the switch has no power.
 * - `starting`: the switch just powered on and its controller is booting (about 3 s); it takes no
 *   requests yet.
 * - `on`: running; `activeInput` is the input its status lines report.
 */
enum SwitchState {
  starting,
  on,
  off,
  `unknown`,
  unavailable,
}

/**
 * What every switch has in WebKVM's runtime configuration, whichever firmware its XIAO runs. The service keeps
 * it across restarts (the snapshot store).
 */
model SwitchBasics {
  /** A unique, human-readable handle: lowercase letters, digits and dashes, e.g. `desk-kvm`. */
  @pattern("^[a-z0-9][a-z0-9-]{0,39}$")
  key: string;

  @minLength(1)
  @maxLength(60)
  name: string;

  /** How many inputs the switch has; inputs are numbered from 1. */
  @minValue(1)
  @maxValue(4)
  inputCount: int32;

  /**
   * Whether the switch reports its state: its XIAO reads the switch's status lines (an `Active input`).
   *
   * - `true`: `state` and `activeInput` follow the switch, and a request is `done` once the switch shows
   *   its input.
   * - `false`: the XIAO only presses. `state` is `unknown` while the service is connected to the XIAO and
   *   `unavailable` otherwise; a request is accepted while it is connected and is `done` once the XIAO took the
   *   press, which can't show that the switch changed.
   */
  readsState: boolean;
}

/**
 * A XIAO running ESPHome (the interim firmware), which the service connects to. Typed in: `POST /api/switches`.
 * The XIAOs' ESPHome credentials are the service's own configuration, one pair for every XIAO, and never part of
 * a switch.
 */
model EspHomeConnection {
  /**
   * The base URL of the XIAO's web server: `http` or `https`, a host and an optional port, e.g.
   * `http://192.0.2.10`; no path, query or user info. Not a secret, but the service signs in there with its
   * XIAO credentials.
   */
  @maxLength(200)
  @pattern("^https?://[^\\s/?#@]+/?$")
  address: string;
}

/**
 * A XIAO running WebKVM's own firmware, which connects to the service. Made by device setup
 * (`POST /api/device-setups`), never typed in.
 */
model DeviceConnection {
  /** The device's identity, given when it was set up; its credential belongs to it. */
  deviceId: Uuid;

  /** The firmware version it last reported. */
  firmware: string;

  /**
   * The firmware this service ships, when the device runs another; `POST /api/switches/{id}/device/update`
   * offers it. Null when it is up to date.
   */
  updateAvailable: string | null;

  /**
   * True once the device was reset to setup: its credential is revoked and the switch is `unavailable` until a
   * device is set up for it again (`POST /api/device-setups` with its `switchId`).
   */
  needsSetup: boolean;
}

/** Why a device's XIAO last started, as it reported in its last `hello`. */
enum DeviceResetReason {
  powerOn,
  brownout,
  software,
  watchdog,
  panic,
  other,
}

/** The boot a device switch's XIAO runs, as it reported it on its latest socket. */
model DeviceBoot {
  /** Its random number for this boot, 4 hex digits: a new one means the XIAO restarted. */
  bootId: string;

  resetReason: DeviceResetReason;

  /** When the socket of this boot said hello. */
  connectedAt: utcDateTime;

  /** The app slot it runs from. */
  slot: "ota_0" | "ota_1";

  /**
   * True while its image is on trial after an update: it keeps it only once confirmed
   * (`POST /api/switches/{id}/device/confirm`), and goes back to the old image on a reject, a crash, a restart or
   * when its deadline (`trialEndsAt`) passes.
   */
  onTrial: boolean;

  /** While on trial: when the device gives up waiting for a confirm and goes back. Null otherwise, or unknown. */
  trialEndsAt: utcDateTime | null;

  /** True when it started in safe mode after crashing soon after starting 3 times in a row. */
  safeMode: boolean;

  /** Hex SHA-256 of the running app image: the shipped image's when it runs that. Null from older firmware. */
  appSha256: string | null;

  /** Hex SHA-256 of its bootloader image, which carries out rollbacks. Null from older firmware. */
  bootloaderSha256: string | null;

  /** Free heap in its latest health report; null before the first one. */
  freeHeapBytes: uint32 | null;

  /** The lowest free heap since it started, from its latest health report; null before one, or from older firmware. */
  minFreeHeapBytes: uint32 | null;
}

/**
 * Where an update this service ran stands.
 *
 * - `sending`: the device took the offer and the image is on its way.
 * - `rebooting`: the device checked the image and restarts into it.
 * - `trial`: the device reconnected on the new image, on trial, and waits for a confirm (an update with `hold`).
 * - `confirmed`: the device keeps the new image.
 * - `rejected`: the image was rejected (`POST …/device/reject`); the device went back to the old one.
 * - `rolledBack`: the device came back on its old image without a reject: the new one crashed, restarted or ran
 *   out its trial.
 * - `failed`: the update ended before the device restarted; `reason` says why. The device runs its old image.
 */
enum DeviceUpdatePhase {
  sending,
  rebooting,
  trial,
  confirmed,
  rejected,
  rolledBack,
  failed,
}

/** The latest update this service ran on a device. */
model DeviceUpdate {
  /** The firmware version offered. */
  version: string;

  /** Whether the new image waits on trial for a confirm or a reject, instead of being confirmed at once. */
  hold: boolean;

  phase: DeviceUpdatePhase;

  /** Why it `failed` or was refused; null otherwise. */
  reason: string | null;

  startedAt: utcDateTime;
  changedAt: utcDateTime;
}

/**
 * A device switch's XIAO as the service sees it now. Memory only: after the service restarts, `boot` is null until
 * the device connects again, and `update` is null until the next update.
 */
model DeviceStatus {
  /** Whether its socket is open. */
  connected: boolean;

  /** The firmware version it last reported. */
  firmware: string;

  /** Its latest boot; null until it connected since the service started. */
  boot: DeviceBoot | null;

  /** The latest update this service ran on it since it started; null if none. */
  update: DeviceUpdate | null;
}

/** How the service reaches a switch's XIAO: the part of a switch's configuration that depends on its firmware. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "kind" })
union SwitchConnection {
  esphome: EspHomeConnection,
  device: DeviceConnection,
}

/** The name an input goes by on the switch's buttons, e.g. the machine its cable comes from. */
model InputLabel {
  input: Shared.KvmInput;

  @minLength(1)
  @maxLength(40)
  label: string;
}

/** What `POST /api/switches` adds: a switch whose XIAO runs ESPHome. Device switches come from device setup. */
model NewSwitch {
  ...SwitchBasics;
  connection: EspHomeConnection;

  /** The inputs' labels, at most one per input and none above `inputCount`; absent, no input has one. */
  labels?: InputLabel[];
}

/**
 * What `PUT /api/switches/{id}` replaces. `connection` is an ESPHome switch's new address; absent, the switch keeps
 * its connection. A device switch's connection can't be set here (400): it comes from device setup.
 */
model SwitchSettings {
  ...SwitchBasics;
  connection?: EspHomeConnection;

  /**
   * The inputs' labels, replacing the ones the switch has: at most one per input and none above `inputCount`; `[]`
   * clears them. Absent, the switch keeps its labels, but for inputs above a lowered `inputCount`.
   */
  labels?: InputLabel[];
}

/**
 * An input's source as the switch's serial log last told it: an HDMI KVM's controller logs its inputs while it runs.
 *
 * - `unknown`: nothing told: the switch sends no serial log (the USB switch, or a XIAO that doesn't read it), or its
 *   controller hasn't spoken of this input since the service connected to the XIAO or the switch powered on.
 * - `none`: no source detected: nothing plugged in, or what is plugged in has no power.
 * - `detected`: a source is plugged in but sends no picture: off with its port still powered, or not yet trained.
 * - `noVideo`: a source keeps training the link but never sends a picture, usually a PC whose display sleeps: the
 *   input logged `RxHpd Toggled` 3 times with no `PlugRxInputLock`, `RxReceiving` or `Routing Change` between (the
 *   KC-KVM842 retries about every 5 s). The retry's own lines (`Power Down`, `PlugRxDetect`, `PlugRxPlugged`) don't
 *   end it; `PlugRxInputLock` or `RxReceiving` (`receiving`) and `PlugRxReset` (`none`) do. Not a fault.
 * - `receiving`: the input receives a picture.
 */
enum InputSource {
  `unknown`,
  none,
  detected,
  noVideo,
  receiving,
}

/**
 * The output's monitor as the switch's serial log last told it.
 *
 * - `unknown`: nothing told, as for an input.
 * - `none`: no monitor on the output.
 * - `connected`: a monitor is on the output; no picture goes out to it.
 * - `transmitting`: a picture goes out to the monitor.
 * - `failing`: a monitor is on the output, but the link to it doesn't train: the output logged `FRLn Fail` 3 times
 *   with no `FRLn Success` or `Normal TMDS setup` between (a single `Fail` before `Success` is a normal retrain). The
 *   retry's own lines (`PlugTxVideoUnlocked`, `PlugTxTransmitVideo`, `PlugTxStable`) and a `Routing Change` don't end
 *   it; `FRLn Success` or `Normal TMDS setup` (`transmitting`) and `PlugTxReset` (`none`) do. Only an FRL link is
 *   checked: no KC-KVM842 log seen so far has a TMDS training failure line.
 */
enum OutputSink {
  `unknown`,
  none,
  connected,
  transmitting,
  failing,
}

/** Why a switch's output is `failing`, and what usually brings it back. */
model OutputFailure {
  /** `Can't reach the monitor`. */
  reason: string;

  /** `Power-cycle the monitor or replug its HDMI.` */
  hint: string;
}

/** One input of a switch: its label, its source and its signal. */
model SwitchInputStatus {
  input: Shared.KvmInput;
  label: string | null;
  source: InputSource;

  /**
   * What the serial log last told of the signal into this input: its `vic`, `resolution`, `refreshHz`, `link`,
   * `frlRate` and `dsc` where the log gives them; the KC-KVM842 logs the other fields only for the output. `link`,
   * `frlRate` and `dsc` stay null until the input is `receiving`: a port still training logs passing values.
   */
  signal: VideoSignal;
}

/** One of the switches a XIAO controls: an HDMI KVM or the USB 3.0 switch. */
model KvmSwitch {
  id: KvmSwitchId;
  ...SwitchBasics;
  connection: SwitchConnection;
  state: SwitchState;

  /** The active input while `on`; null in every other state. */
  activeInput: Shared.KvmInput | null;

  /**
   * Inputs 1 to `inputCount`, in order. The labels are configuration; the sources are observed, never stored, and
   * `unknown` again whenever the switch is `unavailable`, `off` or `starting`.
   */
  inputs: SwitchInputStatus[];

  /** The output's monitor; observed as the sources are. */
  output: OutputSink;

  /** While `output` is `failing`: why, and what usually brings it back; null otherwise. */
  outputFailure: OutputFailure | null;

  /**
   * What the serial log last told of the signal out to the monitor: the active input's picture, on the output's own
   * link. `dsc` is always null here: the log reports DSC only on inputs. Observed as the sources are, and all null
   * again after a `Routing Change` until the output's lines for the new input arrive.
   */
  outputSignal: VideoSignal;

  /**
   * The active input checked against the expected signal of the machine on it; null when no machine on the active
   * input expects a signal on this switch. The switch is degraded while its `status` is `degraded`.
   */
  signalCheck: SignalCheck | null;
}

/** The command was accepted; what follows shows on the switch (`GET /api/events`). */
model DeviceCommandAccepted {
  @statusCode status: 202;
}

/** The switch was added; `Location` is `/api/switches/{id}`. */
model SwitchCreated {
  ...CreatedResponse;
  @header("Location") location: string;
  @body kvmSwitch: KvmSwitch;
}

@route("/api/switches")
interface Switches {
  /**
   * Every switch with its state, by key; none until one is added. Reading never presses a button.
   */
  @get list(): KvmSwitch[];

  /**
   * Adds a switch. It is `unavailable` until the service, which connects right away, is connected to its XIAO.
   * 400 for an invalid field, a label for an input the switch doesn't have or two for one input; 409 when another
   * switch has the key.
   *
   * A retry with the same `Idempotency-Key` within 24 hours answers what the first request did (the same
   * 201, 400 or 409), whatever its body, instead of adding again. The service forgets the keys when it
   * restarts; a retry after that answers 409, the key being taken.
   */
  @post create(
    @header("Idempotency-Key") idempotencyKey?: string,
    @body body: NewSwitch,
  ): SwitchCreated | BadRequest | Conflict;

  @route("{id}")
  @get get(@path id: KvmSwitchId): KvmSwitch | NotFound;

  /**
   * Replaces a switch's configuration; a repeat leaves it as it is. A new `connection.address` or `readsState`
   * makes the switch `unavailable` and reconnects to the XIAO at the address. Requests already accepted carry on
   * under the new configuration: a press goes to the XIAO at the new address, and one the switch can't take
   * fails as any press does. A lowered `inputCount` drops the inputs above it from every machine and preset
   * (`machine.changed`, `preset.changed`, after the `switch.state`). 400 for an invalid field, a label for an input
   * the switch doesn't have or two for one input, or a `connection` for a device switch; 409 when another switch has
   * the key.
   */
  @route("{id}")
  @put update(
    @path id: KvmSwitchId,
    @body body: SwitchSettings,
  ): KvmSwitch | BadRequest | NotFound | Conflict;

  /**
   * Removes a switch and disconnects from its XIAO. Its `pending` requests end `failed`, tagged
   * `switch-removed`; so does a `pressing` one, whose press may already have reached the XIAO and can't
   * be taken back. On `GET /api/events` their `failed` comes before the `switch.removed`. Its requests
   * stay readable at `GET /api/switch-requests/{requestId}` for the usual few minutes. The switch is dropped from
   * every machine and preset (`machine.changed`, `preset.changed`, after the `switch.removed`), and its log is
   * forgotten. A repeat answers 404.
   * A device switch (`connection.kind` `device`): its credential is revoked, and its device is told to reset to
   * setup, now if it is connected, else when it next connects.
   */
  @route("{id}")
  @delete delete(@path id: KvmSwitchId): NoContentResponse | NotFound;

  /**
   * Resets the switch's device to setup: it forgets its Wi-Fi, the service's address and its credential, and
   * hosts its setup Wi-Fi again. The credential is revoked at once and the switch reads `unavailable`, with
   * `connection.needsSetup`, until a device is set up for it again. The device is told now if it is connected,
   * else when it next connects with the revoked credential. 409 for a switch that isn't a device switch.
   */
  @route("{id}/device/reset")
  @post resetDevice(@path id: KvmSwitchId): DeviceCommandAccepted | NotFound | Conflict;

  /**
   * Offers the device the firmware this service ships (`connection.updateAvailable`). It installs it and restarts
   * into it on trial. Without `hold`, the service confirms the new image as soon as the device reconnects on it.
   * With `hold`, the image stays on trial until `POST …/device/confirm` or `POST …/device/reject`, and the device
   * goes back to its old image by itself if neither comes within its deadline (`boot.trialEndsAt`, 10 minutes).
   * An image on trial that no held update waits on (installed outside WebKVM, or before the service restarted) is
   * confirmed when the device connects. `connection.firmware` shows the result, and `GET …/device` how the update
   * went (`update`).
   *
   * 409 for a switch that isn't a device switch, a device on that firmware already, an update under way, or a
   * device whose image is on trial (confirm or reject it first: the device takes one update at a time); 503 tagged
   * `xiao-unreachable` while the device isn't connected.
   */
  @route("{id}/device/update")
  @post updateDevice(
    @path id: KvmSwitchId,
    @query hold?: boolean,
  ): DeviceCommandAccepted | NotFound | Conflict | ServiceUnavailable;

  /**
   * Keeps the image the device runs on trial: it marks it valid and no longer goes back to the old one. 409 for a
   * switch that isn't a device switch, or a device whose image isn't on trial; 503 tagged `xiao-unreachable` while
   * the device isn't connected.
   */
  @route("{id}/device/confirm")
  @post confirmDevice(@path id: KvmSwitchId): DeviceCommandAccepted | NotFound | Conflict | ServiceUnavailable;

  /**
   * Drops the image the device runs on trial: it restarts into its old image, and `update.phase` becomes `rejected`.
   * 409 for a switch that isn't a device switch, or a device whose image isn't on trial; 503 tagged
   * `xiao-unreachable` while the device isn't connected.
   */
  @route("{id}/device/reject")
  @post rejectDevice(@path id: KvmSwitchId): DeviceCommandAccepted | NotFound | Conflict | ServiceUnavailable;

  /** The switch's device as the service sees it now: its boot, its trial and its latest update. 409 for a switch that isn't a device switch. */
  @route("{id}/device")
  @get getDevice(@path id: KvmSwitchId): DeviceStatus | NotFound | Conflict;

  /**
   * Asks the switch to change to an input. Once accepted the answer is always 202, whether the switch
   * is idle, busy or already on that input; follow `Location` for what became of the request.
   *
   * If the switch reports its state (`readsState`), already shows that input and none of its requests is
   * `pending` or `pressing`, no button is pressed: the request is `done` before the 202 is sent. Otherwise
   * it waits its turn as usual (the newest waiting request wins) and is pressed then, even if the switch is
   * on that input by then.
   *
   * Rejected before acceptance, with no request created: 404 for an unknown switch; 400 for an input
   * outside 1 to the switch's `inputCount`; 503 when the switch can't take requests now, tagged
   * `kvm-off` (no `Retry-After`), `kvm-starting` (`Retry-After` about 3 s) or `xiao-unreachable`: the switch
   * is `unavailable` (`Retry-After` when its next reconnect is known), or `unknown` while it reports its state
   * (`readsState`) but hasn't yet. A switch that doesn't report its state is never `off` or `starting`: it
   * answers 503 `xiao-unreachable` only while `unavailable`.
   */
  @route("{id}/requests")
  @post request(
    @path id: KvmSwitchId,
    @body body: SwitchInput,
  ): SwitchRequestAccepted | BadRequest | NotFound | ServiceUnavailable;
}
