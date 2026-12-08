import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(KvmSwitch, "Olve.WebKVM.Switches.KvmSwitch")
scalar KvmSwitchId extends Uuid;

/** One of the switches a XIAO running ESPHome controls: an HDMI KVM or the USB 3.0 switch. */
model KvmSwitch {
  id: KvmSwitchId;

  /** The switch's configured key, e.g. `desk-kvm`. */
  key: string;

  name: string;

  /** How many inputs the switch has; inputs are numbered from 1. */
  inputCount: int32;

  /** The active input as the switch's status lines report it; null when its XIAO did not answer. */
  activeInput: int32 | null;
}

/** The body for switching to an input. */
model ActiveInputRequest {
  /** From 1 to the switch's `inputCount`. */
  @minValue(1) @maxValue(4) input: int32;
}

@route("/api/switches")
interface Switches {
  /** Every configured switch with its active input, by key. Reading never presses a button. */
  @get list(): KvmSwitch[];

  @route("{id}")
  @get get(@path id: KvmSwitchId): KvmSwitch | NotFound;

  /**
   * Switches to an input by pressing the switch's front button, then answers the switch as it reads
   * afterwards. An input above the switch's `inputCount`, or a XIAO that can't be reached, answers 400.
   */
  @route("{id}/active-input")
  @put setActiveInput(@path id: KvmSwitchId, @body body: ActiveInputRequest): KvmSwitch | BadRequest | NotFound;
}
