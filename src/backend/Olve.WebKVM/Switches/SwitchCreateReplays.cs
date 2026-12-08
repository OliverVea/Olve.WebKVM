namespace Olve.WebKVM.Switches;

/// <summary>
/// What <c>POST /api/switches</c> answered per <c>Idempotency-Key</c>, for <see cref="Retention"/>: a retry with the
/// key gets the first answer instead of adding again. Memory only; after a restart a retry answers 409, its switch's
/// key being taken.
/// </summary>
public sealed class SwitchCreateReplays(TimeProvider time)
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Answered> _answers = new(StringComparer.Ordinal);

    /// <summary>The first answer for <paramref name="idempotencyKey"/>, or <paramref name="create"/>'s, remembered under it.</summary>
    public Contract.SwitchesCreateResponse Answer(string? idempotencyKey, Func<Contract.SwitchesCreateResponse> create)
    {
        if (idempotencyKey is null)
        {
            return create();
        }

        lock (_lock)
        {
            var now = time.GetUtcNow();
            foreach (var (key, answered) in _answers.ToList())
            {
                if (now - answered.At > Retention)
                {
                    _answers.Remove(key);
                }
            }

            if (_answers.TryGetValue(idempotencyKey, out var first))
            {
                return first.Response;
            }

            var response = create();
            _answers[idempotencyKey] = new Answered(now, response);
            return response;
        }
    }

    private sealed record Answered(DateTimeOffset At, Contract.SwitchesCreateResponse Response);
}
