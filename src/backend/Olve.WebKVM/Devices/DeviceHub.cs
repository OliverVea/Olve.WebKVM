using System.Buffers.Binary;
using System.Net.WebSockets;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.DeviceLink;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Olve.WebKVM.Devices;

/// <summary>
/// The devices' sockets, one per device: a newer socket of the same device replaces the older one (4004). Presses,
/// resets and firmware go out through it, and its log and serial lines go to the service's logs, scoped by switch key,
/// device id and boot id. A revoked device that connects is welcomed, told to reset to setup, and never counts as
/// connected. Each device's latest boot (its hello, <c>firmware-status</c> and health) and the latest update run on it
/// are kept for <see cref="Status"/>. One update, confirm or reject at a time per device. Memory only, so the service
/// runs as one replica.
/// </summary>
public sealed class DeviceHub(
    EntityStore<Device> devices,
    EntityStore<KvmSwitch> switches,
    TimeProvider time,
    ILogger<DeviceHub> logger)
{
    /// <summary>How long a <c>press</c> waits for <c>pressed</c>: the device holds the line low for 150 ms.</summary>
    public static readonly TimeSpan PressTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long other messages wait for their <c>ack</c>.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a firmware transfer waits for the device's next <c>firmware-progress</c>.</summary>
    public static readonly TimeSpan ProgressTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most firmware bytes sent and not yet acknowledged: the device's progress interval, so the transfer stops and
    /// waits at each <c>firmware-progress</c>. The device sends that while nothing is inbound: firmware up to
    /// 0.1.0+6cc5015cf1ec panics when it writes during a TLS read (docs/design/device-link.md, "Firmware updates over
    /// the link").
    /// </summary>
    public const int FirmwareWindow = 16 * 1024;

    /// <summary>The image bytes per binary frame, after its 4-byte offset.</summary>
    public const int FirmwareChunk = 4 * 1024;

    private readonly Lock _lock = new();
    private readonly Dictionary<Id<Device>, DeviceSession> _sessions = [];
    private readonly Dictionary<Id<Device>, TaskCompletionSource<DeviceSession>> _waiting = [];
    private readonly HashSet<Id<Device>> _updating = [];
    private readonly Dictionary<Id<Device>, Contract.DeviceBoot> _boots = [];
    private readonly Dictionary<Id<Device>, Contract.DeviceUpdate> _updates = [];

    /// <summary>
    /// A device connected with its credential and said hello: welcome it, record its firmware and make the socket its
    /// connection. A revoked device is told to reset instead, once its socket runs.
    /// </summary>
    public async Task AttachAsync(Device device, DeviceSession session, CancellationToken cancellationToken)
    {
        var hello = session.Hello!;
        await session.SendAsync(id => new Welcome { Id = id, ReplyTo = hello.Id, Protocol = DeviceSession.Protocol, Setup = false }, cancellationToken);
        if (device.IsRevoked)
        {
            logger.LogInformation("Revoked device {DeviceId} connected; telling it to reset to setup.", device.Id.Value.Value);
            _ = TellToResetAsync(device.Id, session);
            return;
        }

        if (device.Firmware != hello.Firmware)
        {
            devices.Set(device with { Firmware = hello.Firmware });
        }

        Adopt(device.Id, session);
    }

    /// <summary>
    /// Makes <paramref name="session"/> the device's connection (after <c>welcome</c>), closing an older one. A device
    /// back from an update moves the update on: on trial with the new image, keeping it, or back on its old image. An
    /// image on trial is confirmed here unless an update with <c>hold</c> waits on it.
    /// </summary>
    public void Adopt(Id<Device> deviceId, DeviceSession session)
    {
        session.OnMessage = message => OnMessage(deviceId, session, message);
        var hello = session.Hello!;
        DeviceSession? replaced;
        TaskCompletionSource<DeviceSession>? waiting;
        var confirm = false;
        lock (_lock)
        {
            _sessions.Remove(deviceId, out replaced);
            _sessions[deviceId] = session;
            _waiting.Remove(deviceId, out waiting);
            _boots[deviceId] = new Contract.DeviceBoot
            {
                BootId = hello.BootId,
                ResetReason = ResetReasonOf(hello.ResetReason),
                ConnectedAt = time.GetUtcNow(),
                Slot = hello.Ota.Slot,
                OnTrial = hello.Ota.PendingVerify,
                TrialEndsAt = null,
                SafeMode = hello.SafeMode,
                AppSha256 = null,
                BootloaderSha256 = null,
                FreeHeapBytes = null,
                MinFreeHeapBytes = null,
            };
            var hasUpdate = _updates.TryGetValue(deviceId, out var update);
            if (hasUpdate && hello.Firmware == update!.Version)
            {
                // Back on the update's image, also when its transfer looked failed (the link closed after the device
                // set its boot slot): the update's hold still decides.
                if (!hello.Ota.PendingVerify)
                {
                    SetUpdate(deviceId, update, Contract.DeviceUpdatePhase.Confirmed, null);
                }
                else if (update.Phase is not Contract.DeviceUpdatePhase.Rejected)
                {
                    SetUpdate(deviceId, update, Contract.DeviceUpdatePhase.Trial, null);
                    confirm = !update.Hold;
                }
            }
            else
            {
                if (hasUpdate && update!.Phase is Contract.DeviceUpdatePhase.Rebooting or Contract.DeviceUpdatePhase.Trial)
                {
                    SetUpdate(deviceId, update, Contract.DeviceUpdatePhase.RolledBack, $"the device came back on {hello.Firmware}");
                }

                // On trial with no update here naming its image: installed from outside WebKVM, or before the service
                // restarted.
                confirm = hello.Ota.PendingVerify;
            }
        }

        logger.LogInformation(
            "Device {DeviceId} connected: firmware {Firmware}, boot {BootId}, reset reason {ResetReason}{SafeMode}.",
            deviceId.Value.Value,
            hello.Firmware,
            hello.BootId,
            hello.ResetReason,
            hello.SafeMode ? ", in safe mode" : string.Empty);
        if (replaced is not null)
        {
            _ = replaced.CloseAsync((WebSocketCloseStatus)(int)CloseCode.Replaced, "replaced by a newer socket");
        }

        waiting?.TrySetResult(session);
        _ = session.Closed.ContinueWith(_ => Detach(deviceId, session), TaskScheduler.Default);
        if (confirm)
        {
            _ = Task.Run(async () =>
            {
                if ((await ConfirmAsync(deviceId, CancellationToken.None)).TryPickProblems(out var problems))
                {
                    logger.LogWarning("Device {DeviceId}'s new image wasn't confirmed: {Problem}", deviceId.Value.Value, problems.First().FormattedMessage);
                }
            });
        }
    }

    /// <summary>The device as the service sees it now: connected or not, its latest boot and its latest update.</summary>
    public Contract.DeviceStatus Status(Device device)
    {
        lock (_lock)
        {
            return new Contract.DeviceStatus
            {
                Connected = _sessions.ContainsKey(device.Id),
                Firmware = device.Firmware,
                Boot = _boots.GetValueOrDefault(device.Id),
                Update = _updates.GetValueOrDefault(device.Id),
            };
        }
    }

    /// <summary>Keeps the image the device runs on trial: <c>firmware-confirm</c>, answered by an ok <c>ack</c>.</summary>
    public Task<Result> ConfirmAsync(Id<Device> deviceId, CancellationToken cancellationToken) =>
        DecideAsync(deviceId, confirm: true, cancellationToken);

    /// <summary>Drops the image the device runs on trial: <c>firmware-reject</c>; the device restarts into its old one.</summary>
    public Task<Result> RejectAsync(Id<Device> deviceId, CancellationToken cancellationToken) =>
        DecideAsync(deviceId, confirm: false, cancellationToken);

    /// <summary>The device's socket as soon as it has one.</summary>
    public Task<DeviceSession> WaitForSessionAsync(Id<Device> deviceId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(deviceId, out var session))
            {
                if (!session.Closed.IsCompleted)
                {
                    return Task.FromResult(session);
                }

                // Closed, its Detach still to come.
                _sessions.Remove(deviceId);
            }

            if (!_waiting.TryGetValue(deviceId, out var waiting))
            {
                waiting = new TaskCompletionSource<DeviceSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting[deviceId] = waiting;
            }

            return waiting.Task.WaitAsync(cancellationToken);
        }
    }

    public bool IsConnected(Id<Device> deviceId)
    {
        lock (_lock)
        {
            return _sessions.ContainsKey(deviceId);
        }
    }

    /// <summary>Presses the input's button: <c>press</c>, answered by <c>pressed</c> within <see cref="PressTimeout"/>.</summary>
    public async Task<Result> PressAsync(Id<Device> deviceId, int input, CancellationToken cancellationToken)
    {
        if (SessionOf(deviceId) is not { } session)
        {
            return new ResultProblem("its device is not connected.");
        }

        var answer = await session.RequestAsync(id => new Press { Id = id, Input = input }, PressTimeout, cancellationToken);
        if (answer.TryPickProblems(out var problems, out var message))
        {
            return problems;
        }

        return message switch
        {
            Pressed pressed when pressed.Input == input => Result.Success(),
            Ack { Ok: false } refused => new ResultProblem("it refused the press: {0}", refused.Reason ?? "no reason given."),
            _ => new ResultProblem("it answered the press with something else than 'pressed'."),
        };
    }

    /// <summary>
    /// Revokes the device's credential (it stays as a tombstone) and tells it to reset to setup: now if it is connected,
    /// else when it next connects. A device revoked already is told again.
    /// </summary>
    public void Revoke(Id<Device> deviceId)
    {
        if (devices.TryGet(deviceId, out var device) && device is not null && !device.IsRevoked)
        {
            devices.Set(device with { RevokedAt = time.GetUtcNow() });
            logger.LogInformation("Device {DeviceId} revoked.", deviceId.Value.Value);
        }

        DeviceSession? session;
        lock (_lock)
        {
            _sessions.Remove(deviceId, out session);
        }

        if (session is not null)
        {
            _ = TellToResetAsync(deviceId, session);
        }
    }

    /// <summary>
    /// Offers the device <paramref name="image"/> and sends it once accepted, in the background; its progress goes to the
    /// logs. A problem tagged <c>xiao-unreachable</c> while the device isn't connected, or one while an update is under way.
    /// </summary>
    public Result Update(Id<Device> deviceId, FirmwareImage image, bool hold = false)
    {
        DeviceSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(deviceId, out session))
            {
                return Unreachable();
            }

            if (_boots.TryGetValue(deviceId, out var boot) && boot.OnTrial)
            {
                return new ResultProblem("Its device's image is on trial: confirm or reject it first.");
            }

            if (!_updating.Add(deviceId))
            {
                return new ResultProblem("Its device is being updated already.");
            }

            var now = time.GetUtcNow();
            _updates[deviceId] = new Contract.DeviceUpdate
            {
                Version = image.Version,
                Hold = hold,
                Phase = Contract.DeviceUpdatePhase.Sending,
                Reason = null,
                StartedAt = now,
                ChangedAt = now,
            };
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TransferAsync(deviceId, session, image);
            }
            finally
            {
                lock (_lock)
                {
                    _updating.Remove(deviceId);
                }
            }
        });
        return Result.Success();
    }

    private static ResultProblem Unreachable() =>
        new("Its device is not connected.") { Tags = ["xiao-unreachable"], IsRetryable = true };

    private async Task<Result> DecideAsync(Id<Device> deviceId, bool confirm, CancellationToken cancellationToken)
    {
        DeviceSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(deviceId, out session))
            {
                return Unreachable();
            }

            if (!_boots.TryGetValue(deviceId, out var boot) || !boot.OnTrial)
            {
                return new ResultProblem("Its device's image is not on trial.");
            }

            if (!_updating.Add(deviceId))
            {
                return new ResultProblem("Its device is being updated already.");
            }
        }

        try
        {
            var answer = await session.RequestAsync(
                id => confirm ? new FirmwareConfirm { Id = id } : new FirmwareReject { Id = id },
                AnswerTimeout,
                cancellationToken);
            if (answer.TryPickProblems(out var problems, out var message))
            {
                return problems;
            }

            if (message is not Ack { Ok: true })
            {
                return new ResultProblem("It refused: {0}", message is Ack refused ? refused.Reason ?? "no reason given." : "no answer.");
            }

            lock (_lock)
            {
                if (confirm && _boots.TryGetValue(deviceId, out var boot))
                {
                    _boots[deviceId] = boot with { OnTrial = false, TrialEndsAt = null };
                }

                if (_updates.TryGetValue(deviceId, out var update) && update.Phase is Contract.DeviceUpdatePhase.Rebooting or Contract.DeviceUpdatePhase.Trial)
                {
                    SetUpdate(deviceId, update, confirm ? Contract.DeviceUpdatePhase.Confirmed : Contract.DeviceUpdatePhase.Rejected, null);
                }
            }

            logger.LogInformation(
                confirm ? "Device {DeviceId} keeps its new image." : "Device {DeviceId} drops its new image and restarts into its old one.",
                deviceId.Value.Value);
            return Result.Success();
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return new ResultProblem("Its device's link closed before it answered.") { Tags = ["xiao-unreachable"], IsRetryable = true };
        }
        finally
        {
            lock (_lock)
            {
                _updating.Remove(deviceId);
            }
        }
    }

    // Under _lock.
    private void SetUpdate(Id<Device> deviceId, Contract.DeviceUpdate update, Contract.DeviceUpdatePhase phase, string? reason)
    {
        if (update.Phase == phase)
        {
            return;
        }

        _updates[deviceId] = update with { Phase = phase, Reason = reason, ChangedAt = time.GetUtcNow() };
        logger.LogInformation(
            "Device {DeviceId}'s update to {Version}: {Phase}{Reason}.",
            deviceId.Value.Value,
            update.Version,
            phase,
            reason is null ? string.Empty : $" ({reason})");
    }

    // The update leaves `sending` (failed, or rebooting into the new image); later phases come from the device's return.
    private void UpdateSent(Id<Device> deviceId, Contract.DeviceUpdatePhase phase, string? reason)
    {
        lock (_lock)
        {
            if (_updates.TryGetValue(deviceId, out var update) && update.Phase == Contract.DeviceUpdatePhase.Sending)
            {
                SetUpdate(deviceId, update, phase, reason);
            }
        }
    }

    private static Contract.DeviceResetReason ResetReasonOf(ResetReason reason) =>
        reason switch
        {
            ResetReason.PowerOn => Contract.DeviceResetReason.PowerOn,
            ResetReason.Brownout => Contract.DeviceResetReason.Brownout,
            ResetReason.Software => Contract.DeviceResetReason.Software,
            ResetReason.Watchdog => Contract.DeviceResetReason.Watchdog,
            ResetReason.Panic => Contract.DeviceResetReason.Panic,
            _ => Contract.DeviceResetReason.Other,
        };

    private DeviceSession? SessionOf(Id<Device> deviceId)
    {
        lock (_lock)
        {
            return _sessions.GetValueOrDefault(deviceId);
        }
    }

    private void Detach(Id<Device> deviceId, DeviceSession session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(deviceId, out var current) && current == session)
            {
                _sessions.Remove(deviceId);
            }
        }

        logger.LogInformation("Device {DeviceId} disconnected.", deviceId.Value.Value);
    }

    private async Task TellToResetAsync(Id<Device> deviceId, DeviceSession session)
    {
        try
        {
            var answer = await session.RequestAsync(id => new ResetToSetup { Id = id }, AnswerTimeout, CancellationToken.None);
            if (answer.TryPickProblems(out var problems, out var message))
            {
                logger.LogWarning("Device {DeviceId} didn't confirm its reset to setup: {Problem}", deviceId.Value.Value, problems.First().FormattedMessage);
            }
            else if (message is Ack { Ok: false } refused)
            {
                logger.LogWarning("Device {DeviceId} refused to reset to setup: {Reason}", deviceId.Value.Value, refused.Reason);
            }
            else
            {
                logger.LogInformation("Device {DeviceId} resets to setup.", deviceId.Value.Value);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogInformation("Device {DeviceId}'s link closed before its reset to setup.", deviceId.Value.Value);
        }

        await session.CloseAsync(WebSocketCloseStatus.NormalClosure, "reset to setup");
    }

    private async Task TransferAsync(Id<Device> deviceId, DeviceSession session, FirmwareImage image)
    {
        uint offerId = 0;
        try
        {
            (offerId, var answers) = await session.SendExpectingAnswersAsync(id => new FirmwareOffer
            {
                Id = id,
                Version = image.Version,
                SizeBytes = (uint)image.Bytes.Length,
                Sha256 = image.Sha256,
            }, CancellationToken.None);
            var accepted = await session.NextAnswerAsync(answers, AnswerTimeout, CancellationToken.None);
            if (accepted is not Ack { Ok: true })
            {
                var reason = accepted is Ack refused ? refused.Reason ?? "refused" : "no answer";
                logger.LogWarning("Device {DeviceId} didn't take firmware {Version}: {Reason}", deviceId.Value.Value, image.Version, reason);
                UpdateSent(deviceId, Contract.DeviceUpdatePhase.Failed, $"the device refused it: {reason}");
                return;
            }

            logger.LogInformation("Sending firmware {Version} to device {DeviceId}.", image.Version, deviceId.Value.Value);
            long acknowledged = 0;
            var offset = 0;
            while (offset < image.Bytes.Length)
            {
                while (answers.TryRead(out var early))
                {
                    if (!Progress(deviceId, early, ref acknowledged))
                    {
                        return;
                    }
                }

                if (offset - acknowledged >= FirmwareWindow)
                {
                    if (!Progress(deviceId, await session.NextAnswerAsync(answers, ProgressTimeout, CancellationToken.None), ref acknowledged))
                    {
                        return;
                    }

                    continue;
                }

                var length = Math.Min(FirmwareChunk, image.Bytes.Length - offset);
                var frame = new byte[4 + length];
                BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)offset);
                image.Bytes.AsSpan(offset, length).CopyTo(frame.AsSpan(4));
                await session.SendBinaryAsync(frame, CancellationToken.None);
                offset += length;
            }

            // Verifying, then rebooting (the link closes) or failed.
            while (Progress(deviceId, await session.NextAnswerAsync(answers, ProgressTimeout, CancellationToken.None), ref acknowledged))
            {
            }
        }
        catch (Exception exception) when (exception is System.Threading.Channels.ChannelClosedException or WebSocketException or ObjectDisposedException)
        {
            logger.LogInformation("Device {DeviceId}'s link closed during the firmware update.", deviceId.Value.Value);
            UpdateSent(deviceId, Contract.DeviceUpdatePhase.Failed, "the link closed during the transfer");
        }
        finally
        {
            session.ForgetAnswers(offerId);
        }
    }

    // False once the transfer is over: failed, rebooting, or no progress in time.
    private bool Progress(Id<Device> deviceId, DeviceMessage? message, ref long acknowledged)
    {
        switch (message)
        {
            case FirmwareProgress { Phase: FirmwarePhase.Failed } failed:
                logger.LogWarning("Device {DeviceId}'s firmware update failed: {Reason}", deviceId.Value.Value, failed.Reason);
                UpdateSent(deviceId, Contract.DeviceUpdatePhase.Failed, failed.Reason ?? "the device gave no reason");
                return false;
            case FirmwareProgress { Phase: FirmwarePhase.Rebooting }:
                logger.LogInformation("Device {DeviceId} took its new firmware and reboots into it on trial.", deviceId.Value.Value);
                UpdateSent(deviceId, Contract.DeviceUpdatePhase.Rebooting, null);
                return false;
            case FirmwareProgress progress:
                acknowledged = progress.ReceivedBytes;
                return true;
            case null:
                logger.LogWarning("Device {DeviceId} reported no firmware progress within {Seconds} s; the update stops.", deviceId.Value.Value, ProgressTimeout.TotalSeconds);
                UpdateSent(deviceId, Contract.DeviceUpdatePhase.Failed, $"no progress within {ProgressTimeout.TotalSeconds} s");
                return false;
            default:
                return true;
        }
    }

    private Task OnMessage(Id<Device> deviceId, DeviceSession session, DeviceMessage message)
    {
        var key = devices.TryGet(deviceId, out var device) && device is not null && switches.TryGet(device.SwitchId, out var kvmSwitch) && kvmSwitch is not null
            ? kvmSwitch.Key
            : null;
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["SwitchKey"] = key,
            ["DeviceId"] = deviceId.Value.Value,
            ["BootId"] = session.Hello?.BootId,
        });
        switch (message)
        {
            case SerialLines serial:
                foreach (var line in serial.Lines)
                {
                    logger.LogInformation("Serial {Seq}{Replay}: {Text}", line.Seq, serial.Replay ? " (replay)" : string.Empty, line.Text);
                    session.Publish(new KvmLogLine(KvmLogSource.Serial, line.Text) { Boot = serial.BootId, Sequence = line.Seq, Replay = serial.Replay });
                }

                break;
            case DeviceLog log:
                foreach (var line in log.Lines)
                {
                    logger.Log(LevelOf(line.Level), "Device {Tag} at {Uptime} s: {Text}", line.Tag, line.UptimeSeconds, line.Text);
                    session.Publish(new KvmLogLine(KvmLogSource.Xiao, line.Text));
                }

                break;
            case DeviceLink.Health health:
                logger.LogDebug(
                    "Health: RSSI {Rssi} dBm, {FreeHeap} bytes free (lowest {MinFreeHeap}), {Temperature} °C, up {Uptime} s.",
                    health.Rssi,
                    health.FreeHeapBytes,
                    health.MinFreeHeapBytes,
                    health.ChipTemperatureCelsius,
                    health.UptimeSeconds);
                UpdateBoot(deviceId, session, boot => boot with { FreeHeapBytes = health.FreeHeapBytes, MinFreeHeapBytes = health.MinFreeHeapBytes });
                break;
            case FirmwareStatus status:
                logger.LogInformation(
                    "Firmware: app {AppSha256}, bootloader {BootloaderSha256}{Trial}.",
                    status.AppSha256 ?? "unknown",
                    status.BootloaderSha256 ?? "unknown",
                    status.TrialSecondsLeft is { } left ? $", on trial for {left} s more" : string.Empty);
                var trialEndsAt = status.TrialSecondsLeft is { } seconds ? time.GetUtcNow().AddSeconds(seconds) : (DateTimeOffset?)null;
                UpdateBoot(deviceId, session, boot => boot with
                {
                    AppSha256 = status.AppSha256,
                    BootloaderSha256 = status.BootloaderSha256,
                    OnTrial = status.PendingVerify,
                    TrialEndsAt = trialEndsAt,
                });
                break;
            case StateReport:
                break;
            default:
                logger.LogDebug("Device sent an unexpected {Message}; ignored.", message.GetType().Name);
                break;
        }

        return Task.CompletedTask;
    }

    // Only while the session is the device's connection: an older socket's late message changes nothing.
    private void UpdateBoot(Id<Device> deviceId, DeviceSession session, Func<Contract.DeviceBoot, Contract.DeviceBoot> change)
    {
        lock (_lock)
        {
            if (_sessions.GetValueOrDefault(deviceId) == session && _boots.TryGetValue(deviceId, out var boot))
            {
                _boots[deviceId] = change(boot);
            }
        }
    }

    private static LogLevel LevelOf(DeviceLink.LogLevel level) =>
        level switch
        {
            DeviceLink.LogLevel.Error => LogLevel.Error,
            DeviceLink.LogLevel.Warn => LogLevel.Warning,
            DeviceLink.LogLevel.Info => LogLevel.Information,
            _ => LogLevel.Debug,
        };
}
