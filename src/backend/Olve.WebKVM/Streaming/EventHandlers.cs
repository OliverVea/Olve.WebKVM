using System.Runtime.CompilerServices;
using Olve.TypeSpec;

namespace Olve.WebKVM.Streaming;

/// <summary>The live events; the stream ends with the request or when the service stops.</summary>
[OperationHandler]
public sealed class StreamEventsHandler(ChangeBroadcaster broadcaster, IHostApplicationLifetime lifetime) : Contract.IEventsStreamHandler
{
    public Task<Contract.EventsStreamResponse> HandleAsync(Contract.EventsStreamRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.EventsStreamResponse>(new Contract.EventsStreamResponse.Ok(StreamAsync(request.LastEventId, cancellationToken)));

    // Ends on ApplicationStopping too: an open stream would otherwise hold up shutdown until the host's timeout.
    private async IAsyncEnumerable<ServerSentEvent<Contract.KvmEvent>> StreamAsync(
        string? lastEventId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        await foreach (var item in broadcaster.StreamAsync(lastEventId, stopping.Token))
        {
            yield return item;
        }
    }
}
