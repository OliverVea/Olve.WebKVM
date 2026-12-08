using Olve.Results;

namespace Olve.WebKVM.Targets;

/// <summary>Another machine or profile has the name, whatever the case: the API answers 409.</summary>
public sealed class NameTakenProblem(string noun, string name) : ResultProblem("Another {0} has the name '{1}'.", noun, name);
