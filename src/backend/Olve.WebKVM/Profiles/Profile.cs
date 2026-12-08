using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;

namespace Olve.WebKVM.Profiles;

/// <summary>A saved arrangement: the input each switch goes to when the profile is applied.</summary>
public sealed record Profile(Id<Profile> Id, string Name, IReadOnlyList<ProfileInput> Inputs) : IHasId<Id<Profile>>;
