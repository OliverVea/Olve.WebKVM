import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(Profile, "Olve.WebKVM.Profiles.Profile")
scalar ProfileId extends Uuid;

/** A saved arrangement: the input each switch goes to when the profile is applied. */
model Profile {
  id: ProfileId;
  name: string;

  /** One entry per switch the profile sets; a switch left out is left alone. */
  inputs: ProfileInput[];
}

/** The input one switch goes to. */
model ProfileInput {
  switchId: KvmSwitchId;

  /** From 1 to the switch's `inputCount`. */
  input: int32;
}

/** The body for creating a profile. */
model ProfileRequest {
  @minLength(1) @maxLength(100) name: string;

  /** Each switch at most once, with an input it has. */
  @minItems(1) @maxItems(16) inputs: ProfileInput[];
}

/** What applying a profile did: every switch it set, as each reads afterwards. */
model ProfileApplication {
  profileId: ProfileId;
  switches: KvmSwitch[];
}

@route("/api/profiles")
interface Profiles {
  /** Every profile, by name. */
  @get list(): Profile[];

  @route("{id}")
  @get get(@path id: ProfileId): Profile | NotFound;

  /** Creates a profile. An unknown switch, a switch named twice or an input it lacks answers 400. */
  @post create(@body body: ProfileRequest): Profile | BadRequest;

  @route("{id}")
  @delete delete(@path id: ProfileId): OkResponse | NotFound;

  /**
   * Sets every switch in the profile to its input, one after another. A switch that fails doesn't stop
   * the rest; any failure answers 400 with a problem per failed switch, the others having switched.
   */
  @route("{id}/apply")
  @post apply(@path id: ProfileId): ProfileApplication | BadRequest | NotFound;
}
