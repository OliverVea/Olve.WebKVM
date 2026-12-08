import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";
import "./switch-requests.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(Profile, "Olve.WebKVM.Profiles.Profile")
scalar ProfileId extends Uuid;

/** What `POST /api/profiles` adds and `PUT /api/profiles/{id}` replaces. */
model ProfileSettings {
  /** Unique among the profiles, whatever the case. */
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
model Profile {
  id: ProfileId;
  name: string;

  /** Empty once every switch it set was removed. */
  inputs: SwitchTarget[];
}

/** The profile was added; `Location` is `/api/profiles/{id}`. */
model ProfileCreated {
  ...CreatedResponse;
  @header("Location") location: string;
  @body profile: Profile;
}

@route("/api/profiles")
interface Profiles {
  /** Every profile, by name. */
  @get list(): Profile[];

  /**
   * Adds a profile; "New profile from current inputs" sends the switches' active inputs. 400 for an invalid field, an
   * input its switch doesn't have or two inputs for one switch; 404 for an unknown switch; 409 when another profile
   * has the name.
   *
   * A retry with the same `Idempotency-Key` within 24 hours answers what the first request did (the same 201, 400, 404
   * or 409), whatever its body, instead of adding again. The service forgets the keys when it restarts; a retry after
   * that answers 409, the name being taken.
   */
  @post create(
    @header("Idempotency-Key") idempotencyKey?: string,
    @body body: ProfileSettings,
  ): ProfileCreated | BadRequest | NotFound | Conflict;

  @route("{id}")
  @get get(@path id: ProfileId): Profile | NotFound;

  /** Replaces a profile; a repeat leaves it as it is. 400, 404 and 409 as for `POST`. */
  @route("{id}")
  @put update(
    @path id: ProfileId,
    @body body: ProfileSettings,
  ): Profile | BadRequest | NotFound | Conflict;

  /** Removes a profile. A repeat answers 404. */
  @route("{id}")
  @delete delete(@path id: ProfileId): NoContentResponse | NotFound;

  /**
   * Applies the profile: asks each of its switches to change to its input, checked and accepted all or none as a
   * machine's "Switch all here" (`POST /api/machines/{id}/requests`). 400 when it sets no switch.
   */
  @route("{id}/requests")
  @post request(@path id: ProfileId): SwitchRequestsAccepted | BadRequest | NotFound | ServiceUnavailable;
}
