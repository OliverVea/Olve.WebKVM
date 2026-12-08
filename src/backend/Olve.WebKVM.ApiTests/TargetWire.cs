namespace Olve.WebKVM.ApiTests;

// The wire shapes of machines, profiles, input status and the switch log, as the tests read them.
public sealed record SwitchTargetBody(Guid SwitchId, int Input);

public sealed record TargetSetBody(Guid Id, string Name, IReadOnlyList<SwitchTargetBody> Inputs);

public sealed record SwitchRequestRefBody(Guid SwitchId, int Input, Guid RequestId);

public sealed record SwitchRequestsReceiptBody(IReadOnlyList<SwitchRequestRefBody> Requests);

public sealed record InputStatusBody(int Input, string? Label, string Source);

public sealed record SwitchSignalsBody(Guid Id, string State, IReadOnlyList<InputStatusBody> Inputs, string Output);

public sealed record SwitchLogLineBody(string Id, string Source, string Text, DateTimeOffset ReceivedAt);

public sealed record SwitchLogBody(IReadOnlyList<SwitchLogLineBody> Lines, bool Complete);

/// <summary>
/// A machine or profile a test created (<c>kind</c> is <c>machines</c> or <c>profiles</c>), deleted again when disposed.
/// Its name starts with <see cref="ApiTarget.TestSwitchKeyPrefix"/>.
/// </summary>
public sealed class TestTargetSet(HttpClient client, string kind, TargetSetBody created) : IAsyncDisposable
{
    public TargetSetBody Created { get; } = created;

    public string Path => $"/api/{kind}/{Created.Id}";

    public static string NewName() => ApiTarget.TestSwitchKeyPrefix + Guid.NewGuid().ToString("N")[..12];

    public static object Settings(string name, params (Guid SwitchId, int Input)[] inputs) =>
        new { name, inputs = inputs.Select(i => new { switchId = i.SwitchId, input = i.Input }).ToArray() };

    public static async Task<TestTargetSet> CreateAsync(HttpClient client, string kind, params (Guid SwitchId, int Input)[] inputs)
    {
        using var response = await client.PostJsonAsync($"/api/{kind}", Settings(NewName(), inputs));
        return new TestTargetSet(client, kind, await response.ReadAsync<TargetSetBody>());
    }

    public async ValueTask DisposeAsync()
    {
        // Best effort: a test that deleted it already gets 404 here.
        using var _ = await client.DeleteAsync(Path);
    }
}
