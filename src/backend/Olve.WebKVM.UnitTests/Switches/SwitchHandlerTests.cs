using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SwitchHandlerTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm("kvm-1", inputCount: 2);

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _observations = new([]);
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchRequestQueue _queue;
    private readonly SwitchCatalog _catalog;
    private readonly SwitchService _service;
    private readonly SwitchCreateReplays _replays;

    public SwitchHandlerTests()
    {
        _queue = new SwitchRequestQueue(new EntityStore<SwitchRequest>([]), _switches, new FakeKvmDriver(), new SwitchObservations(_observations), _time);
        _catalog = new SwitchCatalog(_switches, _queue);
        _service = new SwitchService(_switches, _observations);
        _replays = new SwitchCreateReplays(_time);
    }

    public void Dispose() => _queue.Dispose();

    private static Contract.SwitchSettings Settings(
        string key = "desk-kvm",
        string address = "http://192.0.2.10",
        int inputCount = 4,
        bool readsState = true) =>
        new() { Key = key, Name = "Desk KVM", InputCount = inputCount, Address = address, ReadsState = readsState };

    private async Task<Contract.KvmSwitch> Get(Id<KvmSwitch> id) =>
        ((Contract.SwitchesGetResponse.Ok)await new GetSwitchHandler(_switches, _service)
            .HandleAsync(new Contract.SwitchesGetRequest(id), CancellationToken.None)).Body;

    private Task<Contract.SwitchesCreateResponse> Create(Contract.SwitchSettings settings, string? idempotencyKey = null) =>
        new CreateSwitchHandler(_catalog, _service, _replays)
            .HandleAsync(new Contract.SwitchesCreateRequest(idempotencyKey, settings), CancellationToken.None);

    private Task<Contract.SwitchesUpdateResponse> Update(Id<KvmSwitch> id, Contract.SwitchSettings settings) =>
        new UpdateSwitchHandler(_catalog, _service).HandleAsync(new Contract.SwitchesUpdateRequest(id, settings), CancellationToken.None);

    private Task<Contract.SwitchesDeleteResponse> Delete(Id<KvmSwitch> id) =>
        new DeleteSwitchHandler(_catalog).HandleAsync(new Contract.SwitchesDeleteRequest(id), CancellationToken.None);

    [Test]
    public async Task Get_On_HasItsActiveInputAndConfiguration()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 2)));

        var body = await Get(Kvm.Id);

        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.On);
        await Assert.That(body.ActiveInput).IsEqualTo(2);
        await Assert.That(body.Key).IsEqualTo("kvm-1");
        await Assert.That(body.Address).IsEqualTo("http://kvm-1.invalid");
        await Assert.That(body.ReadsState).IsTrue();
    }

    [Test]
    [Arguments(KvmPower.Off, Contract.SwitchState.Off)]
    [Arguments(KvmPower.Starting, Contract.SwitchState.Starting)]
    public async Task Get_NotOn_HasNoActiveInput(KvmPower power, Contract.SwitchState state)
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(power, null)));

        var body = await Get(Kvm.Id);

        await Assert.That(body.State).IsEqualTo(state);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_ConnectedWithoutAState_IsUnknown()
    {
        _observations.Set(new SwitchObservation(Kvm.Id, true, null));

        var body = await Get(Kvm.Id);

        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.Unknown);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_NothingObservedOrNotConnected_IsUnavailable()
    {
        var before = await Get(Kvm.Id);
        _observations.Set(SwitchObservation.Unavailable(Kvm.Id));
        var after = await Get(Kvm.Id);

        await Assert.That(before.State).IsEqualTo(Contract.SwitchState.Unavailable);
        await Assert.That(after.State).IsEqualTo(Contract.SwitchState.Unavailable);
        await Assert.That(after.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_UnknownSwitch_AnswersNotFound()
    {
        var result = await new GetSwitchHandler(_switches, _service).HandleAsync(new Contract.SwitchesGetRequest(Id.New<KvmSwitch>()), CancellationToken.None);

        await Assert.That(result).IsTypeOf<Contract.SwitchesGetResponse.NotFound>();
    }

    [Test]
    public async Task Create_AddsTheSwitch_201WithItsLocation_Unavailable()
    {
        var created = (Contract.SwitchesCreateResponse.Created)await Create(Settings(readsState: false));

        await Assert.That(created.Location).IsEqualTo($"/api/switches/{created.Body.Id.Value.Value}");
        await Assert.That(created.Body.Key).IsEqualTo("desk-kvm");
        await Assert.That(created.Body.Address).IsEqualTo("http://192.0.2.10");
        await Assert.That(created.Body.ReadsState).IsFalse();
        await Assert.That(created.Body.State).IsEqualTo(Contract.SwitchState.Unavailable);
        await Assert.That(_switches.Contains(created.Body.Id)).IsTrue();
    }

    [Test]
    public async Task Create_TakenKey_Answers409()
    {
        var result = await Create(Settings(key: "kvm-1"));

        var problems = ((Contract.SwitchesCreateResponse.Conflict)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo("Another switch has the key 'kvm-1'.");
        await Assert.That(_switches.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Desk-KVM", "http://192.0.2.10", "'key' must be lowercase letters, digits and dashes, starting with a letter or digit, at most 40 characters.")]
    [Arguments("-desk", "http://192.0.2.10", "'key' must be lowercase letters, digits and dashes, starting with a letter or digit, at most 40 characters.")]
    [Arguments("desk-kvm", "192.0.2.10", "'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.")]
    [Arguments("desk-kvm", "ftp://192.0.2.10", "'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.")]
    [Arguments("desk-kvm", "http://192.0.2.10/events", "'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.")]
    [Arguments("desk-kvm", "http://user:pass@192.0.2.10", "'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.")]
    [Arguments("desk-kvm", "http://192.0.2.10?x=1", "'address' must be an http or https URL with a host and an optional port only, e.g. http://192.0.2.10.")]
    public async Task Create_InvalidSettings_Answers400(string key, string address, string message)
    {
        var result = await Create(Settings(key, address));

        var problems = ((Contract.SwitchesCreateResponse.BadRequest)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo(message);
        await Assert.That(_switches.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("http://192.0.2.10")]
    [Arguments("https://kvm.example:8443/")]
    [Arguments("http://[2001:db8::1]:80")]
    public async Task Create_HostAndPortOnly_IsAnAddress(string address)
    {
        var result = await Create(Settings(address: address));

        await Assert.That(((Contract.SwitchesCreateResponse.Created)result).Body.Address).IsEqualTo(address);
    }

    [Test]
    public async Task Create_SameIdempotencyKey_AnswersTheFirstAgain_WithinADay()
    {
        var first = (Contract.SwitchesCreateResponse.Created)await Create(Settings(), "retry-1");
        var again = await Create(Settings(key: "other"), "retry-1");
        _time.Advance(SwitchCreateReplays.Retention + TimeSpan.FromSeconds(1));
        var later = await Create(Settings(), "retry-1");

        await Assert.That(again).IsEqualTo(first);
        await Assert.That(_switches.Count).IsEqualTo(2);
        await Assert.That(later).IsTypeOf<Contract.SwitchesCreateResponse.Conflict>();
    }

    [Test]
    public async Task Update_ReplacesTheConfiguration_KeepingTheId()
    {
        var result = await Update(Kvm.Id, Settings(key: "desk-kvm", inputCount: 4, readsState: false));

        var body = ((Contract.SwitchesUpdateResponse.Ok)result).Body;
        await Assert.That(body.Id).IsEqualTo(Kvm.Id);
        await Assert.That(body.Key).IsEqualTo("desk-kvm");
        _switches.TryGet(Kvm.Id, out var stored);
        await Assert.That(stored).IsEqualTo(new KvmSwitch(Kvm.Id, "desk-kvm", "Desk KVM", 4, new Uri("http://192.0.2.10"), false));
    }

    [Test]
    public async Task Update_UnknownSwitch_Answers404_AndAnotherSwitchsKey_409()
    {
        var other = TestSwitches.Kvm("kvm-2");
        _switches.Set(other);

        var missing = await Update(Id.New<KvmSwitch>(), Settings());
        var taken = await Update(other.Id, Settings(key: "kvm-1"));

        await Assert.That(missing).IsTypeOf<Contract.SwitchesUpdateResponse.NotFound>();
        await Assert.That(((Contract.SwitchesUpdateResponse.Conflict)taken).Body.Single().Message).IsEqualTo("Another switch has the key 'kvm-1'.");
    }

    [Test]
    public async Task Update_InvalidSettings_Answers400()
    {
        var result = await Update(Kvm.Id, Settings(address: "http://192.0.2.10/path"));

        await Assert.That(result).IsTypeOf<Contract.SwitchesUpdateResponse.BadRequest>();
    }

    [Test]
    public async Task Delete_RemovesTheSwitch_ThenAnswers404()
    {
        var first = await Delete(Kvm.Id);
        var again = await Delete(Kvm.Id);

        await Assert.That(first).IsTypeOf<Contract.SwitchesDeleteResponse.NoContent>();
        await Assert.That(((Contract.SwitchesDeleteResponse.NotFound)again).Body.Single().Message)
            .IsEqualTo($"Switch with id '{Kvm.Id.Value.Value}' was not found.");
        await Assert.That(_switches.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InMemoryDriver_Stream_StartsWithTheCurrentState_ThenEachChange()
    {
        var driver = new InMemoryKvmDriver();
        _ = await driver.SetInputAsync(Kvm, 2, CancellationToken.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var events = driver.StreamEventsAsync(Kvm, cancel.Token).GetAsyncEnumerator(cancel.Token);

        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 2)));

        var set = await driver.SetInputAsync(Kvm, 3, CancellationToken.None);

        await Assert.That(set.Succeeded).IsTrue();
        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current).IsEqualTo(new KvmStateChanged(new KvmState(KvmPower.On, 3)));
    }
}
