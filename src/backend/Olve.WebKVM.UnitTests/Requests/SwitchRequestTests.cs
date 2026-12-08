using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Signals;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Requests;

public sealed class SwitchRequestTests : IDisposable
{
    private static readonly KvmSwitch Kvm = TestSwitches.Kvm();

    private readonly EntityStore<KvmSwitch> _switches = new([Kvm]);
    private readonly EntityStore<SwitchObservation, Id<KvmSwitch>> _store = new([]);
    private readonly SwitchObservations _observations;
    private readonly EntityStore<SwitchRequest> _requests = new([]);
    private readonly FakeKvmDriver _driver = new();
    private readonly FakeTimeProvider _time = new();
    private readonly SwitchReconnects _reconnects = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SwitchRequestQueue _queue;

    public SwitchRequestTests()
    {
        _observations = new SwitchObservations(_store);
        _observations.Set(new SwitchObservation(Kvm.Id, true, new KvmState(KvmPower.On, 1)));
        _queue = new SwitchRequestQueue(_requests, _switches, _driver, _observations, _time);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _queue.Dispose();
    }

    // Follows the switch as SwitchMonitor does in the service, once its current state is observed: a press is
    // confirmed only by the state the monitor observes.
    private async Task FollowAsync()
    {
        var monitor = TestSwitches.Monitor(_switches, _observations, _driver, _reconnects, _time);
        _ = monitor.FollowAsync(Kvm, _stop.Token);
        var current = _driver.State;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _observations.WaitUntilAsync(Kvm.Id, state => state == current, timeout.Token);
    }

    // Every status the requests pass through, in order.
    private List<SwitchRequestStatus> Statuses()
    {
        var statuses = new List<SwitchRequestStatus>();
        _requests.OnAdded.Subscribe(e => statuses.Add(e.Entity.Status));
        _requests.OnUpdated.Subscribe(e => statuses.Add(e.After.Status));
        return statuses;
    }

    private async Task<Contract.SwitchesRequestResponse> Request(int input, Id<KvmSwitch>? switchId = null)
    {
        var handler = new RequestSwitchInputHandler(_switches, new SwitchService(_switches, _store, TestDevices.Views(new([])), new SignalChecks(_store, new EntityStore<Machine>([]))), _reconnects, _queue, _time);
        return await handler.HandleAsync(
            new Contract.SwitchesRequestRequest(switchId ?? Kvm.Id, new Contract.SwitchInput { Input = input }),
            CancellationToken.None);
    }

    private async Task<Id<SwitchRequest>> Accepted(int input) =>
        ((Contract.SwitchesRequestResponse.Accepted)await Request(input)).Body.RequestId;

    private async Task<Contract.SwitchRequest> Get(Id<SwitchRequest> id) =>
        ((Contract.SwitchRequestsGetResponse.Ok)await new GetSwitchRequestHandler(_queue)
            .HandleAsync(new Contract.SwitchRequestsGetRequest(id), CancellationToken.None)).Body;

    [Test]
    public async Task Request_SwitchOn_AnswersAcceptedWithLocation_ThenDone()
    {
        await FollowAsync();
        var accepted = (Contract.SwitchesRequestResponse.Accepted)await Request(3);
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That(accepted.Location).IsEqualTo($"/api/switch-requests/{accepted.Body.RequestId.Value.Value}");
        var request = await Get(accepted.Body.RequestId);
        await Assert.That(request.Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That(request.Problem).IsNull();
        await Assert.That(_driver.Presses).IsEquivalentTo([3]);
    }

    [Test]
    public async Task Request_AlreadyOnThatInput_IsDoneWithoutAPress()
    {
        _driver.ActiveInput = 2;
        await FollowAsync();
        var statuses = Statuses();

        var accepted = (Contract.SwitchesRequestResponse.Accepted)await Request(2);
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That(accepted.Location).IsEqualTo($"/api/switch-requests/{accepted.Body.RequestId.Value.Value}");
        await Assert.That((await Get(accepted.Body.RequestId)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That(statuses).IsEquivalentTo(
            [SwitchRequestStatus.Pending, SwitchRequestStatus.Done],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_driver.Presses).IsEmpty();
    }

    [Test]
    public async Task Request_AlreadyOnThatInput_WhileOneIsPressing_WaitsItsTurnAndIsPressed()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await Accepted(3);
        await _driver.PressStarted.Task;

        var second = await Accepted(1);
        await Assert.That((await Get(second)).Status).IsEqualTo(Contract.SwitchRequestStatus.Pending);
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That((await Get(first)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That((await Get(second)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That(_driver.Presses).IsEquivalentTo([3, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Request_WhileOneIsPressing_TheNewestWaitingOneWins()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await Accepted(2);
        await _driver.PressStarted.Task;

        var second = await Accepted(3);
        var third = await Accepted(4);
        await Assert.That((await Get(first)).Status).IsEqualTo(Contract.SwitchRequestStatus.Pressing);
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That((await Get(first)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That((await Get(second)).Status).IsEqualTo(Contract.SwitchRequestStatus.Superseded);
        await Assert.That((await Get(third)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That(_driver.Presses).IsEquivalentTo([2, 4], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Request_InputTheSwitchLacks_AnswersBadRequest()
    {
        var result = await Request(5);

        var problems = ((Contract.SwitchesRequestResponse.BadRequest)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo("Switch 'kvm-1' has inputs 1 to 4, not 5.");
    }

    [Test]
    public async Task Request_UnknownSwitch_AnswersNotFound()
    {
        var result = await Request(1, Id.New<KvmSwitch>());

        await Assert.That(result).IsTypeOf<Contract.SwitchesRequestResponse.NotFound>();
    }

    [Test]
    [Arguments(true, KvmPower.Off, "kvm-off", "Switch 'kvm-1' is off.", null)]
    [Arguments(true, KvmPower.Starting, "kvm-starting", "Switch 'kvm-1' is starting.", 3)]
    [Arguments(true, null, "xiao-unreachable", "The XIAO of switch 'kvm-1' has not reported the switch's state.", null)]
    [Arguments(false, null, "xiao-unreachable", "The XIAO of switch 'kvm-1' is not answering.", null)]
    public async Task Request_SwitchCannotTakeIt_Answers503(bool connected, KvmPower? observed, string tag, string message, int? retryAfter)
    {
        _observations.Set(new SwitchObservation(Kvm.Id, connected, observed is { } power ? new KvmState(power, null) : null));

        var result = await Request(2);

        var unavailable = (Contract.SwitchesRequestResponse.ServiceUnavailable)result;
        await Assert.That(unavailable.Body.Single().Tags).IsEquivalentTo([tag]);
        await Assert.That(unavailable.Body.Single().Message).IsEqualTo(message);
        await Assert.That(unavailable.RetryAfter).IsEqualTo(retryAfter);
        await Assert.That(_driver.Presses).IsEmpty();
    }

    [Test]
    public async Task Request_StreamEnded_Answers503WithTheSecondsToTheReconnect()
    {
        _driver.Unreachable = true;
        var unknown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.OnUpdated.Subscribe(e =>
        {
            if (!e.After.Connected)
            {
                unknown.TrySetResult();
            }
        });
        using var stop = new CancellationTokenSource();
        var following = TestSwitches.Monitor(_switches, _observations, _driver, _reconnects, _time)
            .FollowAsync(Kvm, stop.Token);
        await unknown.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var first = (Contract.SwitchesRequestResponse.ServiceUnavailable)await Request(2);
        _time.Advance(TimeSpan.FromSeconds(2));
        var later = (Contract.SwitchesRequestResponse.ServiceUnavailable)await Request(2);
        await stop.CancelAsync();
        await following;

        await Assert.That(first.Body.Single().Tags).IsEquivalentTo(["xiao-unreachable"]);
        await Assert.That(first.RetryAfter).IsEqualTo(5);
        await Assert.That(later.RetryAfter).IsEqualTo(3);
        await Assert.That(_driver.Presses).IsEmpty();
    }

    [Test]
    public async Task Press_XiaoStopsAnswering_Fails()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = await Accepted(2);
        await _driver.PressStarted.Task;

        _driver.Unreachable = true;
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        var request = await Get(id);
        await Assert.That(request.Status).IsEqualTo(Contract.SwitchRequestStatus.Failed);
        await Assert.That(request.Problem!.Tags).IsEquivalentTo(["xiao-unreachable"]);
        await Assert.That(request.Problem.Message).IsEqualTo("The XIAO of switch 'kvm-1' did not take the press: no answer");
    }

    [Test]
    public async Task Press_SwitchNeverConfirms_FailsAfterTheTimeout()
    {
        await FollowAsync();
        _driver.TakesPresses = false;
        var id = await Accepted(2);
        await _driver.PressStarted.Task;

        _time.Advance(SwitchRequestQueue.ConfirmTimeout);
        await _queue.IdleAsync(Kvm.Id);

        var request = await Get(id);
        await Assert.That(request.Status).IsEqualTo(Contract.SwitchRequestStatus.Failed);
        await Assert.That(request.Problem!.Tags).IsEquivalentTo(["kvm-unconfirmed"]);
        await Assert.That(request.Problem.Message).IsEqualTo("Switch 'kvm-1' did not confirm input 2 within 3 s.");
    }

    [Test]
    public async Task Waiting_NotPressedInTime_FailsAndIsNeverPressed()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Accepted(2);
        await _driver.PressStarted.Task;
        var waiting = await Accepted(3);

        _time.Advance(SwitchRequestQueue.PendingExpiry + TimeSpan.FromSeconds(1));
        var expired = await Get(waiting);
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That(expired.Status).IsEqualTo(Contract.SwitchRequestStatus.Failed);
        await Assert.That(expired.Problem!.Tags).IsEquivalentTo(["expired"]);
        await Assert.That(_driver.Presses).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Finished_PastItsRetention_IsGone()
    {
        await FollowAsync();
        var id = await Accepted(2);
        await _queue.IdleAsync(Kvm.Id);

        _time.Advance(SwitchRequestQueue.Retention + TimeSpan.FromSeconds(1));
        var result = await new GetSwitchRequestHandler(_queue).HandleAsync(new Contract.SwitchRequestsGetRequest(id), CancellationToken.None);

        var problems = ((Contract.SwitchRequestsGetResponse.NotFound)result).Body;
        await Assert.That(problems.Single().Message).IsEqualTo($"Switch request with id '{id.Value.Value}' was not found.");
    }

    [Test]
    public async Task Request_SwitchThatDoesNotReportItsState_IsDoneOnceItsXiaoTookThePress()
    {
        _switches.Set(Kvm with { ReadsState = false });
        _driver.ReportsState = false;
        _driver.ActiveInput = 2;
        _observations.Set(new SwitchObservation(Kvm.Id, true, null));
        var statuses = Statuses();

        var id = await Accepted(2);
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That((await Get(id)).Status).IsEqualTo(Contract.SwitchRequestStatus.Done);
        await Assert.That(statuses).IsEquivalentTo(
            [SwitchRequestStatus.Pending, SwitchRequestStatus.Pressing, SwitchRequestStatus.Done],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_driver.Presses).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Request_SwitchThatDoesNotReportItsState_Unavailable_Answers503()
    {
        _switches.Set(Kvm with { ReadsState = false });
        _observations.Set(SwitchObservation.Unavailable(Kvm.Id));

        var result = await Request(2);

        var unavailable = (Contract.SwitchesRequestResponse.ServiceUnavailable)result;
        await Assert.That(unavailable.Body.Single().Tags).IsEquivalentTo(["xiao-unreachable"]);
        await Assert.That(_driver.Presses).IsEmpty();
    }

    [Test]
    public async Task Press_GoesToTheSwitchAsConfiguredWhenPressed()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Accepted(2);
        await _driver.PressStarted.Task;
        await Accepted(3);
        var moved = Kvm with { Name = "Moved", Connection = new EspHomeConnection(new Uri("http://kvm-1b.invalid")) };

        _switches.Set(moved);
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        await Assert.That(_driver.Pressed.Select(s => TestSwitches.AddressOf(s).Host)).IsEquivalentTo(
            ["kvm-1.invalid", "kvm-1b.invalid"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Remove_FailsTheWaitingAndThePressingRequest_APressSentStaysSent()
    {
        await FollowAsync();
        _driver.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pressing = await Accepted(2);
        await _driver.PressStarted.Task;
        var waiting = await Accepted(3);

        _queue.Remove(Kvm);
        _driver.Gate.SetResult();
        await _queue.IdleAsync(Kvm.Id);

        foreach (var id in new[] { pressing, waiting })
        {
            var request = await Get(id);
            await Assert.That(request.Status).IsEqualTo(Contract.SwitchRequestStatus.Failed);
            await Assert.That(request.Problem!.Tags).IsEquivalentTo(["switch-removed"]);
            await Assert.That(request.Problem.Message).IsEqualTo("Switch 'kvm-1' was removed.");
        }

        await Assert.That(_driver.Presses).IsEquivalentTo([2]);
    }
}
