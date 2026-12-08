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
 * every switch is `unknown` until its XIAO reports.
 *
 * - `unknown`: no report from the switch's XIAO since the service started, or it stopped answering.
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
}

/** One of the switches a XIAO running ESPHome controls: an HDMI KVM or the USB 3.0 switch. */
model KvmSwitch {
  id: KvmSwitchId;

  /** The switch's configured key, e.g. `kvm-1`. */
  key: string;

  name: string;

  /** How many inputs the switch has; inputs are numbered from 1. */
  inputCount: int32;

  state: SwitchState;

  /** The active input while `on`; null in every other state. */
  activeInput: int32 | null;
}

@route("/api/switches")
interface Switches {
  /** Every configured switch with its state, by key. Reading never presses a button. */
  @get list(): KvmSwitch[];

  @route("{id}")
  @get get(@path id: KvmSwitchId): KvmSwitch | NotFound;

  /**
   * Asks the switch to change to an input. Once accepted the answer is always 202, whether the switch
   * is idle, busy or already on that input; follow `Location` for what became of the request.
   *
   * If the switch already shows that input and none of its requests is `pending` or `pressing`, no button
   * is pressed: the request is `done` before the 202 is sent. Otherwise it waits its turn as usual (the
   * newest waiting request wins) and is pressed then, even if the switch is on that input by then.
   *
   * Rejected before acceptance, with no request created: 404 for an unknown switch; 400 for an input
   * outside 1 to the switch's `inputCount`; 503 when the switch can't take requests now, tagged
   * `kvm-off` (no `Retry-After`), `kvm-starting` (`Retry-After` about 3 s) or `xiao-unreachable`
   * (`Retry-After` when its next reconnect is known).
   */
  @route("{id}/requests")
  @post request(
    @path id: KvmSwitchId,
    @body body: SwitchInput,
  ): SwitchRequestAccepted | BadRequest | NotFound | ServiceUnavailable;
}
