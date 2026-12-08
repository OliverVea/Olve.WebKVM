namespace Olve.WebKVM.Targets;

/// <summary>
/// What a <c>POST</c> that adds answered per <c>Idempotency-Key</c>, for <see cref="Retention"/>: a retry with the key
/// gets the first answer instead of adding again. Memory only.
/// </summary>
public class CreateReplays<TResponse>(TimeProvider time)
    where TResponse : class
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Answered> _answers = new(StringComparer.Ordinal);

    public static TimeSpan Retention => TimeSpan.FromHours(24);

    /// <summary>The first answer for <paramref name="idempotencyKey"/>, or <paramref name="create"/>'s, remembered under it.</summary>
    public TResponse Answer(string? idempotencyKey, Func<TResponse> create)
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

    private sealed record Answered(DateTimeOffset At, TResponse Response);
}
