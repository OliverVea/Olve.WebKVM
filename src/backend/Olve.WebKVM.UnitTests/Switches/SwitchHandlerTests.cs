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

    private static EspHomeKvmDriver EspHome() =>
        new(new KvmSettings(KvmDriverKind.EspHome, [new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 2, new Uri("http://kvm-1.invalid"))]));

    private static Contract.SwitchesSetActiveInputRequest Set(Id<KvmSwitch> id, int input) =>
        new(id, new Contract.ActiveInputRequest { Input = input });

    [Test]
    public async Task SetActiveInput_InMemoryDriver_ReadsBackTheNewInput()
    {
        var (store, service) = Setup(new InMemoryKvmDriver());

        var result = await new SetActiveInputHandler(store, service).HandleAsync(Set(Kvm.Id, 2), CancellationToken.None);

        await Assert.That(((Contract.SwitchesSetActiveInputResponse.Ok)result).Body.ActiveInput).IsEqualTo(2);
    }

    [Test]
    public async Task SetActiveInput_InputTheSwitchLacks_AnswersBadRequest()
    {
        var (store, service) = Setup(new InMemoryKvmDriver());

        var result = await new SetActiveInputHandler(store, service).HandleAsync(Set(Kvm.Id, 3), CancellationToken.None);

        var problems = ((Contract.SwitchesSetActiveInputResponse.BadRequest)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo("Switch 'kvm-1' has inputs 1 to 2, not 3.");
    }

    [Test]
    public async Task SetActiveInput_UnknownSwitch_AnswersNotFound()
    {
        var (store, service) = Setup(new InMemoryKvmDriver());

        var result = await new SetActiveInputHandler(store, service).HandleAsync(Set(Id.New<KvmSwitch>(), 1), CancellationToken.None);

        await Assert.That(result).IsTypeOf<Contract.SwitchesSetActiveInputResponse.NotFound>();
    }

    [Test]
    public async Task SetActiveInput_EspHomeStub_AnswersBadRequest()
    {
        var (store, service) = Setup(EspHome());

        var result = await new SetActiveInputHandler(store, service).HandleAsync(Set(Kvm.Id, 1), CancellationToken.None);

        var problems = ((Contract.SwitchesSetActiveInputResponse.BadRequest)result).Body;
        await Assert.That(problems.Single().Message)
            .IsEqualTo("The ESPHome driver can't switch yet: switch 'kvm-1' at http://kvm-1.invalid/ was not contacted.");
    }

    [Test]
    public async Task Get_EspHomeStub_ReadsActiveInputAsNull()
    {
        var (store, service) = Setup(EspHome());

        var result = await new GetSwitchHandler(store, service).HandleAsync(new Contract.SwitchesGetRequest(Kvm.Id), CancellationToken.None);

        var body = ((Contract.SwitchesGetResponse.Ok)result).Body;
        await Assert.That(body.Key).IsEqualTo("kvm-1");
        await Assert.That(body.ActiveInput).IsNull();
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
