using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using static Scheduler.Core.Tests.Dispatching.DispatchFixture;

namespace Scheduler.Core.Tests.Dispatching;

[TestClass]
public sealed class RecoveryTests
{
    private const string Audit = "GitHub の監査記録で未受理を確認";
    private const string Evidence = "GitHub の実行記録で対象と Run ID の一致を確認";
    private static readonly WorkflowRun Active = new(5001, "test.yml", "main", Due,
        ActionStatus.InProgress, [new(7, ActionStatus.InProgress)]);

    public enum Stop { BeforeReservation, AfterReservation, BeforeResult, BeforeHistory, AfterHistory }

    [DataTestMethod]
    [DataRow(Stop.BeforeReservation, 0, 1)]
    [DataRow(Stop.AfterReservation, 0, 0)]
    [DataRow(Stop.BeforeResult, 1, 1)]
    [DataRow(Stop.BeforeHistory, 1, 1)]
    [DataRow(Stop.AfterHistory, 1, 1)]
    public async Task RestartRecoversTheLastDurableDecisionWithoutResending(Stop stop, int first, int total)
    {
        var f = new DispatchFixture();
        f.BeforeSave = updated =>
        {
            if (stop == Stop.BeforeReservation && updated.Reservations.Count > 0 ||
                stop == Stop.BeforeResult && updated.TrackedRuns.Count > 0 ||
                stop == Stop.AfterHistory && f.Entries.Count > 0 && updated.PendingHistory.Count == 0)
                throw new IOException();
        };
        f.AfterSave = saved =>
        {
            if (stop == Stop.AfterReservation && saved.Reservations.Count > 0)
                throw new IOException();
        };
        f.FailHistory = stop == Stop.BeforeHistory;

        var error = await f.Execute();
        Assert.AreEqual(stop == Stop.BeforeHistory ? OperationStatus.HistoryError : OperationStatus.StorageError,
            error.Status);
        Assert.AreEqual(first, f.GitHub.Posts.Count);
        Assert.AreEqual(stop == Stop.AfterHistory ? 1 : 0, f.Entries.Count);
        Assert.AreEqual(stop == Stop.BeforeReservation ? Due : Due.AddMinutes(5),
            f.State.Schedules.Single().NextRunAtUtc);
        var id = f.State.Reservations.SingleOrDefault()?.DecisionId;
        if (stop != Stop.BeforeReservation)
            Assert.AreEqual(id, f.State.PendingHistory.Single().DecisionId);

        f.AfterSave = f.BeforeSave = null;
        f.FailHistory = false;
        Assert.AreEqual(OperationStatus.Completed, (await f.Execute()).Status);
        Assert.AreEqual(OperationStatus.Completed, (await f.Execute()).Status);
        Assert.AreEqual(total, f.GitHub.Posts.Count);
        Assert.AreEqual(0, f.State.PendingHistory.Count);
        var recovered = f.Entries.Values.Single();
        if (id.HasValue)
            Assert.AreEqual(id.Value, recovered.DecisionId);
        if (stop is Stop.AfterReservation or Stop.BeforeResult)
        {
            Assert.AreEqual(DecisionReason.Interrupted, recovered.Reason);
            Assert.AreEqual(ReservationStatus.DispatchUnknown, f.State.Reservations.Single().Status);
        }
        else
            Assert.AreEqual(DecisionResult.Dispatched, recovered.Result);
    }

    [TestMethod]
    public async Task HistoryFailureStopsOtherSendsUntilPendingRecordIsRecovered()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other")) { FailHistory = true };
        Assert.AreEqual(OperationStatus.HistoryError, (await f.Execute()).Status);
        Assert.AreEqual(OperationStatus.HistoryError, (await f.Execute()).Status);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
        f.FailHistory = false;
        Assert.AreEqual(OperationStatus.Completed, (await f.Execute()).Status);
        Assert.AreEqual(2, f.GitHub.Posts.Distinct().Count());
        Assert.AreEqual(2, f.Entries.Count);
    }

    [TestMethod]
    public async Task MissingLaterHistoryStopsAllReadsBeforeAHostLimitCouldBeLost()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other"));
        f.GitHub.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        var sent = await f.Execute();
        Assert.AreEqual(2, f.State.Reservations.Count);
        var last = sent.Decisions.Last();
        f.Entries.Remove(last.DecisionId);
        f.GitHub.Candidates = new(ReadStatus.RateLimited, RetryAfterUtc: Due.AddMinutes(2));
        Assert.AreEqual(OperationStatus.HistoryError, (await f.Execute()).Status);
        Assert.AreEqual(0, f.GitHub.Searches.Count);

        f.Entries.Add(last.DecisionId, last);
        await f.Execute();
        Assert.AreEqual(Due.AddMinutes(2), f.State.RateLimits.Single().RetryAfterUtc);
        f.Now = Due.AddMinutes(1);
        await f.Execute();
        Assert.AreEqual(1, f.GitHub.Searches.Count);
    }

    [TestMethod]
    public async Task MissingHistoryForUnknownReservationStopsNewSendsEvenWithoutCandidates()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other"));
        f.GitHub.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        var original = (await f.Execute(new ManualRequest("A", Guid.NewGuid()))).Decisions.Single();
        f.Entries.Remove(original.DecisionId);
        var result = await f.Execute();
        Assert.AreEqual(OperationStatus.HistoryError, result.Status);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
        Assert.AreEqual(original.DecisionId, f.State.Reservations.Single().DecisionId);
        Assert.IsTrue(f.State.Schedules.All(s => s.NextRunAtUtc == Due));
    }

    [TestMethod]
    public async Task UnknownReservationBlocksSameTaskAndCountsAgainstOtherTasksEvenAfterExpiry()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B"));
        f.GitHub.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        var first = (await f.Execute(new ManualRequest("A", Guid.NewGuid()))).Decisions.Single();
        Assert.AreEqual(DecisionResult.DispatchUnknown, first.Result);
        f.Now = f.State.Reservations.Single().ExpiresAtUtc.AddMinutes(1);
        f.GitHub.Candidates = new(ReadStatus.Complete, [Active]);

        var report = await f.Execute();
        Assert.AreEqual(DecisionReason.UnresolvedReservation, report.Decisions.Single(d => d.TaskId == "A").Reason);
        var other = report.Decisions.Single(d => d.TaskId == "B");
        Assert.AreEqual(DecisionReason.LimitReached, other.Reason);
        Assert.AreEqual(1, other.Slots!.Reserved);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
        Assert.IsNull(f.State.Reservations.Single().RunId);
    }

    [TestMethod]
    public async Task RemovedTaskKeepsItsTargetAndRequiresConfirmedEvidence()
    {
        var f = new DispatchFixture();
        f.GitHub.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        var original = (await f.Execute()).Decisions.Single();
        f.Now = f.State.Reservations.Single().ExpiresAtUtc.AddMinutes(1);
        f.Snapshot = f.Snapshot with
        {
            Schedules = f.Snapshot.Schedules with { Schedules = [] },
            Settings = f.Snapshot.Settings with { Repositories = [] },
            State = f.State with { Schedules = [] }
        };

        await f.Execute();
        Assert.AreEqual(original.Target, f.GitHub.Searches.Single());
        var resolution = new ReservationResolution(original.DecisionId, ResolutionKind.ConfirmNotAccepted, Audit, f.Now);
        Assert.AreEqual(OperationStatus.InvalidRequest,
            await f.Reconciler.ResolveAsync(resolution with { Reason = "" }, default));
        f.GitHub.Candidates = new(ReadStatus.Incomplete);
        Assert.AreEqual(OperationStatus.Conflict, await f.Reconciler.ResolveAsync(resolution, default));
        Assert.AreEqual(1, f.State.Reservations.Count);
        f.GitHub.Candidates = new(ReadStatus.Complete, []);
        Assert.AreEqual(OperationStatus.Completed, await f.Reconciler.ResolveAsync(resolution, default));
        Assert.AreEqual(0, f.State.Reservations.Count);
        Assert.AreEqual(resolution, f.Entries[original.DecisionId].Resolution);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task MissingIdIsNotARejectionAndCandidateMustStillMatchWhenLinking()
    {
        var f = new DispatchFixture();
        f.GitHub.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.MissingRunId);
        var original = (await f.Execute()).Decisions.Single();
        f.Now = f.State.Reservations.Single().ExpiresAtUtc.AddMinutes(1);
        f.GitHub.Candidates = new(ReadStatus.Complete, [Active, Active with { Id = 5002 }]);
        var review = (await f.Reconciler.InspectAsync(default)).Single();
        Assert.AreEqual(2, review.Candidates.Data!.Count);
        Assert.IsNull(review.Reservation.RunId);
        Assert.AreEqual(OperationStatus.Conflict, await f.Reconciler.ResolveAsync(
            new(original.DecisionId, ResolutionKind.ConfirmNotAccepted, Audit, f.Now), default));

        var link = new ReservationResolution(original.DecisionId, ResolutionKind.LinkRun, Evidence, f.Now, Active.Id);
        f.GitHub.Candidates = new(ReadStatus.Complete, [Active with { Id = 5002 }]);
        Assert.AreEqual(OperationStatus.Conflict, await f.Reconciler.ResolveAsync(link, default));
        f.GitHub.Candidates = new(ReadStatus.Complete, [Active]);
        Assert.AreEqual(OperationStatus.Completed, await f.Reconciler.ResolveAsync(link, default));
        Assert.AreEqual(Active.Id, f.State.TrackedRuns.Single().RunId);
        Assert.AreEqual(Active.Id, f.State.Reservations.Single().RunId);
        Assert.AreEqual(link, f.Entries[original.DecisionId].Resolution);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task ThirdSlotMovesFromReservationToJobAndIsReleasedOnlyOnCompletion()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B")) { Now = Due.AddMinutes(-1) };
        var settings = f.Snapshot.Settings.Repositories.Single() with { MaxConcurrentJobs = 3 };
        f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { Repositories = [settings] } };
        WorkflowRun Running(long id) => Active with { Id = id, Jobs = [new(id, ActionStatus.InProgress)] };
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key,
            f.GitHub.Run is { Status: ActionStatus.InProgress } run
                ? [Running(101), Running(102), run] : [Running(101), Running(102)]));
        await f.Execute(new ManualRequest("B", Guid.NewGuid()));

        f.Now = Due;
        async Task Check(WorkflowRun? run, int running, int reserved, DecisionResult expected)
        {
            f.GitHub.Run = run;
            var record = (await f.Execute(new ManualRequest("A", Guid.NewGuid()))).Decisions.Single();
            Assert.AreEqual(new SlotUsage(running, 0, reserved, 3, true), record.Slots);
            Assert.AreEqual(expected, record.Result);
        }

        await Check(null, 2, 1, DecisionResult.SkippedCapacity);
        await Check(Active with { Jobs = [] }, 2, 1, DecisionResult.SkippedCapacity);
        await Check(Active, 3, 0, DecisionResult.SkippedCapacity);
        await Check(Active with { Status = ActionStatus.Completed, Jobs = [], Conclusion = "success" },
            2, 0, DecisionResult.Dispatched);
        CollectionAssert.AreEqual(new[] { "B", "A" }, f.GitHub.Posts);
        Assert.AreEqual("A", f.State.Reservations.Single().TaskId);
    }

    [TestMethod]
    public async Task DryRunCanReconcileCompletedRunsWhoseHistoryIsStillPending()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B")) { FailHistory = true };
        await f.Execute(new ManualRequest("A", Guid.NewGuid()));
        var before = f.Snapshot;
        Assert.AreEqual(1, f.State.PendingHistory.Count);
        f.GitHub.Run = Active with { Status = ActionStatus.Completed, Jobs = [], Conclusion = "success" };
        var request = new ManualRequest("B", Guid.NewGuid());
        var result = await f.Execute(request with { DryRun = true });
        Assert.AreEqual(DecisionResult.WouldDispatch, result.Decisions.Single().Result);
        Assert.AreSame(before, f.Snapshot);
        Assert.AreEqual(0, f.Entries.Count);
        f.FailHistory = false;
        Assert.AreEqual(DecisionResult.Dispatched, (await f.Execute(request)).Decisions.Single().Result);
    }

    [TestMethod]
    public async Task CompletedRunWithMissingConclusionIsCheckedAgain()
    {
        var f = new DispatchFixture();
        var original = (await f.Execute()).Decisions.Single();
        f.GitHub.Run = Active with { Status = ActionStatus.Completed, Jobs = [] };
        await f.Execute();
        Assert.AreEqual(1, f.State.TrackedRuns.Count);
        f.GitHub.Run = f.GitHub.Run with { Conclusion = "failure" };
        await f.Execute();
        Assert.AreEqual("failure", f.Entries[original.DecisionId].Conclusion);
        Assert.AreEqual(0, f.State.TrackedRuns.Count);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task ExpiredReservationAfterSuspensionIsNotSent()
    {
        var f = new DispatchFixture();
        f.AfterSave = state =>
        {
            if (state.Reservations.Any(r => r.Status == ReservationStatus.Reserved))
                f.Now = Due.AddMinutes(11);
        };
        var result = await f.Execute(new ManualRequest("A", Guid.NewGuid()));
        Assert.AreEqual(0, f.GitHub.Posts.Count);
        Assert.AreEqual(DecisionReason.Interrupted, result.Decisions.Single().Reason);
        Assert.AreEqual(0, f.State.Reservations.Count);
        Assert.AreEqual(Due, f.State.Schedules.Single().NextRunAtUtc);
    }

    [TestMethod]
    public async Task UnrecognizedConclusionDoesNotLeakIntoPendingHistory()
    {
        var f = new DispatchFixture();
        await f.Execute();
        f.GitHub.Run = Active with { Status = ActionStatus.Completed, Jobs = [], Conclusion = "dummy-secret" };
        f.FailHistory = true;
        Assert.AreEqual(OperationStatus.HistoryError, (await f.Execute()).Status);
        Assert.AreEqual("非表示", f.State.PendingHistory.Single().Conclusion);
    }

    [TestMethod]
    public async Task RunIsTrackedWithoutDueSchedulesAndJobIsNotCountedTwice()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B"));
        var sent = (await f.Execute(new ManualRequest("A", Guid.NewGuid()))).Decisions.Single();
        f.GitHub.Run = Active with { Jobs = [] };
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, [f.GitHub.Run!]));
        var waiting = (await f.Execute()).Decisions.Single(d => d.TaskId == "B");
        Assert.AreEqual(new SlotUsage(0, 0, 1, 1, true), waiting.Slots);

        f.Now = Due.AddMinutes(1);
        f.GitHub.Run = Active;
        var reflected = (await f.Execute(new ManualRequest("B", Guid.NewGuid()))).Decisions.Single();
        Assert.AreEqual(new SlotUsage(1, 0, 0, 1, true), reflected.Slots);
        Assert.AreEqual(ActionStatus.InProgress, f.Entries[sent.DecisionId].RunStatus);

        f.GitHub.Run = Active with { Status = ActionStatus.Completed, Jobs = [], Conclusion = "failure" };
        Assert.AreEqual(0, (await f.Execute()).Decisions.Count);
        Assert.AreEqual(0, f.State.TrackedRuns.Count);
        Assert.AreEqual(0, f.State.Reservations.Count);
        Assert.AreEqual("failure", f.Entries[sent.DecisionId].Conclusion);
        Assert.AreEqual(DecisionResult.Dispatched, f.Entries[sent.DecisionId].Result);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }
}
