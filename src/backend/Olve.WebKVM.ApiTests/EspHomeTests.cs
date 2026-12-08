using System.Net;

namespace Olve.WebKVM.ApiTests;

// The ESPHome driver end to end, through the API: a switch whose XIAO is a fake ESPHome web server on a real socket
// (FakeXiao), on a service that runs the ESPHome driver with the fake's credentials (EspHomeTarget). The driver's own
// edge cases are unit tests (EspHomeKvmDriverTests); these check the service wired to it.
[ClassDataSource<EspHomeTarget>(Shared = SharedType.PerTestSession)]
public class EspHomeTests(EspHomeTarget target)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Test]
    public async Task AnEspHomeSwitch_FollowsItsXiaosActiveInput_OverTheEventStream_WithBasicAuth()
    {
        target.SkipUnlessAvailable();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (response, events) = await SseReader.OpenAsync(client, timeout.Token);
        using var _ = response;
        using var __ = events;
        await using var xiao = FakeXiao.Start(activeInput: "4");

        await using var kvm = await TestSwitch.CreateAsync(client, address: xiao.Url);
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == kvm.Id && s.State == "on" && s.ActiveInput == 4, timeout.Token);
        xiao.Report("off");
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == kvm.Id && s.State == "off", timeout.Token);
        xiao.Report("2");
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == kvm.Id && s.State == "on" && s.ActiveInput == 2, timeout.Token);

        await Assert.That(xiao.Requests.First()).IsEqualTo(new FakeXiao.Recorded("GET", "/events", Authorized: true, BodyLength: 0));
    }

    [Test]
    public async Task ARequest_PressesTheXiaosButton_AndIsDoneOnceItReportsTheInput()
    {
        target.SkipUnlessAvailable();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        var (response, events) = await SseReader.OpenAsync(client, timeout.Token);
        using var _ = response;
        using var __ = events;
        await using var xiao = FakeXiao.Start(activeInput: "1");
        await using var kvm = await TestSwitch.CreateAsync(client, address: xiao.Url);
        await events.NextAsync<SwitchBody>("switch.state", s => s.Id == kvm.Id && s.State == "on" && s.ActiveInput == 1, timeout.Token);

        using var posted = await client.PostJsonAsync($"/api/switches/{kvm.Id}/requests", new { input = 3 });
        var requestId = (await posted.ReadAsync<SwitchRequestReceiptBody>()).RequestId;
        var done = await events.NextAsync<SwitchRequestBody>("switch-request", r => r.RequestId == requestId && r.Status is "done" or "failed", timeout.Token);
        using var read = await client.GetAsync($"/api/switches/{kvm.Id}");

        await Assert.That(done.Status).IsEqualTo("done");
        await Assert.That((await read.ReadAsync<SwitchBody>()).ActiveInput).IsEqualTo(3);
        await Assert.That(xiao.Requests.Where(r => r.Method == "POST")).IsEquivalentTo(
            [new FakeXiao.Recorded("POST", "/button/Input%203/press", Authorized: true, BodyLength: 0)]);
    }

    [Test]
    public async Task AXiaoThatRefusesTheCredentials_LeavesItsSwitchUnavailable_AndARequestAnswers503()
    {
        target.SkipUnlessAvailable();
        using var timeout = new CancellationTokenSource(Deadline);
        using var client = target.CreateAuthenticatedClient();
        await using var xiao = FakeXiao.Start(password: "another-password");

        await using var kvm = await TestSwitch.CreateAsync(client, address: xiao.Url);
        var refused = await xiao.FirstRequest.Task.WaitAsync(timeout.Token);
        using var read = await client.GetAsync($"/api/switches/{kvm.Id}");
        using var posted = await client.PostJsonAsync($"/api/switches/{kvm.Id}/requests", new { input = 2 });

        await Assert.That(refused).IsEqualTo(new FakeXiao.Recorded("GET", "/events", Authorized: false, BodyLength: 0));
        await Assert.That((await read.ReadAsync<SwitchBody>()).State).IsEqualTo("unavailable");
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That((await posted.ReadProblemsAsync()).Single().Message).IsEqualTo($"The XIAO of switch '{kvm.Key}' is not answering.");
        await Assert.That(xiao.Requests.Where(r => r.Method == "POST")).IsEmpty();
    }
}
