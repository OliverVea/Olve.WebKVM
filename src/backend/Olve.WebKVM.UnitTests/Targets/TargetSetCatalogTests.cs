using Microsoft.Extensions.Time.Testing;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Profiles;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;

namespace Olve.WebKVM.UnitTests.Targets;

public sealed class TargetSetCatalogTests
{
    private static readonly KvmSwitch Desk = TestSwitches.Kvm("desk-kvm", inputCount: 4);
    private static readonly KvmSwitch Usb = TestSwitches.Kvm("usb-switch", inputCount: 2);

    private readonly EntityStore<KvmSwitch> _switches = new([Desk, Usb]);
    private readonly EntityStore<Machine> _machines = new([]);
    private readonly EntityStore<Profile> _profiles = new([]);
    private readonly TargetSetCatalog<Machine> _catalog;
    private readonly TargetSetCatalog<Profile> _profileCatalog;
    private readonly SwitchLogs _logs = TestSwitches.Logs(new FakeTimeProvider());

    public TargetSetCatalogTests()
    {
        _catalog = new(_machines, _switches, "machine");
        _profileCatalog = new(_profiles, _switches, "profile");
    }

    private static Machine Machine(string name, params SwitchTarget[] inputs) => new(Id.New<Machine>(), name, inputs);

    private static async Task<IReadOnlyList<ResultProblem>> ProblemsOf<T>(Result<T> result)
    {
        await Assert.That(result.TryPickProblems(out var problems)).IsTrue();
        return [.. problems!];
    }

    private Task StartReferences() =>
        new SwitchReferences(_switches, _catalog, _profileCatalog, _logs).OnStartupAsync(CancellationToken.None);

    [Test]
    public async Task Add_ANameTakenWhateverTheCase_IsNameTaken()
    {
        _ = _catalog.Add(Machine("Laptop", new SwitchTarget(Desk.Id, 2)));

        var problems = await ProblemsOf(_catalog.Add(Machine("LAPTOP", new SwitchTarget(Usb.Id, 2))));

        await Assert.That(problems.Single()).IsTypeOf<NameTakenProblem>();
        await Assert.That(_machines.List().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Add_AnUnknownSwitch_IsNotFound()
    {
        var problems = await ProblemsOf(_catalog.Add(Machine("Laptop", new SwitchTarget(Id.New<KvmSwitch>(), 1))));

        await Assert.That(problems.Single()).IsTypeOf<NotFoundProblem>();
    }

    [Test]
    public async Task Add_AnInputTheSwitchDoesntHave_OrTwoOnOneSwitch_IsInvalid()
    {
        var outOfRange = await ProblemsOf(_catalog.Add(Machine("Laptop", new SwitchTarget(Usb.Id, 3))));
        var twice = await ProblemsOf(_catalog.Add(Machine("Laptop", new SwitchTarget(Desk.Id, 1), new SwitchTarget(Desk.Id, 2))));

        await Assert.That(outOfRange.Single().GetType()).IsEqualTo(typeof(ResultProblem));
        await Assert.That(twice.Single().GetType()).IsEqualTo(typeof(ResultProblem));
        await Assert.That(_machines.List().Count).IsEqualTo(0);
    }

    [Test]
    public async Task Replace_KeepsItsOwnName_AndAnUnknownIdIsNotFound()
    {
        var laptop = Machine("Laptop", new SwitchTarget(Desk.Id, 2));
        _ = _catalog.Add(laptop);

        var renamed = _catalog.Replace(laptop with { Name = "LAPTOP", Inputs = [new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 2)] });
        var unknown = await ProblemsOf(_catalog.Replace(Machine("Other", new SwitchTarget(Desk.Id, 1))));

        await Assert.That(renamed.TryPickProblems(out _)).IsFalse();
        await Assert.That(_machines.List().Single().Name).IsEqualTo("LAPTOP");
        await Assert.That(unknown.Single()).IsTypeOf<NotFoundProblem>();
    }

    [Test]
    public async Task List_IsByName()
    {
        _ = _catalog.Add(Machine("workstation", new SwitchTarget(Desk.Id, 1)));
        _ = _catalog.Add(Machine("Laptop", new SwitchTarget(Desk.Id, 2)));
        _ = _catalog.Add(Machine("Mini PC", new SwitchTarget(Desk.Id, 3)));

        await Assert.That(_catalog.List().Select(m => m.Name)).IsEquivalentTo(["Laptop", "Mini PC", "workstation"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SwitchRemoved_IsDroppedFromMachinesAndProfiles_AndItsLogForgotten()
    {
        await StartReferences();
        _ = _catalog.Add(Machine("Laptop", new SwitchTarget(Desk.Id, 2), new SwitchTarget(Usb.Id, 2)));
        _ = _profileCatalog.Add(new Profile(Id.New<Profile>(), "Work", [new SwitchTarget(Usb.Id, 1)]));
        _ = _logs.Append(Usb.Id, new KvmLogLine(KvmLogSource.Xiao, "Pressed input 1"));

        _ = _switches.Delete(Usb.Id);

        await Assert.That(_machines.List().Single().Inputs).IsEquivalentTo([new SwitchTarget(Desk.Id, 2)]);
        await Assert.That(_profiles.List().Single().Inputs.Count).IsEqualTo(0);
        await Assert.That(_logs.Read(Usb.Id, null).Lines.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InputCountLowered_DropsTheInputsItNoLongerHas()
    {
        await StartReferences();
        _ = _catalog.Add(Machine("Mini PC", new SwitchTarget(Desk.Id, 3), new SwitchTarget(Usb.Id, 1)));
        _ = _catalog.Add(Machine("Laptop", new SwitchTarget(Desk.Id, 2)));

        _switches.Set(Desk with { InputCount = 2 });

        await Assert.That(_catalog.List().Select(m => $"{m.Name} {m.Inputs.Count}")).IsEquivalentTo(["Laptop 1", "Mini PC 1"]);
    }

    [Test]
    public async Task Startup_DropsWhatTheSnapshotHoldsOfSwitchesThatAreGone()
    {
        _machines.Set(Machine("Laptop", new SwitchTarget(Id.New<KvmSwitch>(), 2), new SwitchTarget(Usb.Id, 4), new SwitchTarget(Desk.Id, 2)));

        await StartReferences();

        await Assert.That(_machines.List().Single().Inputs).IsEquivalentTo([new SwitchTarget(Desk.Id, 2)]);
    }
}
