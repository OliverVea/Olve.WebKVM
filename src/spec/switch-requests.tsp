import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";
import "./shared/kvm.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(SwitchRequest, "Olve.WebKVM.Requests.SwitchRequest")
scalar SwitchRequestId extends Uuid;

/** The body for asking a switch to change input. */
model SwitchInput {
  /** From 1 to the switch's `inputCount`. */
  @minValue(1) input: int32;
}

/** The request was accepted; `Location` is `/api/switch-requests/{requestId}`. */
model SwitchRequestAccepted {
  ...AcceptedResponse;
  @header("Location") location: string;
  @body receipt: SwitchRequestReceipt;
}

model SwitchRequestReceipt {
  requestId: SwitchRequestId;
}

/** An input of a switch: one a machine sits on, or one a profile sets. */
model SwitchTarget {
  switchId: KvmSwitchId;
  input: Shared.KvmInput;
}

/**
 * Several switches were asked at once (a machine's "Switch all here", a profile applied): every request was accepted,
 * one per switch, and each goes on as a single request does.
 */
model SwitchRequestsAccepted {
  ...AcceptedResponse;
  @body receipt: SwitchRequestsReceipt;
}

model SwitchRequestsReceipt {
  /** One per switch, in the order of the machine's or profile's `inputs`. */
  requests: SwitchRequestRef[];
}

/** An accepted request of several: follow it at `GET /api/switch-requests/{requestId}` or on `GET /api/events`. */
model SwitchRequestRef {
  switchId: KvmSwitchId;
  input: Shared.KvmInput;
  requestId: SwitchRequestId;
}

/**
 * Where a request is. A switch presses one request at a time, and the newest waiting request wins. A
 * request for the input a switch that reports its state already shows, while none of its requests is
 * `pending` or `pressing`, needs no press: it goes from `pending` straight to `done`, never `pressing`.
 *
 * - `pending`: accepted, waiting for its press.
 * - `pressing`: its press is being sent, or the service is waiting for the switch to report the input.
 * - `done`: the switch reports the input. On `GET /api/events` the `switch.state` showing it always comes
 *   before the request's `done`. For a switch that doesn't report its state (`readsState` false): its
 *   XIAO took the press, which can't show that the switch changed.
 * - `superseded`: a newer request for the same switch replaced it before it was pressed.
 * - `failed`: the XIAO did not answer, the switch never confirmed the input, it was not pressed in time
 *   (a press never fires late), or its switch was removed (tagged `switch-removed`); `problem` says which.
 */
enum SwitchRequestStatus {
  pending,
  pressing,
  done,
  superseded,
  failed,
}

/** A request to change a switch's input. Kept in memory for a few minutes after its last change, then 404. */
model SwitchRequest {
  requestId: SwitchRequestId;

  /** The switch it asks; it may have been removed since. */
  switchId: KvmSwitchId;
  input: int32;
  status: SwitchRequestStatus;

  /** Why the request failed; absent in every other status. */
  problem?: Problem;

  createdAt: utcDateTime;
  updatedAt: utcDateTime;
}

@route("/api/switch-requests")
interface SwitchRequests {
  @route("{requestId}")
  @get get(@path requestId: SwitchRequestId): SwitchRequest | NotFound;
}
