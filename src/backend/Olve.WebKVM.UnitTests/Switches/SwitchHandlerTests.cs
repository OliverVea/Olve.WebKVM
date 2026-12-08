using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public class SwitchHandlerTests
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-1", "HDMI KVM 1", 2);

    private static (EntityStore<KvmSwitch> Store, SwitchService Service) Setup(KvmState? observed)
    {
        var store = new EntityStore<KvmSwitch>([Kvm]);
        var observations = new EntityStore<SwitchObservation, Id<KvmSwitch>>([]);
        observations.Set(new SwitchObservation(Kvm.Id, observed));
        return (store, new SwitchService(store, observations));
    }

    private static async Task<Contract.KvmSwitch> Get(KvmState? observed)
    {
        var (store, service) = Setup(observed);
        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Kvm.Id), CancellationToken.None);
        return ((Contract.SwitchesGetResponse.Ok)result).Body;
    }

    [Test]
    public async Task Get_On_HasItsActiveInput()
    {
        var body = await Get(new KvmState(KvmPower.On, 2));

        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.On);
        await Assert.That(body.ActiveInput).IsEqualTo(2);
    }

    [Test]
    [Arguments(KvmPower.Off, Contract.SwitchState.Off)]
    [Arguments(KvmPower.Starting, Contract.SwitchState.Starting)]
    public async Task Get_NotOn_HasNoActiveInput(KvmPower power, Contract.SwitchState state)
    {
        var body = await Get(new KvmState(power, null));

        await Assert.That(body.State).IsEqualTo(state);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_NothingObserved_IsUnknown()
    {
        var store = new EntityStore<KvmSwitch>([Kvm]);
        var service = new SwitchService(store, new EntityStore<SwitchObservation, Id<KvmSwitch>>([]));

        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Kvm.Id), CancellationToken.None);

        var body = ((Contract.SwitchesGetResponse.Ok)result).Body;
        await Assert.That(body.Key).IsEqualTo("kvm-1");
        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.Unknown);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_UnknownSwitch_AnswersNotFound()
    {
        var (store, service) = Setup(null);

        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Id.New<KvmSwitch>()), CancellationToken.None);

        await Assert.That(result).IsTypeOf<Contract.SwitchesGetResponse.NotFound>();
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
