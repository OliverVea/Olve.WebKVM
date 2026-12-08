import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";
import "./switch-requests.tsp";
import "./signals.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(Machine, "Olve.WebKVM.Machines.Machine")
scalar MachineId extends Uuid;

/** What `POST /api/machines` adds and `PUT /api/machines/{id}` replaces. */
model MachineSettings {
  /** Unique among the machines, whatever the case. */
  @minLength(1)
  @maxLength(60)
  name: string;

  /** The input the machine sits on in each switch it is wired to: at least one, at most one per switch. */
  @minItems(1)
  @maxItems(32)
  inputs: SwitchTarget[];

  /**
   * The signal the machine should send on some of the switches it sits on, at most one per switch and only for
   * switches in `inputs`, replacing the ones it has; `[]` clears them. Absent, the machine keeps them, but for switches
   * no longer in `inputs`.
   */
  @maxItems(32)
  expectedSignals?: MachineExpectedSignal[];
}

/**
 * A computer wired to one or more switches, and the input it sits on in each. Configuration, kept across restarts
 * (the snapshot store).
 */
model Machine {
  id: MachineId;
  name: string;

  /** Empty once every switch it sat on was removed. */
  inputs: SwitchTarget[];

  /** Configuration, as `inputs` is: a switch's entry goes when the switch leaves `inputs`. */
  expectedSignals: MachineExpectedSignal[];

  /**
   * Observed, never stored: one check per switch with an expected signal whose active input is the machine's. The
   * machine is degraded while any check's `status` is `degraded`. A change here sends `machine.changed`.
   */
  signalChecks: SignalCheck[];
}

/** The machine was added; `Location` is `/api/machines/{id}`. */
model MachineCreated {
  ...CreatedResponse;
  @header("Location") location: string;
  @body machine: Machine;
}

@route("/api/machines")
interface Machines {
  /** Every machine, by name. */
  @get list(): Machine[];

  /**
   * Adds a machine. 400 for an invalid field, an input its switch doesn't have or two inputs on one switch; 404 for an
   * unknown switch; 409 when another machine has the name.
   *
   * A retry with the same `Idempotency-Key` within 24 hours answers what the first request did (the same 201, 400, 404
   * or 409), whatever its body, instead of adding again. The service forgets the keys when it restarts; a retry after
   * that answers 409, the name being taken.
   */
  @post create(
    @header("Idempotency-Key") idempotencyKey?: string,
    @body body: MachineSettings,
  ): MachineCreated | BadRequest | NotFound | Conflict;

  @route("{id}")
  @get get(@path id: MachineId): Machine | NotFound;

  /** Replaces a machine; a repeat leaves it as it is. 400, 404 and 409 as for `POST`. */
  @route("{id}")
  @put update(
    @path id: MachineId,
    @body body: MachineSettings,
  ): Machine | BadRequest | NotFound | Conflict;

  /** Removes a machine. A repeat answers 404. */
  @route("{id}")
  @delete delete(@path id: MachineId): NoContentResponse | NotFound;

  /**
   * "Use current as expected": for each switch the machine sits on whose active input is the machine's and whose
   * signal has settled, sets the machine's expected signal on that switch to the live signal's known fields (as
   * `SignalCheck` reads it), replacing what it expected there. Other switches keep theirs. Nothing is pressed. 409
   * when no switch the machine sits on is active on its input with a settled signal.
   */
  @route("{id}/expected-signals/current")
  @post expectCurrent(@path id: MachineId): Machine | NotFound | Conflict;

  /**
   * "Switch all here": asks every switch the machine sits on to change to its input.
   *
   * Every switch is checked first, as `POST /api/switches/{id}/requests` checks one. If any can't take a request now,
   * none is asked: 503 with a problem per such switch, tagged as for one switch, and `Retry-After` the longest wait
   * when every one is known. Otherwise one request per switch is accepted (202) and each switch presses its own as a
   * single request does, the switches in parallel. Any of them `failed` fails the switch-all; one `superseded` by a
   * newer request for its switch doesn't. 400 when the machine sits on no switch.
   */
  @route("{id}/requests")
  @post request(@path id: MachineId): SwitchRequestsAccepted | BadRequest | NotFound | ServiceUnavailable;
}
