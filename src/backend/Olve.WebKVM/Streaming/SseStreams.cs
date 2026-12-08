using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Olve.WebKVM.Streaming;

/// <summary>From Olve.Pipelines: a channel as a server-sent event stream with a heartbeat on the injected clock.</summary>
public static class SseStreams
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>The channel's items as they come, with <paramref name="heartbeat"/> whenever none came for <paramref name="interval"/>.</summary>
    public static async IAsyncEnumerable<T> WithHeartbeat<T>(
        ChannelReader<T> reader,
        TimeProvider time,
        TimeSpan interval,
        Func<T> heartbeat,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            while (reader.TryRead(out var item))
            {
                yield return item;
            }

            switch (await WaitAsync(reader, time, interval, cancellationToken))
            {
                case WaitOutcome.Timeout:
                    yield return heartbeat();
                    break;
                case WaitOutcome.Done:
                    yield break;
            }
        }
    }

    private static async Task<WaitOutcome> WaitAsync<T>(ChannelReader<T> reader, TimeProvider time, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(interval, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await reader.WaitToReadAsync(linked.Token) ? WaitOutcome.Ready : WaitOutcome.Done;
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested ? WaitOutcome.Done : WaitOutcome.Timeout;
        }
    }

    private enum WaitOutcome
    {
        Ready,
        Timeout,
        Done,
    }
}
