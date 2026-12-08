using System.Buffers.Text;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.DeviceLink;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

/// <summary>
/// Device setups (<c>/api/device-setups</c>), in memory: the setup code issued, the socket of the device that connected
/// with it, the key exchange and the confirmation that makes the device's credential and its switch. The setup's store
/// holds what the API shows; its code, socket and keys stay here and are never logged. Every change of a setup goes
/// through the store, which <c>/api/events</c> follows (<c>device-setup</c>).
/// </summary>
public sealed class DeviceSetups(
    EntityStore<DeviceSetup> store,
    EntityStore<Device> devices,
    EntityStore<KvmSwitch> switches,
    SwitchCatalog catalog,
    DeviceHub hub,
    DeviceSettings settings,
    TimeProvider time,
    ILogger<DeviceSetups> logger) : IDisposable
{
    /// <summary>Wrong confirmation codes allowed; the last one cancels the setup.</summary>
    public const int Attempts = 3;

    /// <summary>How long the owner has to type the confirmation code once the device connected.</summary>
    public static readonly TimeSpan ConfirmWindow = TimeSpan.FromMinutes(5);

    /// <summary>How long a finished setup (ready, cancelled, expired) stays readable.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    /// <summary>How long the device has for its <c>setup-key</c>, and for its <c>ack</c> of the credential.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private static readonly WebSocketCloseStatus Cancelled = (WebSocketCloseStatus)(int)CloseCode.SetupCancelled;
    private static readonly WebSocketCloseStatus Refused = (WebSocketCloseStatus)(int)CloseCode.CredentialRefused;

    private readonly Lock _lock = new();
    private readonly Dictionary<Id<DeviceSetup>, OpenSetup> _open = [];
    private readonly Dictionary<Id<DeviceSetup>, DateTimeOffset> _finished = [];
    private bool _disposed;

    /// <summary>
    /// Issues a setup code for a device to control the switch <paramref name="requested"/> describes. A
    /// <see cref="NotFoundProblem"/> for an unknown <c>switchId</c>, a <see cref="KeyTakenProblem"/> when another switch
    /// has the key, any other problem for an invalid field.
    /// </summary>
    public Result<IssuedSetup> Create(Contract.DeviceSetupSettings requested)
    {
        if (SwitchMapping.CheckKey(requested.Key).TryPickProblems(out var invalid))
        {
            return invalid;
        }

        lock (_lock)
        {
            var now = time.GetUtcNow();
            Sweep(now);
            if (requested.SwitchId is { } switchId && !switches.Contains(switchId))
            {
                return SwitchCatalog.NotFound(switchId);
            }

            if (!catalog.IsKeyFree(requested.Key, requested.SwitchId))
            {
                return new KeyTakenProblem(requested.Key);
            }

            var code = SetupCodes.New();
            var setup = new DeviceSetup(
                Id.New<DeviceSetup>(),
                requested.Key,
                requested.Name,
                requested.InputCount,
                requested.ReadsState,
                requested.SwitchId,
                DeviceSetupStatus.Waiting,
                now + settings.SetupCodeLifetime,
                null,
                Attempts);
            var open = new OpenSetup(Encoding.ASCII.GetBytes(code));
            open.Expiry = time.CreateTimer(_ => Expire(setup.Id), null, settings.SetupCodeLifetime, Timeout.InfiniteTimeSpan);
            _open[setup.Id] = open;
            store.Set(setup);
            logger.LogInformation("Device setup {SetupId} for switch {Key} issued its setup code.", setup.Id.Value.Value, setup.Key);
            return new IssuedSetup(setup, code);
        }
    }

    /// <summary>The setup, while it is open or within <see cref="Retention"/> of finishing; null otherwise.</summary>
    public DeviceSetup? Get(Id<DeviceSetup> id)
    {
        lock (_lock)
        {
            Sweep(time.GetUtcNow());
            return store.TryGet(id, out var setup) ? setup : null;
        }
    }

    /// <summary>The open setup whose code is <paramref name="code"/> (normalized), compared in constant time; null if none.</summary>
    public Id<DeviceSetup>? FindByCode(string code)
    {
        var typed = Encoding.ASCII.GetBytes(code);
        Id<DeviceSetup>? found = null;
        lock (_lock)
        {
            foreach (var (id, open) in _open)
            {
                if (CryptographicOperations.FixedTimeEquals(typed, open.Code))
                {
                    found = id;
                }
            }
        }

        return found;
    }

    /// <summary>
    /// A device connected with the setup's code and said hello: the setup becomes <c>confirming</c> and the key exchange
    /// starts, in the background so the socket's reads run meanwhile. A second socket with the same code cancels the
    /// setup and closes both (4003): the code may have leaked.
    /// </summary>
    public async Task AttachAsync(Id<DeviceSetup> id, DeviceSession session, CancellationToken cancellationToken)
    {
        var hello = session.Hello!;
        DeviceSession? first = null;
        OpenSetup? attached = null;
        lock (_lock)
        {
            if (_open.TryGetValue(id, out var open) && store.TryGet(id, out var setup) && setup is not null)
            {
                if (open.Session is not null)
                {
                    first = open.Session;
                    Finish(id, setup with { Status = DeviceSetupStatus.Cancelled });
                }
                else
                {
                    open.Session = session;
                    open.Expiry?.Change(ConfirmWindow, Timeout.InfiniteTimeSpan);
                    store.Set(setup with
                    {
                        Status = DeviceSetupStatus.Confirming,
                        Device = new SetupDeviceInfo(hello.Chip, hello.Firmware),
                        ExpiresAt = time.GetUtcNow() + ConfirmWindow,
                    });
                    attached = open;
                }
            }
        }

        if (attached is null)
        {
            if (first is not null)
            {
                logger.LogWarning("A second device connected with the code of device setup {SetupId}: the setup is cancelled.", id.Value.Value);
                _ = first.CloseAsync(Cancelled, "a second device used the setup code");
            }

            await session.CloseAsync(Cancelled, first is null ? "the setup is over" : "a second device used the setup code");
            return;
        }

        logger.LogInformation(
            "Device setup {SetupId}: a {Chip} on firmware {Firmware} connected.",
            id.Value.Value,
            hello.Chip,
            hello.Firmware);
        session.OnMessage = message =>
        {
            logger.LogDebug("Device setup {SetupId}: the device sent {Message} before it was confirmed; ignored.", id.Value.Value, message.GetType().Name);
            return Task.CompletedTask;
        };
        await session.SendAsync(mid => new Welcome { Id = mid, ReplyTo = hello.Id, Protocol = DeviceSession.Protocol, Setup = true }, cancellationToken);
        _ = ExchangeAsync(id, attached, session);
    }

    /// <summary>
    /// Confirms the device with the code its setup page shows. A match sends the device its credential and, once it
    /// stored it, creates the switch (or re-links <c>switchId</c>, revoking its old device): the setup is <c>ready</c>
    /// and the socket becomes the device's own. A <see cref="NotFoundProblem"/> for an unknown setup, a
    /// <see cref="WrongCodeProblem"/> for a wrong code (the last one cancels), a <see cref="SetupConflictProblem"/> or
    /// <see cref="KeyTakenProblem"/> when the setup can't be confirmed now.
    /// </summary>
    public async Task<Result<DeviceSetup>> ConfirmAsync(Id<DeviceSetup> id, string code)
    {
        DeviceSetup setup;
        OpenSetup open;
        SetupDerivation derivation;
        DeviceSession session;
        DeviceSession? cancelled = null;
        int? attemptsLeft = null;
        lock (_lock)
        {
            Sweep(time.GetUtcNow());
            if (!store.TryGet(id, out var found) || found is null)
            {
                return NotFound(id);
            }

            if (!_open.TryGetValue(id, out var current) || found.Status != DeviceSetupStatus.Confirming)
            {
                return new SetupConflictProblem("Device setup '{0}' is {1}, not confirming.", id.Value.Value, found.Status.ToString().ToLowerInvariant());
            }

            if (current.Confirming)
            {
                return new SetupConflictProblem("Device setup '{0}' is being confirmed already.", id.Value.Value);
            }

            if (current.Session is not { } connected || connected.Closed.IsCompleted)
            {
                return new SetupConflictProblem(
                    "The device of setup '{0}' is no longer connected; it reconnects with the setup code, which cancels the setup. Cancel it and start again.",
                    id.Value.Value);
            }

            if (current.Derivation is not { } derived)
            {
                return new SetupConflictProblem("The device of setup '{0}' hasn't finished the key exchange; try again in a moment.", id.Value.Value);
            }

            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code), Encoding.ASCII.GetBytes(derived.ConfirmationCode)))
            {
                attemptsLeft = found.AttemptsLeft - 1;
                if (attemptsLeft == 0)
                {
                    cancelled = connected;
                    Finish(id, found with { Status = DeviceSetupStatus.Cancelled, AttemptsLeft = 0 });
                }
                else
                {
                    store.Set(found with { AttemptsLeft = attemptsLeft.Value });
                }
            }
            else
            {
                current.Confirming = true;
            }

            setup = found;
            open = current;
            derivation = derived;
            session = connected;
        }

        if (attemptsLeft is { } left)
        {
            logger.LogInformation("Device setup {SetupId}: a wrong confirmation code; {Left} attempts left.", id.Value.Value, left);
            if (cancelled is not null)
            {
                await cancelled.CloseAsync(Cancelled, "wrong confirmation code");
            }

            return new WrongCodeProblem(left);
        }

        try
        {
            return await CompleteAsync(setup, derivation, session);
        }
        finally
        {
            lock (_lock)
            {
                open.Confirming = false;
            }

            // It may have expired while the device answered.
            if (time.GetUtcNow() >= setup.ExpiresAt)
            {
                Expire(id);
            }
        }
    }

    /// <summary>Cancels an open setup and closes its device's socket (4003); a <see cref="NotFoundProblem"/> when none is open.</summary>
    public Result Cancel(Id<DeviceSetup> id)
    {
        DeviceSession? session;
        lock (_lock)
        {
            if (!_open.TryGetValue(id, out var open) || !store.TryGet(id, out var setup) || setup is null)
            {
                return NotFound(id);
            }

            session = open.Session;
            Finish(id, setup with { Status = DeviceSetupStatus.Cancelled });
        }

        logger.LogInformation("Device setup {SetupId} cancelled.", id.Value.Value);
        if (session is not null)
        {
            _ = session.CloseAsync(Cancelled, "setup cancelled");
        }

        return Result.Success();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var open in _open.Values)
            {
                open.Expiry?.Dispose();
                open.Keys?.Dispose();
            }
        }
    }

    private static NotFoundProblem NotFound(Id<DeviceSetup> id) => new("Device setup '{0}' was not found.", id.Value.Value);

    // commit → setup-key → reveal; the derivation waits for the confirmation code. A device that doesn't answer, or
    // sends a key that isn't one, ends the setup: cancelled.
    private async Task ExchangeAsync(Id<DeviceSetup> id, OpenSetup open, DeviceSession session)
    {
        var keys = SetupKeyExchange.Create();
        lock (_lock)
        {
            open.Keys = keys;
        }

        string? failure;
        try
        {
            var answer = await session.RequestAsync(
                mid => new SetupCommit { Id = mid, Commitment = Base64Url.EncodeToString(keys.Commitment) },
                AnswerTimeout,
                CancellationToken.None);
            if (answer.TryPickProblems(out var problems, out var message))
            {
                failure = $"no setup-key: {problems.First().FormattedMessage}";
            }
            else if (message is not SetupKey key)
            {
                failure = $"it answered setup-commit with {message.GetType().Name}";
            }
            else if (Decode(key.PublicKey) is not { } devicePublicKey || Decode(key.Nonce) is not { } deviceNonce
                || keys.Derive(devicePublicKey, deviceNonce) is not { } derivation)
            {
                failure = "its setup-key isn't a P-256 key and a 16-byte nonce";
            }
            else
            {
                // Kept before the reveal goes out: once the device shows its code, a confirmation finds it.
                lock (_lock)
                {
                    if (_open.TryGetValue(id, out var current) && current == open && open.Session == session)
                    {
                        open.Derivation = derivation;
                    }
                }

                await session.SendAsync(
                    mid => new SetupReveal
                    {
                        Id = mid,
                        ReplyTo = key.Id,
                        PublicKey = Base64Url.EncodeToString(keys.PublicKey),
                        Nonce = Base64Url.EncodeToString(keys.Nonce),
                    },
                    CancellationToken.None);
                logger.LogInformation("Device setup {SetupId}: key exchange done; the device shows its confirmation code.", id.Value.Value);
                failure = null;
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            failure = "its link closed";
        }
        finally
        {
            lock (_lock)
            {
                open.Keys = null;
            }

            keys.Dispose();
        }

        if (failure is not null)
        {
            logger.LogWarning("Device setup {SetupId}: the key exchange failed ({Reason}); the setup is cancelled.", id.Value.Value, failure);
            var stillOpen = false;
            lock (_lock)
            {
                if (_open.TryGetValue(id, out var current) && current == open && store.TryGet(id, out var setup) && setup is not null)
                {
                    Finish(id, setup with { Status = DeviceSetupStatus.Cancelled });
                    stillOpen = true;
                }
            }

            if (stillOpen)
            {
                await session.CloseAsync(Cancelled, "key exchange failed");
            }
        }
    }

    private async Task<Result<DeviceSetup>> CompleteAsync(DeviceSetup setup, SetupDerivation derivation, DeviceSession session)
    {
        if (!catalog.IsKeyFree(setup.Key, setup.SwitchId))
        {
            return new KeyTakenProblem(setup.Key);
        }

        if (setup.SwitchId is { } existing && !switches.Contains(existing))
        {
            return new SetupConflictProblem("Switch '{0}', which setup '{1}' was for, was removed meanwhile. Cancel the setup and start again.", existing.Value.Value, setup.Id.Value.Value);
        }

        var hello = session.Hello!;
        var switchId = setup.SwitchId ?? Id.New<KvmSwitch>();
        var device = new Device(Id.New<Device>(), switchId, string.Empty, hello.Firmware, time.GetUtcNow(), null);
        var deviceId = device.Id.Value.Value.ToString("D");
        var credential = DeviceCredentials.New();
        Result<DeviceMessage> answer;
        try
        {
            // Stored before it is sent: a device that keeps its credential always has its record.
            device = device with { CredentialHash = DeviceCredentials.Hash(credential) };
            devices.Set(device);
            var sealedCredential = SetupCrypto.Seal(derivation.SealingKey, deviceId, credential, RandomNumberGenerator.GetBytes(SetupCrypto.GcmNonceLength));
            answer = await session.RequestAsync(
                mid => new Credential { Id = mid, DeviceId = deviceId, Sealed = Base64Url.EncodeToString(sealedCredential) },
                AnswerTimeout,
                CancellationToken.None);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credential);
        }

        var stored = !answer.TryPickProblems(out var problems, out var message) && message is Ack { Ok: true };
        bool stillOpen;
        lock (_lock)
        {
            stillOpen = _open.ContainsKey(setup.Id);
        }

        if (!stored || !stillOpen)
        {
            devices.Set(device with { RevokedAt = time.GetUtcNow() });
            var reason = !stillOpen ? "the setup was cancelled meanwhile"
                : problems is not null ? problems.First().FormattedMessage
                : message is Ack refused ? refused.Reason ?? "it refused it"
                : $"it answered with {message?.GetType().Name}";
            logger.LogWarning("Device setup {SetupId}: the device didn't store its credential ({Reason}).", setup.Id.Value.Value, reason);
            FinishCancelled(setup.Id);
            await session.CloseAsync(Cancelled, "credential not stored");
            return new SetupConflictProblem("The device of setup '{0}' didn't store its credential: {1} The setup is cancelled.", setup.Id.Value.Value, reason);
        }

        DeviceConnection? replaced = null;
        var connection = new DeviceConnection(device.Id);
        var linked = setup.SwitchId is null
            ? catalog.Add(new KvmSwitch(switchId, setup.Key, setup.Name, setup.InputCount, connection, setup.ReadsState))
            : catalog.Change(switchId, current =>
            {
                replaced = current.Connection as DeviceConnection;
                return current with
                {
                    Key = setup.Key,
                    Name = setup.Name,
                    InputCount = setup.InputCount,
                    ReadsState = setup.ReadsState,
                    Connection = connection,
                };
            });
        if (linked.TryPickProblems(out var notLinked))
        {
            devices.Set(device with { RevokedAt = time.GetUtcNow() });
            logger.LogWarning("Device setup {SetupId}: its switch couldn't be saved ({Reason}).", setup.Id.Value.Value, notLinked.First().FormattedMessage);
            FinishCancelled(setup.Id);
            await session.CloseAsync(Refused, "switch not saved");
            return notLinked;
        }

        if (replaced is not null && replaced.DeviceId != device.Id)
        {
            hub.Revoke(replaced.DeviceId);
        }

        DeviceSetup ready;
        lock (_lock)
        {
            ready = setup with { Status = DeviceSetupStatus.Ready, SwitchId = switchId };
            if (store.TryGet(setup.Id, out var current) && current is not null)
            {
                ready = current with { Status = DeviceSetupStatus.Ready, SwitchId = switchId };
            }

            Finish(setup.Id, ready);
        }

        hub.Adopt(device.Id, session);
        logger.LogInformation("Device setup {SetupId} is ready: device {DeviceId} controls switch {Key}.", setup.Id.Value.Value, deviceId, setup.Key);
        return ready;
    }

    private void FinishCancelled(Id<DeviceSetup> id)
    {
        lock (_lock)
        {
            if (_open.ContainsKey(id) && store.TryGet(id, out var setup) && setup is not null)
            {
                Finish(id, setup with { Status = DeviceSetupStatus.Cancelled });
            }
        }
    }

    // Closes an open setup that wasn't confirmed in time: 4001, its setup code no longer counts. One being confirmed
    // is left to its confirmation, which checks again once done.
    private void Expire(Id<DeviceSetup> id)
    {
        DeviceSession? session;
        lock (_lock)
        {
            if (_disposed || !_open.TryGetValue(id, out var open) || open.Confirming || !store.TryGet(id, out var setup) || setup is null)
            {
                return;
            }

            session = open.Session;
            Finish(id, setup with { Status = DeviceSetupStatus.Expired });
        }

        logger.LogInformation("Device setup {SetupId} expired.", id.Value.Value);
        if (session is not null)
        {
            _ = session.CloseAsync(Refused, "setup expired");
        }
    }

    // Under _lock.
    private void Finish(Id<DeviceSetup> id, DeviceSetup finished)
    {
        if (_open.Remove(id, out var open))
        {
            open.Expiry?.Dispose();
        }

        _finished[id] = time.GetUtcNow();
        store.Set(finished);
    }

    // Forgets setups finished more than Retention ago. Under _lock.
    private void Sweep(DateTimeOffset now)
    {
        foreach (var (id, at) in _finished.ToList())
        {
            if (now - at > Retention)
            {
                _finished.Remove(id);
                _ = store.Delete(id);
            }
        }
    }

    private static byte[]? Decode(string value)
    {
        try
        {
            return Base64Url.DecodeFromChars(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed class OpenSetup(byte[] code)
    {
        public byte[] Code { get; } = code;

        public ITimer? Expiry { get; set; }

        public DeviceSession? Session { get; set; }

        public SetupKeyExchange? Keys { get; set; }

        public SetupDerivation? Derivation { get; set; }

        public bool Confirming { get; set; }
    }
}

/// <summary>A new setup and its setup code, which only <c>POST /api/device-setups</c> answers.</summary>
public sealed record IssuedSetup(DeviceSetup Setup, string Code);

/// <summary>A wrong confirmation code: the API answers 400 with the attempts left.</summary>
public sealed class WrongCodeProblem(int attemptsLeft) : ResultProblem(
    attemptsLeft > 0
        ? "That is not the code the device shows; {0} attempts left."
        : "That is not the code the device shows, a third time: the setup is cancelled. Start again.",
    attemptsLeft)
{
    public int AttemptsLeft { get; } = attemptsLeft;
}

/// <summary>The setup can't be confirmed now: the API answers 409.</summary>
public sealed class SetupConflictProblem(string message, params object[] args) : ResultProblem(message, args);
