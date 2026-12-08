import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";
import "./switch-requests.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(Preset, "Olve.WebKVM.Presets.Preset")
scalar PresetId extends Uuid;

/** What `POST /api/presets` adds and `PUT /api/presets/{id}` replaces. */
model PresetSettings {
  /** Unique among the presets, whatever the case. */
  @minLength(1)
  @maxLength(60)
  name: string;

  /** The input it sets on each of the switches it sets: any of them, at least one, at most one input per switch. */
  @minItems(1)
  @maxItems(32)
  inputs: SwitchTarget[];
}

/**
 * A named set of inputs for some or all of the switches, applied in one go. Configuration, kept across restarts (the
 * snapshot store).
 */
model Preset {
  id: PresetId;
  name: string;

  /** Empty once every switch it set was removed. */
  inputs: SwitchTarget[];
}

/** The preset was added; `Location` is `/api/presets/{id}`. */
model PresetCreated {
  ...CreatedResponse;
  @header("Location") location: string;
  @body preset: Preset;
}

@route("/api/presets")
interface Presets {
  /** Every preset, by name. */
  @get list(): Preset[];

  /**
   * Adds a preset; "New preset from current inputs" sends the switches' active inputs. 400 for an invalid field, an
   * input its switch doesn't have or two inputs for one switch; 404 for an unknown switch; 409 when another preset
   * has the name.
   *
   * A retry with the same `Idempotency-Key` within 24 hours answers what the first request did (the same 201, 400, 404
   * or 409), whatever its body, instead of adding again. The service forgets the keys when it restarts; a retry after
   * that answers 409, the name being taken.
   */
  @post create(
    @header("Idempotency-Key") idempotencyKey?: string,
    @body body: PresetSettings,
  ): PresetCreated | BadRequest | NotFound | Conflict;

  @route("{id}")
  @get get(@path id: PresetId): Preset | NotFound;

  /** Replaces a preset; a repeat leaves it as it is. 400, 404 and 409 as for `POST`. */
  @route("{id}")
  @put update(
    @path id: PresetId,
    @body body: PresetSettings,
  ): Preset | BadRequest | NotFound | Conflict;

  /** Removes a preset. A repeat answers 404. */
  @route("{id}")
  @delete delete(@path id: PresetId): NoContentResponse | NotFound;

  /**
   * Applies the preset: asks each of its switches to change to its input, checked and accepted all or none as a
   * machine's "Switch all here" (`POST /api/machines/{id}/requests`). 400 when it sets no switch.
   */
  @route("{id}/requests")
  @post request(@path id: PresetId): SwitchRequestsAccepted | BadRequest | NotFound | ServiceUnavailable;
}
