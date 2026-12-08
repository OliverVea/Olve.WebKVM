using Olve.Results;

namespace Olve.WebKVM.Switches;

/// <summary>Another switch has the key: the API answers 409.</summary>
public sealed class KeyTakenProblem(string key) : ResultProblem("Another switch has the key '{0}'.", key);
