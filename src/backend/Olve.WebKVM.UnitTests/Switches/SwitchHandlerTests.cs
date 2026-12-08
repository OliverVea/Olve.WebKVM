using Microsoft.Extensions.Logging.Abstractions;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public class SwitchHandlerTests
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-1", "HDMI KVM 1", 2);

    private static (EntityStore<KvmSwitch> Store, SwitchService Service) Setup(IKvmDriver driver)
    {
        var store = new EntityStore<KvmSwitch>([Kvm]);
        return (store, new SwitchService(store, driver, NullLogger<SwitchService>.Instance));
    }

    private static async Task<Contract.KvmSwitch> Get(IKvmDriver driver)
    {
        var (store, service) = Setup(driver);
        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Kvm.Id), CancellationToken.None);
        return ((Contract.SwitchesGetResponse.Ok)result).Body;
    }

    [Test]
    public async Task Get_On_HasItsActiveInput()
    {
        var body = await Get(new FakeKvmDriver { ActiveInput = 2 });

        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.On);
        await Assert.That(body.ActiveInput).IsEqualTo(2);
    }

    [Test]
    [Arguments(KvmPower.Off, Contract.SwitchState.Off)]
    [Arguments(KvmPower.Starting, Contract.SwitchState.Starting)]
    public async Task Get_NotOn_HasNoActiveInput(KvmPower power, Contract.SwitchState state)
    {
        var body = await Get(new FakeKvmDriver { Power = power });

        await Assert.That(body.State).IsEqualTo(state);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_EspHomeStub_IsUnknown()
    {
        var driver = new EspHomeKvmDriver(new KvmSettings(KvmDriverKind.EspHome, [new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 2, new Uri("http://kvm-1.invalid"))]));

        var body = await Get(driver);

        await Assert.That(body.Key).IsEqualTo("kvm-1");
        await Assert.That(body.State).IsEqualTo(Contract.SwitchState.Unknown);
        await Assert.That(body.ActiveInput).IsNull();
    }

    [Test]
    public async Task Get_UnknownSwitch_AnswersNotFound()
    {
        var (store, service) = Setup(new InMemoryKvmDriver());

        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Id.New<KvmSwitch>()), CancellationToken.None);

        await Assert.That(result).IsTypeOf<Contract.SwitchesGetResponse.NotFound>();
    }

    [Test]
    public async Task InMemoryDriver_SetInput_StreamsTheStateChange()
    {
        var driver = new InMemoryKvmDriver();
        using var cancel = new CancellationTokenSource();
        await using var events = driver.StreamEventsAsync(Kvm, cancel.Token).GetAsyncEnumerator(cancel.Token);
        var next = events.MoveNextAsync();

        var set = await driver.SetInputAsync(Kvm, 2, CancellationToken.None);

        await Assert.That(set.Succeeded).IsTrue();
        await Assert.That(await next).IsTrue();
        await Assert.That(events.Current).IsEqualTo(new KvmStateChanged(2));
    }
}
