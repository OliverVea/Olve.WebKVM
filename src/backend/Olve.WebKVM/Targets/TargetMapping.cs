using Olve.Results;
using Olve.TypeSpec;
using Olve.WebKVM.Configuration;
using Olve.WebKVM.Requests;

namespace Olve.WebKVM.Targets;

internal static class TargetMapping
{
    public static IReadOnlyList<Contract.SwitchTarget> ToContract(this IReadOnlyList<SwitchTarget> targets) =>
        [.. targets.Select(t => new Contract.SwitchTarget { SwitchId = t.SwitchId, Input = t.Input })];

    public static IReadOnlyList<SwitchTarget> ToTargets(this IReadOnlyList<Contract.SwitchTarget> targets) =>
        [.. targets.Select(t => new SwitchTarget(t.SwitchId, t.Input))];

    public static Contract.SwitchRequestsReceipt ToReceipt(this IReadOnlyList<SwitchRequest> requests) => new()
    {
        Requests = [.. requests.Select(r => new Contract.SwitchRequestRef { SwitchId = r.SwitchId, Input = r.Input, RequestId = r.Id })],
    };

    /// <summary>Which of the problems decides the answer: a taken name, then something not found, else the request.</summary>
    public static TAnswer Pick<TAnswer>(
        IEnumerable<ResultProblem> found,
        Func<IReadOnlyList<Contract.Problem>, TAnswer> badRequest,
        Func<IReadOnlyList<Contract.Problem>, TAnswer> notFound,
        Func<IReadOnlyList<Contract.Problem>, TAnswer> conflict)
    {
        var problems = found.ToList();
        return problems.Any(p => p is NameTakenProblem) ? conflict(problems.ToContract())
            : problems.Any(p => p is NotFoundProblem) ? notFound(problems.ToContract())
            : badRequest(problems.ToContract());
    }
}
