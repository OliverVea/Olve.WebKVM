import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switch-requests.tsp";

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
 * A switch's configuration: what `POST /api/switches` adds and `PUT /api/switches/{id}` replaces. The
 * service keeps it across restarts. The XIAOs' credentials are the service's own configuration, one pair
 * for every XIAO, and never part of a switch.
 */
model SwitchSettings {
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
   * The base URL of the switch's XIAO, its ESPHome web server: `http` or `https`, a host and an optional
   * port, e.g. `http://192.0.2.10`; no path, query or user info. Not a secret, but the service signs in
   * there with its XIAO credentials.
   */
  @maxLength(200)
  @pattern("^https?://[^\\s/?#@]+/?$")
  address: string;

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

/** One of the switches a XIAO running ESPHome controls: an HDMI KVM or the USB 3.0 switch. */
model KvmSwitch {
  id: KvmSwitchId;
  ...SwitchSettings;
  state: SwitchState;

  /** The active input while `on`; null in every other state. */
  activeInput: int32 | null;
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
   * 400 for an invalid field; 409 when another switch has the key.
   *
   * A retry with the same `Idempotency-Key` within 24 hours answers what the first request did (the same
   * 201, 400 or 409), whatever its body, instead of adding again. The service forgets the keys when it
   * restarts; a retry after that answers 409, the key being taken.
   */
  @post create(
    @header("Idempotency-Key") idempotencyKey?: string,
    @body body: SwitchSettings,
  ): SwitchCreated | BadRequest | Conflict;

  @route("{id}")
  @get get(@path id: KvmSwitchId): KvmSwitch | NotFound;

  /**
   * Replaces a switch's configuration; a repeat leaves it as it is. A new `address` or `readsState` makes
   * the switch `unavailable` and reconnects to the XIAO at the address. Requests already accepted carry on
   * under the new configuration: a press goes to the XIAO at the new address, and one the switch can't
   * take fails as any press does. 400 for an invalid field; 409 when another switch has the key.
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
   * stay readable at `GET /api/switch-requests/{requestId}` for the usual few minutes. A repeat answers 404.
   */
  @route("{id}")
  @delete delete(@path id: KvmSwitchId): NoContentResponse | NotFound;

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
