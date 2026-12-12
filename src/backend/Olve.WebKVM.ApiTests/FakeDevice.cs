using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Olve.WebKVM.ApiTests;

/// <summary>
/// A device on the device link, written from the contract's examples and the design doc rather than shared with the
/// service: its JSON is hand-written and its half of the setup key exchange is its own. It says hello, then answers
/// as a device would, in the background: the key exchange (it shows its confirmation code), the credential (it stores
/// it), a press (pressed, then its new state), a reset (ack), firmware (ack, progress per 16 KiB, verifying,
/// rebooting), a confirm or a reject of its image on trial (ack, then its <c>firmware-status</c>, or it closes the
/// socket as it restarts). Welcomed on a credential socket, it sends its <c>firmware-status</c>. Every message the
/// service sent is kept for the test to read, in order. Its state, log, serial and health lines go out when the test
/// sends them.
/// </summary>
public sealed class FakeDevice : IAsyncDisposable
{
    public const string Firmware = "0.1.0-test";

    /// <summary>The app image hash its <c>firmware-status</c> reports.</summary>
    public const string AppSha256 = "1111111111111111111111111111111111111111111111111111111111111111";

    /// <summary>The bootloader hash its <c>firmware-status</c> reports.</summary>
    public const string BootloaderSha256 = "2222222222222222222222222222222222222222222222222222222222222222";

    private const string BootId = "a1b2";
    private const int ProgressEvery = 16 * 1024;

    private readonly WebSocket _socket;
    private readonly string _firmware;
    private readonly Channel<JsonObject> _received = Channel.CreateUnbounded<JsonObject>();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(16);
    private readonly MemoryStream _image = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private uint _lastId;
    private byte[]? _commitment;
    private byte[]? _sealingKey;
    private uint? _firmwareOffer;
    private long _imageSize;
    private string? _imageSha256;

    private FakeDevice(WebSocket socket, string firmware, bool onTrial)
    {
        _socket = socket;
        _firmware = firmware;
        OnTrial = onTrial;
    }

    /// <summary>Whether its image is on trial: until a confirm.</summary>
    public bool OnTrial { get; private set; }

    /// <summary>Restarts into a checked image without reporting <c>rebooting</c>, as when the link drops just then.</summary>
    public bool DropsBeforeRebooting { get; set; }

    /// <summary>The 6-digit code its setup page shows, once the key exchange is done.</summary>
    public TaskCompletionSource<string> CodeShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once it stored a credential.</summary>
    public TaskCompletionSource Stored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the image once it received all of an offered firmware and checked its SHA-256.</summary>
    public TaskCompletionSource<byte[]> FirmwareReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? DeviceId { get; private set; }

    public byte[]? Credential { get; private set; }

    /// <summary><c>Authorization</c> for its next connect, once it has a credential.</summary>
    public string CredentialHeader => $"Device {Base64Url.EncodeToString(Credential!)}";

    /// <summary>The input it shows: it reports <c>state</c> after each press.</summary>
    public int Input { get; private set; } = 1;

    /// <summary>Completes once its socket is closed; <see cref="CloseStatus"/> says how.</summary>
    public Task Closed => _loop;

    public int? CloseStatus => (int?)_socket.CloseStatus;

    /// <summary>Connects with <paramref name="authorization"/> and says hello; it then answers in the background.</summary>
    public static async Task<FakeDevice> ConnectAsync(
        ApiTarget target,
        string authorization,
        CancellationToken cancellationToken,
        string firmware = Firmware,
        bool onTrial = false)
    {
        var device = new FakeDevice(await target.ConnectDeviceAsync(authorization, cancellationToken), firmware, onTrial);
        await device.SendAsync(new JsonObject
        {
            ["type"] = "hello",
            ["protocol"] = 1,
            ["firmware"] = firmware,
            ["chip"] = "esp32c3",
            ["bootId"] = BootId,
            ["resetReason"] = "powerOn",
            ["uptimeSeconds"] = 4,
            ["ota"] = new JsonObject { ["slot"] = onTrial ? "ota_1" : "ota_0", ["pendingVerify"] = onTrial },
            ["safeMode"] = false,
        });
        device._loop = Task.Run(device.RunAsync);
        return device;
    }

    /// <summary>
    /// A device that stored <paramref name="setUp"/>'s credential, connecting with it again: on its firmware, or after
    /// a restart on <paramref name="firmware"/>, on trial or not.
    /// </summary>
    public static async Task<FakeDevice> ReconnectAsync(
        ApiTarget target,
        FakeDevice setUp,
        CancellationToken cancellationToken,
        string? firmware = null,
        bool onTrial = false)
    {
        var device = await ConnectAsync(target, setUp.CredentialHeader, cancellationToken, firmware ?? setUp._firmware, onTrial);
        device.DeviceId = setUp.DeviceId;
        device.Credential = setUp.Credential;
        return device;
    }

    /// <summary>The next message of <paramref name="type"/> the service sent; others are skipped.</summary>
    public async Task<JsonObject> NextAsync(string type, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await _received.Reader.ReadAsync(cancellationToken);
            if ((string?)message["type"] == type)
            {
                return message;
            }
        }
    }

    /// <summary>Reports the switch on at <paramref name="input"/>.</summary>
    public Task ReportStateAsync(int input)
    {
        Input = input;
        return SendAsync(new JsonObject { ["type"] = "state", ["power"] = "on", ["input"] = input });
    }

    /// <summary>Sends lines of its own log (<c>log</c>), each a level, a tag and a text.</summary>
    public Task SendLogAsync(params (string Level, string Tag, string Text)[] lines) =>
        SendAsync(new JsonObject
        {
            ["type"] = "log",
            ["lines"] = new JsonArray([.. lines.Select((line, i) => (JsonNode)new JsonObject
            {
                ["uptimeSeconds"] = 10 + i,
                ["level"] = line.Level,
                ["tag"] = line.Tag,
                ["text"] = line.Text,
            })]),
        });

    /// <summary>Sends lines of the switch's serial log (<c>serial</c>), numbered from <paramref name="firstSeq"/>.</summary>
    public Task SendSerialAsync(int firstSeq, params string[] lines) =>
        SendAsync(new JsonObject
        {
            ["type"] = "serial",
            ["bootId"] = BootId,
            ["replay"] = false,
            ["lines"] = new JsonArray([.. lines.Select((text, i) => (JsonNode)new JsonObject { ["seq"] = firstSeq + i, ["text"] = text })]),
        });

    /// <summary>Sends its <c>health</c>, as it does every minute.</summary>
    public Task SendHealthAsync() =>
        SendAsync(new JsonObject
        {
            ["type"] = "health",
            ["rssi"] = -58,
            ["freeHeapBytes"] = 151552,
            ["minFreeHeapBytes"] = 98304,
            ["chipTemperatureCelsius"] = 41.5,
            ["uptimeSeconds"] = 3600,
        });

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test over", timeout.Token);
            }

            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            _socket.Abort();
        }
        finally
        {
            await _stop.CancelAsync();
            _socket.Dispose();
            _key.Dispose();
            _stop.Dispose();
        }
    }

    private async Task RunAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    if (_socket.State == WebSocketState.CloseReceived)
                    {
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, _stop.Token);
                    }

                    break;
                }

                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                {
                    continue;
                }

                var bytes = message.ToArray();
                message.SetLength(0);
                if (received.MessageType == WebSocketMessageType.Binary)
                {
                    await OnFirmwareFrameAsync(bytes);
                }
                else
                {
                    var json = JsonNode.Parse(bytes)!.AsObject();
                    await AnswerAsync(json);
                    _received.Writer.TryWrite(json);
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The service dropped the socket (the test host reports a send after its close as IOException), or the test is over.
        }
        finally
        {
            _received.Writer.TryComplete();
        }
    }

    private async Task AnswerAsync(JsonObject message)
    {
        var id = (uint)message["id"]!;
        switch ((string?)message["type"])
        {
            case "welcome" when !(bool)message["setup"]!:
                await SendFirmwareStatusAsync();
                break;
            case "firmware-confirm":
                var confirmed = OnTrial;
                OnTrial = false;
                await TrialAnswerAsync(id, confirmed);
                if (confirmed)
                {
                    await SendFirmwareStatusAsync();
                }

                break;
            case "firmware-reject":
                await TrialAnswerAsync(id, OnTrial);
                if (OnTrial)
                {
                    // It restarts into its old image.
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "restarting", CancellationToken.None);
                }

                break;
            case "setup-commit":
                _commitment = Base64Url.DecodeFromChars((string)message["commitment"]!);
                await SendAsync(new JsonObject
                {
                    ["type"] = "setup-key",
                    ["replyTo"] = id,
                    ["publicKey"] = Base64Url.EncodeToString(PublicKey(_key)),
                    ["nonce"] = Base64Url.EncodeToString(_nonce),
                });
                break;
            case "setup-reveal":
                Reveal(Base64Url.DecodeFromChars((string)message["publicKey"]!), Base64Url.DecodeFromChars((string)message["nonce"]!));
                break;
            case "credential":
                DeviceId = (string)message["deviceId"]!;
                Credential = Unseal(Base64Url.DecodeFromChars((string)message["sealed"]!), DeviceId);
                await SendAsync(new JsonObject { ["type"] = "ack", ["replyTo"] = id, ["ok"] = true });
                Stored.TrySetResult();
                break;
            case "press":
                var input = (int)message["input"]!;
                await SendAsync(new JsonObject { ["type"] = "pressed", ["replyTo"] = id, ["input"] = input });
                await ReportStateAsync(input);
                break;
            case "reset":
                await SendAsync(new JsonObject { ["type"] = "ack", ["replyTo"] = id, ["ok"] = true });
                break;
            case "firmware":
                _firmwareOffer = id;
                _imageSize = (long)message["sizeBytes"]!;
                _imageSha256 = (string)message["sha256"]!;
                await SendAsync(new JsonObject { ["type"] = "ack", ["replyTo"] = id, ["ok"] = true });
                break;
        }
    }

    // One frame: a 4-byte big-endian offset, then image bytes. Progress every 16 KiB keeps the service's window moving.
    private async Task OnFirmwareFrameAsync(byte[] frame)
    {
        var offset = BinaryPrimitives.ReadUInt32BigEndian(frame);
        if (offset != _image.Length)
        {
            throw new InvalidOperationException($"A firmware frame at {offset}, not {_image.Length}.");
        }

        var before = _image.Length;
        _image.Write(frame, 4, frame.Length - 4);
        if (_image.Length / ProgressEvery > before / ProgressEvery || _image.Length == _imageSize)
        {
            await ProgressAsync("receiving");
        }

        if (_image.Length == _imageSize)
        {
            await ProgressAsync("verifying");
            var image = _image.ToArray();
            var matches = Convert.ToHexStringLower(SHA256.HashData(image)) == _imageSha256;
            if (matches && DropsBeforeRebooting)
            {
                FirmwareReceived.TrySetResult(image);
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "restarting", CancellationToken.None);
                return;
            }

            await ProgressAsync(matches ? "rebooting" : "failed");
            if (matches)
            {
                FirmwareReceived.TrySetResult(image);
            }
            else
            {
                FirmwareReceived.TrySetException(new InvalidOperationException("The firmware's SHA-256 doesn't match its offer."));
            }
        }
    }

    private Task SendFirmwareStatusAsync() =>
        SendAsync(new JsonObject
        {
            ["type"] = "firmware-status",
            ["appSha256"] = AppSha256,
            ["bootloaderSha256"] = BootloaderSha256,
            ["pendingVerify"] = OnTrial,
            ["trialSecondsLeft"] = OnTrial ? 596 : null,
        });

    private Task TrialAnswerAsync(uint replyTo, bool ok) =>
        SendAsync(ok
            ? new JsonObject { ["type"] = "ack", ["replyTo"] = replyTo, ["ok"] = true }
            : new JsonObject { ["type"] = "ack", ["replyTo"] = replyTo, ["ok"] = false, ["reason"] = "the image is not on trial" });

    private Task ProgressAsync(string phase) =>
        SendAsync(new JsonObject
        {
            ["type"] = "firmware-progress",
            ["replyTo"] = _firmwareOffer,
            ["phase"] = phase,
            ["receivedBytes"] = _image.Length,
        });

    // The design's key exchange, the device's half: check the commitment, then the code and the sealing key.
    private void Reveal(byte[] servicePublicKey, byte[] serviceNonce)
    {
        if (!SHA256.HashData([.. servicePublicKey, .. serviceNonce]).AsSpan().SequenceEqual(_commitment!))
        {
            CodeShown.TrySetException(new InvalidOperationException("setup-reveal doesn't match setup-commit."));
            return;
        }

        using var service = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = servicePublicKey[1..33], Y = servicePublicKey[33..] },
        });
        var shared = _key.DeriveRawSecretAgreement(service.PublicKey);
        var devicePublicKey = PublicKey(_key);
        var digest = SHA256.HashData([.. "webkvm-setup-v1"u8, .. devicePublicKey, .. servicePublicKey, .. _nonce, .. serviceNonce]);
        _sealingKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, [.. _nonce, .. serviceNonce], "webkvm-credential-v1"u8.ToArray());
        CodeShown.TrySetResult((BinaryPrimitives.ReadUInt32BigEndian(digest) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture));
    }

    private byte[] Unseal(byte[] sealedCredential, string deviceId)
    {
        using var gcm = new AesGcm(_sealingKey!, 16);
        var credential = new byte[sealedCredential.Length - 12 - 16];
        gcm.Decrypt(sealedCredential[..12], sealedCredential[12..^16], sealedCredential[^16..], credential, Encoding.UTF8.GetBytes(deviceId));
        return credential;
    }

    private async Task SendAsync(JsonObject message)
    {
        await _send.WaitAsync();
        try
        {
            message["id"] = ++_lastId;
            await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }
        finally
        {
            _send.Release();
        }
    }

    private static byte[] PublicKey(ECDiffieHellman key)
    {
        var point = key.ExportParameters(includePrivateParameters: false).Q;
        return [0x04, .. point.X!, .. point.Y!];
    }
}
