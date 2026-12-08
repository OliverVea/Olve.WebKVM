using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.Results.TUnit;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;
using static Olve.WebKVM.UnitTests.Drivers.EspHomeWire;

namespace Olve.WebKVM.UnitTests.Drivers;

public sealed class EspHomeKvmDriverTests : IDisposable
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-poc", "KVM PoC", 4);

    private readonly FakeEspHome _xiao = new();
    private readonly FakeTimeProvider _time = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private readonly EspHomeKvmDriver _driver;

    public EspHomeKvmDriverTests() => _driver = Driver(FakeEspHome.Password);

    public void Dispose()
    {
        _driver.Dispose();
        _timeout.Dispose();
    }

    private EspHomeKvmDriver Driver(string password) =>
        new(
            new KvmSettings(
                KvmDriverKind.EspHome,
                [new KvmSwitchConfig(Kvm.Key, Kvm.Name, 4, new Uri("http://kvm-poc.local"))],
                new EspHomeCredentials(FakeEspHome.Username, password)),
            _xiao,
            _time,
            NullLogger<EspHomeKvmDriver>.Instance);

    private IAsyncEnumerator<DriverEvent> Stream() => _driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);

    private static async Task<DriverEvent> Next(IAsyncEnumerator<DriverEvent> events)
    {
        if (!await events.MoveNextAsync())
        {
            throw new InvalidOperationException("The stream ended.");
        }

        return events.Current;
    }

    private static async Task<List<DriverEvent>> Rest(IAsyncEnumerator<DriverEvent> events)
    {
        var rest = new List<DriverEvent>();
        while (await events.MoveNextAsync())
        {
            rest.Add(events.Current);
        }

        return rest;
    }

    [Test]
    public async Task Stream_KvmPoc_ConnectsWithTheCredentials_ThenReportsItsStateAndEachChange()
    {
        await using var events = Stream();
        await _xiao.SendAsync(KvmPocConnect);

        await Assert.That(await Next(events)).IsEqualTo(new XiaoConnected());
        await Assert.That(await Next(events)).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 4)));
        await _xiao.SendAsync(ActiveInput("off") + ActiveInput("starting") + Uptime(4223) + ActiveInput("2"));

        await Assert.That(await Next(events) is KvmLogLine).IsTrue(); // the connect listing's latest chunk
        await Assert.That(await Next(events)).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.Off, null)));
        await Assert.That(await Next(events)).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.Starting, null)));
        await Assert.That(await Next(events)).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 2)));
        var connect = _xiao.Requests.Single();
        await Assert.That(connect.Method).IsEqualTo(HttpMethod.Get);
        await Assert.That(connect.Path).IsEqualTo("/events");
        await Assert.That(connect.Authorization).IsEqualTo(FakeEspHome.Authorization().ToString());
        await Assert.That(connect.Accept).IsEqualTo("text/event-stream");
    }

    [Test]
    public async Task Stream_XiaoWithoutActiveInput_ReportsNoState()
    {
        await using var events = Stream();
        await _xiao.SendAsync(DeskKvmConnect + Uptime(101) + Log('I', "button", 22, "'Input 2' Pressed.", 101500));
        await _xiao.EndAsync();

        DriverEvent[] expected = [new XiaoConnected()];
        await Assert.That(await Rest(events)).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Stream_Logs_PassesOnTheKvmTagAndTheSerialChunks()
    {
        await using var events = Stream();
        await _xiao.SendAsync(
            Ping("""{"title":"KVM PoC","comment":"","ota":true,"log":true,"lang":"en","uptime":5}""", 5000)
            + Log('I', "kvm", 412, "Input 2 -> 3 (front panel or remote)", 5100)
            + Log('I', "kvm_serial", 351, "Routing Change Port1=>TxA (input 3)", 5101)
            + Log('W', "component", 88, "web_server took a long time for an operation (300 ms)", 5102)
            + KvmLog("[kvm-poc 3fa2.18] Routing Change Port1=>TxA")
            + KvmLog("[kvm-poc 3fa2.12 replay] Port4:Set TMDS to 0")
            + KvmLog("no header"));
        await _xiao.EndAsync();

        DriverEvent[] expected =
        [
            new XiaoConnected(),
            new KvmLogLine(KvmLogSource.Xiao, "Input 2 -> 3 (front panel or remote)"),
            new KvmLogLine(KvmLogSource.Serial, "Routing Change Port1=>TxA") { Boot = "3fa2", Sequence = 18 },
            new KvmLogLine(KvmLogSource.Serial, "Port4:Set TMDS to 0") { Boot = "3fa2", Sequence = 12, Replay = true },
            new KvmLogLine(KvmLogSource.Serial, "no header"),
        ];
        await Assert.That(await Rest(events)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Stream_CredentialsRefused_FailsNamingTheKeys_NotTheValues()
    {
        using var driver = Driver("wrong-password");
        await using var events = driver.StreamEventsAsync(Kvm, _timeout.Token).GetAsyncEnumerator(_timeout.Token);

        var failure = await Assert.That(async () => await events.MoveNextAsync()).Throws<HttpRequestException>();

        await Assert.That(failure!.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(failure.Message).IsEqualTo(
            "Switch 'kvm-poc' at http://kvm-poc.local/ refused the credentials (Kvm:EspHome:Username, Kvm:EspHome:Password).");
    }

    [Test]
    public async Task Stream_XiaoDown_Fails()
    {
        _xiao.Down = true;
        await using var events = Stream();

        await Assert.That(async () => await events.MoveNextAsync()).Throws<HttpRequestException>();
    }

    [Test]
    public async Task Stream_SilentForTheIdleTimeout_EndsWithATimeout_EachEventRestartsIt()
    {
        await using var events = Stream();
        await _xiao.SendAsync(Ping("""{"title":"KVM PoC","comment":"","ota":true,"log":true,"lang":"en","uptime":5}""", 5000));
        await Assert.That(await Next(events)).IsEqualTo(new XiaoConnected());

        _time.Advance(EspHomeKvmDriver.IdleTimeout - TimeSpan.FromSeconds(5));
        await _xiao.SendAsync(Log('I', "kvm", 412, "KVM off", 30000));
        await Assert.That(await Next(events)).IsEqualTo(new KvmLogLine(KvmLogSource.Xiao, "KVM off"));
        _time.Advance(EspHomeKvmDriver.IdleTimeout - TimeSpan.FromSeconds(5));
        var next = events.MoveNextAsync().AsTask();
        await Task.Delay(50, _timeout.Token);
        await Assert.That(next.IsCompleted).IsFalse();

        _time.Advance(TimeSpan.FromSeconds(5));

        var failure = await Assert.That(async () => await next).Throws<TimeoutException>();
        await Assert.That(failure!.Message).IsEqualTo("Switch 'kvm-poc' sent nothing for 30 s, not even a ping.");
    }

    [Test]
    public async Task Press_PostsTheInputsButton_WithTheCredentialsAndAnEmptyBody()
    {
        var result = await _driver.SetInputAsync(Kvm, 3, _timeout.Token);

        await Assert.That(result).Succeeded();
        var press = _xiao.Requests.Single();
        await Assert.That(press.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(press.Path).IsEqualTo("/button/Input%203/press");
        await Assert.That(press.Authorization).IsEqualTo(FakeEspHome.Authorization().ToString());
        await Assert.That(press.BodyLength).IsEqualTo(0);
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, "it has no button 'Input 3'.")]
    [Arguments(HttpStatusCode.Unauthorized, "it refused the credentials (Kvm:EspHome:Username, Kvm:EspHome:Password).")]
    [Arguments(HttpStatusCode.InternalServerError, "it answered 500 (InternalServerError).")]
    public async Task Press_Refused_Fails(HttpStatusCode status, string message)
    {
        _xiao.PressStatus = status;

        var result = await _driver.SetInputAsync(Kvm, 3, _timeout.Token);

        await Assert.That(result).Failed();
        result.TryPickProblems(out var problems);
        await Assert.That(problems!.Single().FormattedMessage).IsEqualTo(message);
    }

    [Test]
    public async Task Press_XiaoDown_Fails()
    {
        _xiao.Down = true;

        var result = await _driver.SetInputAsync(Kvm, 3, _timeout.Token);

        result.TryPickProblems(out var problems);
        await Assert.That(problems!.Single().FormattedMessage).IsEqualTo("no answer (Connection refused (kvm-poc.local:80)).");
    }

    [Test]
    public async Task Request_OnKvmPoc_IsDoneOnceItsXiaoReportsTheInput()
    {
        var observations = new SwitchObservations(new EntityStore<SwitchObservation, Id<KvmSwitch>>([]));
        using var stop = new CancellationTokenSource();
        var following = new SwitchMonitor(new EntityStore<KvmSwitch>([Kvm]), observations, _driver, new SwitchReconnects(), _time, NullLogger<SwitchMonitor>.Instance)
            .FollowAsync(Kvm, stop.Token);
        // As the firmware does: the line pulled for 150 ms, JP1's SW strobe for 1 s, then the input.
        _xiao.OnPress = input =>
            Log('I', "kvm", 371, $"Pressing button {input} (web page/API)", 9000)
            + State("""{"id":"binary_sensor/Switching","value":true,"state":"ON"}""")
            + State("""{"id":"binary_sensor/Switching","value":false,"state":"OFF"}""")
            + ActiveInput($"{input}");
        await _xiao.SendAsync(KvmPocConnect);
        await observations.WaitUntilAsync(Kvm.Id, state => state == new KvmState(KvmPower.On, 4), _timeout.Token);
        using var queue = new SwitchRequestQueue(new EntityStore<SwitchRequest>([]), _driver, observations, _time);

        var request = queue.Accept(Kvm, 2);
        await queue.IdleAsync(Kvm.Id).WaitAsync(_timeout.Token);

        await Assert.That(queue.Find(request.Id)!.Status).IsEqualTo(SwitchRequestStatus.Done);
        await Assert.That(observations.Latest(Kvm.Id)).IsEqualTo(new KvmState(KvmPower.On, 2));
        await Assert.That(_xiao.Requests.Select(r => r.Path)).IsEquivalentTo(
            ["/events", "/button/Input%202/press"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await stop.CancelAsync();
        await following;
    }
}
