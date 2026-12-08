using System.Threading.Channels;
using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Devices;

/// <summary>A driver's view of one device socket (<see cref="DeviceSession.Subscribe"/>); disposing it unsubscribes.</summary>
public sealed class DeviceSubscription(ChannelReader<DriverEvent> reader, Action unsubscribe) : IDisposable
{
    public ChannelReader<DriverEvent> Reader { get; } = reader;

    public void Dispose() => unsubscribe();
}
