using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace Olve.WebKVM.ApiTests;

// The device link (/device/link) and device setup, with fake devices (FakeDevice) over the real WebSocket. A test
// that opens the link runs in process, or where the target opts in with API_FAKE_DEVICES=1: tools/api-image.sh, and
// beta-test, which reaches beta's in-cluster Service (a deployment's public host doesn't route the link; its LAN host
// does). A fake device's switch presses only the fake. A test removes the switches it set up; the firmware transfer
// runs in process only, where the service ships a test image.
[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class DeviceLinkTests(ApiTarget target)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Link_WithoutADeviceCredentialOrSetupCode_Answers401_BeforeAnyUpgrade()
    {
        // The link is served on the LAN host only, so a deployment's public host may not route it.
        SkipUnlessFakeDevices();
        using var client = target.CreateClient();

        var none = await StatusAsync(client, null);
        var bearer = await StatusAsync(client, "Bearer not-a-device");
        var unknownDevice = await StatusAsync(client, $"Device {Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32))}");
        var unknownSetup = await StatusAsync(client, "Setup ZZZZ-ZZZZ");

        await Assert.That(new[] { none, bearer, unknownDevice, unknownSetup }).All().Satisfy(s => s.IsEqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Link_ValidSetupCode_ButNoWebSocket_Answers400()
    {
        SkipUnlessFakeDevices();
        using var client = target.CreateAuthenticatedClient();
        var setup = await CreateSetupAsync(client, NewKey());

        var status = await StatusAsync(target.CreateClient(), $"Setup {setup.SetupCode}");

        await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
        using var _ = await client.DeleteAsync($"/api/device-setups/{setup.Id}");
    }

    [Test]
    public async Task Setup_ConfirmedWithTheDevicesCode_MakesADeviceSwitch_ThatFollowsAndPressesThroughTheDevice()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (response, events) = await SseReader.OpenAsync(client, timeout.Token);
        using var __ = response;
        using var ___ = events;
        var key = NewKey();

        var issued = await CreateSetupAsync(client, key);
        await using var device = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode!.ToLowerInvariant()}", timeout.Token);
        var welcome = await device.NextAsync("welcome", timeout.Token);
        var code = await device.CodeShown.Task.WaitAsync(timeout.Token);
        var confirming = await GetSetupAsync(client, issued.Id);
        using var wrong = await client.PostJsonAsync($"/api/device-setups/{issued.Id}/confirm", new { code = WrongCode(code) });
        using var confirmed = await client.PostJsonAsync($"/api/device-setups/{issued.Id}/confirm", new { code });
        var ready = await confirmed.ReadAsync<DeviceSetupBody>();
        await device.Stored.Task.WaitAsync(timeout.Token);

        await Assert.That(issued.Status).IsEqualTo("waiting");
        await Assert.That(issued.SetupCode).Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$");
        await Assert.That(string.IsNullOrEmpty(issued.LinkHost)).IsFalse();
        await Assert.That(issued.AttemptsLeft).IsEqualTo(3);
        await Assert.That((bool)welcome["setup"]!).IsTrue();
        await Assert.That((int)welcome["protocol"]!).IsEqualTo(1);
        await Assert.That((uint)welcome["replyTo"]!).IsEqualTo(1u);
        await Assert.That(confirming.Status).IsEqualTo("confirming");
        await Assert.That(confirming.Device).IsEqualTo(new SetupDeviceBody("esp32c3", FakeDevice.Firmware));
        await Assert.That(confirming.SetupCode).IsNull();
        await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await wrong.ReadProblemsAsync()).Single().Message).IsEqualTo("That is not the code the device shows; 2 attempts left.");
        await Assert.That(ready.Status).IsEqualTo("ready");
        await Assert.That(ready.AttemptsLeft).IsEqualTo(2);
        var switchId = ready.SwitchId!.Value;
        await using var cleanup = new DeviceSwitch(client, switchId);

        var created = await GetSwitchAsync(client, switchId);
        await Assert.That(created.Key).IsEqualTo(key);
        await Assert.That(created.Connection).IsEqualTo(new ConnectionBody("device", null, Guid.Parse(device.DeviceId!), FakeDevice.Firmware, Updates(), false));

        await device.ReportStateAsync(2);
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == switchId && s.State == "on" && s.ActiveInput == 2, timeout.Token);
        using var posted = await client.PostJsonAsync($"/api/switches/{switchId}/requests", new { input = 3 });
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;
        var press = await device.NextAsync("press", timeout.Token);
        var done = await events.NextAsync<SwitchRequestBody>("switch-request", r => r.RequestId == requestId && r.Status is "done" or "failed", timeout.Token);

        await Assert.That((int)press["input"]!).IsEqualTo(3);
        await Assert.That(done.Status).IsEqualTo("done");
        await Assert.That((await GetSwitchAsync(client, switchId)).ActiveInput).IsEqualTo(3);
    }

    // Nothing reads the device's log through the API yet; what this checks is that the service takes each kind (in the
    // AOT binary too) and the link carries on: the state after them still arrives, and a press still goes through.
    [Test]
    public async Task ADevicesLogSerialAndHealthLines_AreTaken_AndTheLinkCarriesOn()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (device, switchId) = await SetUpAsync(client, timeout.Token);
        await using var _ = device;
        await using var cleanup = new DeviceSwitch(client, switchId);
        var (response, events) = await SseReader.OpenAsync(client, timeout.Token);
        using var __ = response;
        using var ___ = events;

        await device.SendLogAsync(("info", "link", "connected to the link host"), ("warn", "jp1", "SW low for 2.6 s: off"));
        await device.SendSerialAsync(41, "Routing Change Port1", @"EDID read \xFF\xFF\xFF\xFF\xFF\xFF");
        await device.SendHealthAsync();
        await device.ReportStateAsync(4);
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == switchId && s.State == "on" && s.ActiveInput == 4, timeout.Token);
        using var posted = await client.PostJsonAsync($"/api/switches/{switchId}/requests", new { input = 1 });
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;
        var done = await events.NextAsync<SwitchRequestBody>("switch-request", r => r.RequestId == requestId && r.Status is "done" or "failed", timeout.Token);

        await Assert.That(done.Status).IsEqualTo("done");
        await Assert.That(device.Closed.IsCompleted).IsFalse();
    }

    [Test]
    public async Task RemovingADeviceSwitch_RevokesItsDevice_WhichIsToldToReset_NowAndOnItsNextConnect()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (device, switchId) = await SetUpAsync(client, timeout.Token);
        await using var _ = device;

        using var deleted = await client.DeleteAsync($"/api/switches/{switchId}", timeout.Token);
        await device.NextAsync("reset", timeout.Token);
        await device.Closed.WaitAsync(timeout.Token);
        await using var again = await FakeDevice.ReconnectAsync(target, device, timeout.Token);
        var welcome = await again.NextAsync("welcome", timeout.Token);
        await again.NextAsync("reset", timeout.Token);

        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((bool)welcome["setup"]!).IsFalse();
    }

    [Test]
    public async Task AReconnectWithTheCredential_ReplacesTheOlderSocket_4004()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (first, switchId) = await SetUpAsync(client, timeout.Token);
        await using var _ = first;
        await using var cleanup = new DeviceSwitch(client, switchId);

        await using var second = await FakeDevice.ReconnectAsync(target, first, timeout.Token);
        var welcome = await second.NextAsync("welcome", timeout.Token);
        await first.Closed.WaitAsync(timeout.Token);

        await Assert.That((bool)welcome["setup"]!).IsFalse();
        await Assert.That(first.CloseStatus).IsEqualTo(4004);
    }

    [Test]
    public async Task ResetDevice_RevokesTheCredential_TellsTheDevice_AndTheSwitchNeedsSetup()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (device, switchId) = await SetUpAsync(client, timeout.Token);
        await using var _ = device;
        await using var cleanup = new DeviceSwitch(client, switchId);
        await using var espHome = await TestSwitch.CreateAsync(client);

        using var reset = await client.PostAsync($"/api/switches/{switchId}/device/reset", null, timeout.Token);
        await device.NextAsync("reset", timeout.Token);
        await device.Closed.WaitAsync(timeout.Token);
        using var notADevice = await client.PostAsync($"/api/switches/{espHome.Id}/device/reset", null, timeout.Token);

        await Assert.That(reset.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        await Assert.That((await GetSwitchAsync(client, switchId)).Connection.NeedsSetup).IsTrue();
        await Assert.That(notADevice.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task Setup_ThreeWrongCodes_CancelIt_AndCloseTheDevicesSocket_4003()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var issued = await CreateSetupAsync(client, NewKey());
        await using var device = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode}", timeout.Token);
        var wrong = WrongCode(await device.CodeShown.Task.WaitAsync(timeout.Token));

        List<string> messages = [];
        for (var i = 0; i < 3; i++)
        {
            using var answer = await client.PostJsonAsync($"/api/device-setups/{issued.Id}/confirm", new { code = wrong });
            await Assert.That(answer.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            messages.Add((await answer.ReadProblemsAsync()).Single().Message);
        }

        await device.Closed.WaitAsync(timeout.Token);

        await Assert.That(messages[2]).IsEqualTo("That is not the code the device shows, a third time: the setup is cancelled. Start again.");
        await Assert.That((await GetSetupAsync(client, issued.Id)).Status).IsEqualTo("cancelled");
        await Assert.That(device.CloseStatus).IsEqualTo(4003);
    }

    [Test]
    public async Task Setup_ASecondSocketWithTheSameCode_CancelsIt_AndClosesBoth_4003()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var issued = await CreateSetupAsync(client, NewKey());
        await using var first = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode}", timeout.Token);
        await first.CodeShown.Task.WaitAsync(timeout.Token);

        await using var second = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode}", timeout.Token);
        await Task.WhenAll(first.Closed, second.Closed).WaitAsync(timeout.Token);

        await Assert.That((await GetSetupAsync(client, issued.Id)).Status).IsEqualTo("cancelled");
        await Assert.That(first.CloseStatus).IsEqualTo(4003);
        await Assert.That(second.CloseStatus).IsEqualTo(4003);
    }

    [Test]
    public async Task Setup_Cancel_ClosesTheDevicesSocket_AndARepeatAnswers404()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var issued = await CreateSetupAsync(client, NewKey());
        await using var device = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode}", timeout.Token);
        await device.CodeShown.Task.WaitAsync(timeout.Token);

        using var cancelled = await client.DeleteAsync($"/api/device-setups/{issued.Id}", timeout.Token);
        using var again = await client.DeleteAsync($"/api/device-setups/{issued.Id}", timeout.Token);
        await device.Closed.WaitAsync(timeout.Token);
        using var confirm = await client.PostJsonAsync($"/api/device-setups/{issued.Id}/confirm", new { code = "123456" });

        await Assert.That(cancelled.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(device.CloseStatus).IsEqualTo(4003);
        await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task CreateSetup_TakenKey_409_UnknownSwitch_404_InvalidKey_400()
    {
        using var client = target.CreateAuthenticatedClient();
        await using var existing = await TestSwitch.CreateAsync(client);

        using var taken = await client.PostJsonAsync("/api/device-setups", Settings(existing.Key));
        using var unknown = await client.PostJsonAsync("/api/device-setups", Settings(NewKey(), Guid.NewGuid()));
        using var invalid = await client.PostJsonAsync("/api/device-setups", Settings("Not A Key"));

        await Assert.That(taken.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Setup_ForAnExistingSwitch_RelinksIt_KeepingItsId()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var espHome = await TestSwitch.CreateAsync(client);
        await using var cleanup = new DeviceSwitch(client, espHome.Id);

        var (device, switchId) = await SetUpAsync(client, timeout.Token, espHome.Key, espHome.Id);
        await using var _ = device;

        await Assert.That(switchId).IsEqualTo(espHome.Id);
        await Assert.That((await GetSwitchAsync(client, switchId)).Connection.Kind).IsEqualTo("device");
    }

    [Test]
    public async Task UpdateDevice_SendsTheShippedFirmware_InWindowsTheDeviceAcknowledges()
    {
        Skip.Unless(target.IsInProcess, "The service ships a test firmware image in process only.");
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (device, switchId) = await SetUpAsync(client, timeout.Token);
        await using var _ = device;
        await using var cleanup = new DeviceSwitch(client, switchId);

        using var update = await client.PostAsync($"/api/switches/{switchId}/device/update", null, timeout.Token);
        var offer = await device.NextAsync("firmware", timeout.Token);
        var image = await device.FirmwareReceived.Task.WaitAsync(timeout.Token);

        await Assert.That(update.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        await Assert.That((string)offer["version"]!).IsEqualTo(ApiFactory.FirmwareVersion);
        await Assert.That((long)offer["sizeBytes"]!).IsEqualTo(ApiFactory.FirmwareImage.Length);
        await Assert.That(image).IsEquivalentTo(ApiFactory.FirmwareImage);
    }

    [Test]
    public async Task UpdateDevice_EspHomeSwitch_Or_NothingNewerShipped_Answers409()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        await using var espHome = await TestSwitch.CreateAsync(client);
        var (device, switchId) = await SetUpAsync(client, timeout.Token, firmware: ApiFactory.FirmwareVersion);
        await using var _ = device;
        await using var cleanup = new DeviceSwitch(client, switchId);

        using var notADevice = await client.PostAsync($"/api/switches/{espHome.Id}/device/update", null, timeout.Token);
        using var upToDate = await client.PostAsync($"/api/switches/{switchId}/device/update", null, timeout.Token);

        await Assert.That(notADevice.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(upToDate.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await GetSwitchAsync(client, switchId)).Connection.UpdateAvailable).IsNull();
    }

    [Test]
    public async Task UpdateDevice_TheDeviceBackOnTrial_IsConfirmed()
    {
        Skip.Unless(target.IsInProcess, "The service ships a test firmware image in process only.");
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        await using var device = await UpdateAndRestartAsync(client, setUp, switchId, hold: false, timeout.Token);

        var confirm = await device.NextAsync("firmware-confirm", timeout.Token);
        var status = await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "confirmed" && s.Boot?.OnTrial == false, timeout.Token);

        await Assert.That(confirm).IsNotNull();
        await Assert.That(device.OnTrial).IsFalse();
        await Assert.That(status.Firmware).IsEqualTo(ApiFactory.FirmwareVersion);
        await Assert.That(status.Update!.Hold).IsFalse();
        await Assert.That(status.Boot!.AppSha256).IsEqualTo(FakeDevice.AppSha256);
        await Assert.That(status.Boot.BootloaderSha256).IsEqualTo(FakeDevice.BootloaderSha256);
        await Assert.That(status.Boot.Slot).IsEqualTo("ota_1");
        await Assert.That(status.Boot.TrialEndsAt).IsNull();
    }

    [Test]
    public async Task UpdateDevice_Held_StaysOnTrial_UntilRejected_AndAnotherUpdateWaits409()
    {
        Skip.Unless(target.IsInProcess, "The service ships a test firmware image in process only.");
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        await using var device = await UpdateAndRestartAsync(client, setUp, switchId, hold: true, timeout.Token);

        var onTrial = await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "trial" && s.Boot?.TrialEndsAt is not null, timeout.Token);
        using var again = await client.PostAsync($"/api/switches/{switchId}/device/update", null, timeout.Token);
        using var rejected = await client.PostAsync($"/api/switches/{switchId}/device/reject", null, timeout.Token);
        await device.Closed.WaitAsync(timeout.Token);
        var after = await GetDeviceAsync(client, switchId);

        await Assert.That(onTrial.Update!.Hold).IsTrue();
        await Assert.That(onTrial.Boot!.OnTrial).IsTrue();
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        await Assert.That(after.Update!.Phase).IsEqualTo("rejected");
    }

    [Test]
    public async Task UpdateDevice_TheDeviceBackOnItsOldImage_IsRolledBack()
    {
        Skip.Unless(target.IsInProcess, "The service ships a test firmware image in process only.");
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        await using var device = await UpdateAndRestartAsync(client, setUp, switchId, hold: true, timeout.Token, cameBackOn: FakeDevice.Firmware);

        var status = await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "rolledBack", timeout.Token);

        await Assert.That(status.Firmware).IsEqualTo(FakeDevice.Firmware);
        await Assert.That(status.Update!.Reason).IsEqualTo($"the device came back on {FakeDevice.Firmware}");
    }

    [Test]
    public async Task UpdateDevice_Held_TheLinkDroppingBeforeRebooting_StillHoldsTheImageOnTrial()
    {
        Skip.Unless(target.IsInProcess, "The service ships a test firmware image in process only.");
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        setUp.DropsBeforeRebooting = true;

        using var update = await client.PostAsync($"/api/switches/{switchId}/device/update?hold=true", null, timeout.Token);
        await setUp.FirmwareReceived.Task.WaitAsync(timeout.Token);
        await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "failed", timeout.Token);
        await setUp.DisposeAsync();
        await using var device = await FakeDevice.ReconnectAsync(target, setUp, timeout.Token, ApiFactory.FirmwareVersion, onTrial: true);
        var status = await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "trial" && s.Boot?.TrialEndsAt is not null, timeout.Token);
        await device.SendHealthAsync();
        await WaitForDeviceAsync(client, switchId, s => s.Boot?.MinFreeHeapBytes is not null, timeout.Token);

        await Assert.That(status.Boot!.OnTrial).IsTrue();
        await Assert.That(device.OnTrial).IsTrue();
    }

    [Test]
    public async Task Setup_OfADeviceOnTrial_ConfirmsItsImage_OnceItStoredItsCredential()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (device, switchId) = await SetUpAsync(client, timeout.Token, onTrial: true);
        await using var _ = device;
        await using var cleanup = new DeviceSwitch(client, switchId);

        await device.NextAsync("firmware-confirm", timeout.Token);
        var status = await WaitForDeviceAsync(client, switchId, s => s.Boot?.OnTrial == false, timeout.Token);

        await Assert.That(device.OnTrial).IsFalse();
        await Assert.That(status.Update).IsNull();
    }

    [Test]
    public async Task ADeviceOnTrial_ThatNoUpdateHolds_IsConfirmed()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        await setUp.DisposeAsync();
        await using var device = await FakeDevice.ReconnectAsync(target, setUp, timeout.Token, "0.2.0-test", onTrial: true);

        await device.NextAsync("firmware-confirm", timeout.Token);
        var status = await WaitForDeviceAsync(client, switchId, s => s.Boot?.OnTrial == false, timeout.Token);

        await Assert.That(status.Firmware).IsEqualTo("0.2.0-test");
        await Assert.That(status.Update).IsNull();
    }

    [Test]
    public async Task ConfirmOrReject_WithoutATrial_Answer409_AndGetDevice_ShowsTheBootAndHealth()
    {
        SkipUnlessFakeDevices();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        await using var espHome = await TestSwitch.CreateAsync(client);
        var (setUp, switchId) = await SetUpAsync(client, timeout.Token);
        await using var cleanup = new DeviceSwitch(client, switchId);
        await setUp.DisposeAsync();
        await using var device = await FakeDevice.ReconnectAsync(target, setUp, timeout.Token);
        await device.SendHealthAsync();

        var status = await WaitForDeviceAsync(client, switchId, s => s.Boot?.MinFreeHeapBytes is not null && s.Boot.AppSha256 is not null, timeout.Token);
        using var confirm = await client.PostAsync($"/api/switches/{switchId}/device/confirm", null, timeout.Token);
        using var reject = await client.PostAsync($"/api/switches/{switchId}/device/reject", null, timeout.Token);
        using var notADevice = await client.GetAsync($"/api/switches/{espHome.Id}/device", timeout.Token);

        await Assert.That(status.Connected).IsTrue();
        await Assert.That(status.Boot!.ResetReason).IsEqualTo("powerOn");
        await Assert.That(status.Boot.OnTrial).IsFalse();
        await Assert.That(status.Boot.FreeHeapBytes).IsEqualTo(151552u);
        await Assert.That(status.Boot.MinFreeHeapBytes).IsEqualTo(98304u);
        await Assert.That(status.Update).IsNull();
        await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(reject.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(notADevice.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    // Updates the set-up device, which restarts: it comes back with its credential on the shipped image, on trial, or
    // on `cameBackOn` (its old image) when the new one didn't stick.
    private async Task<FakeDevice> UpdateAndRestartAsync(
        HttpClient client,
        FakeDevice setUp,
        Guid switchId,
        bool hold,
        CancellationToken cancellationToken,
        string? cameBackOn = null)
    {
        using var update = await client.PostAsync($"/api/switches/{switchId}/device/update{(hold ? "?hold=true" : string.Empty)}", null, cancellationToken);
        await Assert.That(update.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
        await setUp.FirmwareReceived.Task.WaitAsync(cancellationToken);
        await WaitForDeviceAsync(client, switchId, s => s.Update?.Phase == "rebooting", cancellationToken);
        await setUp.DisposeAsync();
        return cameBackOn is null
            ? await FakeDevice.ReconnectAsync(target, setUp, cancellationToken, ApiFactory.FirmwareVersion, onTrial: true)
            : await FakeDevice.ReconnectAsync(target, setUp, cancellationToken, cameBackOn);
    }

    private static async Task<DeviceStatusBody> GetDeviceAsync(HttpClient client, Guid switchId)
    {
        using var response = await client.GetAsync($"/api/switches/{switchId}/device");
        return await response.ReadAsync<DeviceStatusBody>();
    }

    // The device's status once it matches: the service takes the device's messages in the background.
    private static async Task<DeviceStatusBody> WaitForDeviceAsync(HttpClient client, Guid switchId, Func<DeviceStatusBody, bool> done, CancellationToken cancellationToken)
    {
        while (true)
        {
            var status = await GetDeviceAsync(client, switchId);
            if (done(status))
            {
                return status;
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    private void SkipUnlessFakeDevices() =>
        Skip.Unless(target.FakeDevices, $"Sets up fake devices: runs in process, or with {ApiTarget.FakeDevicesVariable}=1.");

    // The shipped version in process; none shipped elsewhere.
    private string? Updates() => target.IsInProcess ? ApiFactory.FirmwareVersion : null;

    private static string NewKey() => TestSwitch.NewKey();

    private static object Settings(string key, Guid? switchId = null) =>
        switchId is { } id
            ? new { key, name = "API test device", inputCount = 4, readsState = true, switchId = id }
            : new { key, name = "API test device", inputCount = 4, readsState = true };

    private static string WrongCode(string code) => ((int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) + 1) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string? authorization)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/device/link");
        if (authorization is not null)
        {
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<DeviceSetupBody> CreateSetupAsync(HttpClient client, string key, Guid? switchId = null)
    {
        using var response = await client.PostJsonAsync("/api/device-setups", Settings(key, switchId));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var created = await response.ReadAsync<DeviceSetupBody>();
        await Assert.That(response.Headers.Location?.OriginalString).IsEqualTo($"/api/device-setups/{created.Id}");
        return created;
    }

    private static async Task<DeviceSetupBody> GetSetupAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/api/device-setups/{id}");
        return await response.ReadAsync<DeviceSetupBody>();
    }

    private static async Task<SwitchBody> GetSwitchAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/api/switches/{id}");
        return await response.ReadAsync<SwitchBody>();
    }

    // A device set up and confirmed: its switch, and the device on its own socket.
    private async Task<(FakeDevice Device, Guid SwitchId)> SetUpAsync(
        HttpClient client,
        CancellationToken cancellationToken,
        string? key = null,
        Guid? switchId = null,
        string firmware = FakeDevice.Firmware,
        bool onTrial = false)
    {
        var issued = await CreateSetupAsync(client, key ?? NewKey(), switchId);
        var device = await FakeDevice.ConnectAsync(target, $"Setup {issued.SetupCode}", cancellationToken, firmware, onTrial);
        var code = await device.CodeShown.Task.WaitAsync(cancellationToken);
        using var confirmed = await client.PostJsonAsync($"/api/device-setups/{issued.Id}/confirm", new { code });
        var ready = await confirmed.ReadAsync<DeviceSetupBody>();
        await device.Stored.Task.WaitAsync(cancellationToken);
        return (device, ready.SwitchId!.Value);
    }

    // Removes a switch a test made through device setup (or relinked), whatever the test did to it.
    private sealed class DeviceSwitch(HttpClient client, Guid id) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var _ = await client.DeleteAsync($"/api/switches/{id}");
        }
    }
}
