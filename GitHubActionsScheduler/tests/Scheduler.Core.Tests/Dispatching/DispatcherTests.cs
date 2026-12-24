using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using static Scheduler.Core.Tests.Dispatching.DispatchFixture;

namespace Scheduler.Core.Tests.Dispatching;

[TestClass]
public sealed class DispatcherTests
{
    [TestMethod]
    public async Task OlderDueTimeThenOlderDispatchWinsTheSharedSlot()
    {
        var a = Schedule();
        var b = Schedule("B") with { Target = a.Target with { Repository = new("GITHUB.COM", "EXAMPLE/PROJECT") } };
        var f = new DispatchFixture(b, a, Schedule("C", "example/other"));
        f.Snapshot = f.Snapshot with
        {
            State = f.State with
            {
                Schedules = [
                    new("B", Due, "UTC", LastDispatchedAtUtc: Due.AddMinutes(-20)),
                    new("A", Due, "UTC", LastDispatchedAtUtc: Due.AddMinutes(-30)),
                    new("C", Due.AddMinutes(-1), "UTC")
                ]
            }
        };

        var report = await f.Execute();

        Assert.AreEqual(OperationStatus.Completed, report.Status);
        CollectionAssert.AreEqual(new[] { "C", "A" }, f.GitHub.Posts);
        var skipped = report.Decisions.Single(d => d.TaskId == "B");
        Assert.AreEqual(DecisionReason.LimitReached, skipped.Reason);
        Assert.AreEqual(1, skipped.Slots!.Reserved);
        Assert.AreEqual(2, f.GitHub.Reads.Count);
        Assert.AreEqual(2, f.State.Reservations.Count);
        Assert.AreEqual(Due.AddMinutes(5), f.State.Schedules.Single(s => s.Id == "B").NextRunAtUtc);
        Assert.AreEqual(0, (await f.Execute()).Decisions.Count);
        Assert.AreEqual(2, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task DryRunSimulatesTheNextTasksCapacityWithoutPersistingOrSending()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B"));
        var initial = f.Snapshot;
        var report = await f.Execute(new ScheduledRequest(true));

        Assert.IsTrue(report.DryRun);
        var accepted = report.Decisions.Single(d => d.Result == DecisionResult.WouldDispatch);
        Assert.AreEqual(DecisionReason.DryRun, accepted.Reason);
        Assert.IsNull(accepted.RunId);
        Assert.IsNull(accepted.RunStatus);
        Assert.IsNull(accepted.Conclusion);
        Assert.AreEqual(1, report.Decisions.Single(d => d.Result == DecisionResult.SkippedCapacity).Slots!.Reserved);
        Assert.AreSame(initial, f.Snapshot);
        Assert.AreEqual(0, f.Entries.Count);
        Assert.AreEqual(0, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task ManualAndScheduledUseTheSameLockAndManualDoesNotConsumeTheSchedule()
    {
        var f = new DispatchFixture { Busy = true, Now = Due.AddMinutes(-2) };
        var request = new ManualRequest("A", Guid.NewGuid());
        Assert.AreEqual(OperationStatus.Busy, (await f.Execute()).Status);
        Assert.AreEqual(OperationStatus.Busy, (await f.Execute(request)).Status);
        Assert.AreEqual(0, f.GitHub.Reads.Count);
        f.Busy = false;

        var decision = (await f.Execute(request)).Decisions.Single();
        Assert.AreEqual(Trigger.Manual, decision.Trigger);
        Assert.AreEqual(request.RequestId, decision.RequestId);
        Assert.IsNull(decision.ScheduledAtUtc);
        Assert.AreEqual(Due, f.State.Schedules.Single().NextRunAtUtc);
        Assert.AreEqual(DecisionResult.SkippedDuplicate, (await f.Execute(request)).Decisions.Single().Result);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
        f.Now = Due;
        Assert.AreEqual(DecisionReason.LimitReached, (await f.Execute()).Decisions.Single().Reason);
    }

    [DataTestMethod]
    [DataRow(false, ReadStatus.Complete, DecisionResult.SkippedDisabled)]
    [DataRow(true, ReadStatus.AuthError, DecisionResult.AuthError)]
    [DataRow(true, ReadStatus.Complete, DecisionResult.SkippedCapacity)]
    public async Task ManualSkipsAreNotResubmitted(bool enabled, ReadStatus status, DecisionResult expected)
    {
        var f = new DispatchFixture(Schedule() with { Enabled = enabled });
        var request = new ManualRequest("A", Guid.NewGuid());
        f.GitHub.Activity = key => new(status, new(key,
            [new(1, "other.yml", "main", Due, ActionStatus.InProgress, [new(2, ActionStatus.InProgress)])]));
        var next = f.State.Schedules.Single().NextRunAtUtc;

        Assert.AreEqual(expected, (await f.Execute(request)).Decisions.Single().Result);
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, []));
        Assert.AreEqual(DecisionResult.SkippedDuplicate, (await f.Execute(request)).Decisions.Single().Result);
        Assert.AreEqual(next, f.State.Schedules.Single().NextRunAtUtc);
        Assert.AreEqual(0, f.GitHub.Posts.Count);
    }

    [DataTestMethod]
    [DataRow(true, 17, 1, Trigger.CatchUp)]
    [DataRow(false, 17, 0, Trigger.Scheduled)]
    [DataRow(false, 20, 1, Trigger.Scheduled)]
    public async Task MissedOccurrencesAreAggregated(bool catchUp, int minute, int posts, Trigger trigger)
    {
        var f = new DispatchFixture(Schedule() with { CatchUp = catchUp }) { Now = Due.AddMinutes(minute) };
        var record = (await f.Execute()).Decisions.Single();
        var latest = Due.AddMinutes(minute / 5 * 5);
        Assert.AreEqual(posts, f.GitHub.Posts.Count);
        if (posts == 0)
            Assert.AreEqual(DecisionResult.SkippedCatchUp, record.Result);
        else
            Assert.AreEqual(trigger, record.Trigger);
        Assert.AreEqual(latest, record.ScheduledAtUtc);
        Assert.AreEqual(new ScheduleWindow(Due, latest, minute / 5 + 1, minute / 5), record.Window);
        Assert.AreEqual(latest.AddMinutes(5), f.State.Schedules.Single().NextRunAtUtc);
    }

    [DataTestMethod]
    [DataRow(ReadStatus.ApiError, true, 1)]
    [DataRow(ReadStatus.Incomplete, true, 1)]
    [DataRow(ReadStatus.ApiError, false, 0)]
    [DataRow(ReadStatus.AuthError, true, 0)]
    [DataRow(ReadStatus.PermissionDenied, true, 0)]
    public async Task OnlyTransientGetFailuresRetryAndOtherRepositoriesProceed(
        ReadStatus status, bool catchUp, int retryCount)
    {
        var f = new DispatchFixture(Schedule() with { CatchUp = catchUp }, Schedule("C", "example/other"));
        f.GitHub.Activity = key => key.Repository == "example/project"
            ? new(status)
            : new(ReadStatus.Complete, new(key, []));
        var failure = (await f.Execute()).Decisions.Single(d => d.TaskId == "A");
        var auth = status is ReadStatus.AuthError or ReadStatus.PermissionDenied;
        Assert.AreEqual(auth ? DecisionResult.AuthError : DecisionResult.ApiError, failure.Result);
        Assert.IsNull(failure.Slots);
        CollectionAssert.AreEqual(new[] { "C" }, f.GitHub.Posts);

        f.Now = Due.AddMinutes(1);
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, []));
        var retry = await f.Execute();
        Assert.AreEqual(retryCount, retry.Decisions.Count);
        if (retryCount == 1)
            Assert.AreEqual(Due, retry.Decisions.Single().ScheduledAtUtc);
        Assert.AreEqual(1 + retryCount, f.GitHub.Posts.Count);
        Assert.AreEqual(Due.AddMinutes(5), f.State.Schedules.Single(s => s.Id == "A").NextRunAtUtc);
    }

    [TestMethod]
    public async Task ClientTimeoutDoesNotCancelUnrelatedRepositories()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other"));
        f.GitHub.Activity = key => key.Repository == "example/project"
            ? throw new TaskCanceledException()
            : new(ReadStatus.Complete, new(key, []));
        var report = await f.Execute();
        Assert.AreEqual(OperationStatus.Completed, report.Status);
        Assert.AreEqual(DecisionReason.ReadFailed, report.Decisions.First().Reason);
        Assert.AreEqual("B", f.GitHub.Posts.Single());
    }

    [TestMethod]
    public async Task DryRunPersistsOnlyServerBackoffAndNextExecutionHonorsIt()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other"));
        var before = f.State;
        f.GitHub.Activity = key => key.Repository == "example/other"
            ? new(ReadStatus.RateLimited, RetryAfterUtc: Due.AddMinutes(2))
            : new(ReadStatus.Complete, new(key, []));

        var result = await f.Execute(new ScheduledRequest(true));
        Assert.AreEqual(DecisionResult.WouldDispatch, result.Decisions.First().Result);
        Assert.AreEqual(DecisionReason.RateLimited, result.Decisions.Last().Reason);
        Assert.AreEqual(0, f.GitHub.Posts.Count + f.Entries.Count);
        Assert.AreEqual(before, f.State with { Revision = before.Revision, RateLimits = before.RateLimits });

        f.GitHub.Reads.Clear();
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, []));
        f.Now = Due.AddMinutes(1);
        var retry = await f.Execute();
        Assert.AreEqual(0, f.GitHub.Reads.Count);
        Assert.IsTrue(retry.Decisions.All(d => d.Reason == DecisionReason.RateLimited));
        Assert.AreEqual(0, f.GitHub.Posts.Count);
        f.Now = Due.AddMinutes(2);
        await f.Execute();
        Assert.AreEqual(2, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task RateLimitIsSharedAcrossRepositoriesAndSurvivesRestart()
    {
        var f = new DispatchFixture(Schedule(), Schedule("B", "example/other"));
        f.GitHub.Activity = _ => new(ReadStatus.RateLimited, RetryAfterUtc: Due.AddMinutes(2));
        await f.Execute();
        Assert.AreEqual(Due.AddMinutes(2), f.State.RateLimits.Single().RetryAfterUtc);
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, []));
        f.Now = Due.AddMinutes(1);
        await f.Execute();
        Assert.AreEqual(1, f.GitHub.Reads.Count);
        Assert.AreEqual(0, f.GitHub.Posts.Count);

        f.Now = Due.AddMinutes(2);
        await f.Execute();
        Assert.AreEqual(2, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task RetryCrossingTheNextOccurrenceDuringGetSendsOnlyTheLatest()
    {
        var f = new DispatchFixture();
        f.GitHub.Activity = _ => new(ReadStatus.ApiError);
        await f.Execute();
        f.Now = Due.AddMinutes(5).AddSeconds(-1);
        f.GitHub.Activity = key =>
        {
            f.Now = Due.AddMinutes(5);
            return new(ReadStatus.Complete, new(key, []));
        };

        var decision = (await f.Execute()).Decisions.Single();
        Assert.AreEqual(Due.AddMinutes(5), decision.ScheduledAtUtc);
        Assert.AreEqual(Trigger.Scheduled, decision.Trigger);
        Assert.AreEqual(Due.AddMinutes(10), f.State.Schedules.Single().NextRunAtUtc);
        Assert.AreEqual(0, (await f.Execute()).Decisions.Count);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }

    [TestMethod]
    public async Task NextNormalScheduleSupersedesTransientFailure()
    {
        var f = new DispatchFixture();
        f.GitHub.Activity = _ => new(ReadStatus.ApiError);
        await f.Execute();
        f.Now = Due.AddMinutes(5);
        f.GitHub.Activity = key => new(ReadStatus.Complete, new(key, []));
        var current = (await f.Execute()).Decisions.Single();
        Assert.AreEqual(Due.AddMinutes(5), current.ScheduledAtUtc);
        Assert.AreEqual(Trigger.Scheduled, current.Trigger);
        Assert.AreEqual(1, f.GitHub.Posts.Count);
        Assert.IsNull(f.State.Schedules.Single().RetryScheduledAtUtc);
    }

    [TestMethod]
    public async Task RejectedPostReleasesSlotAndDoesNotRetry()
    {
        var f = new DispatchFixture();
        f.GitHub.Response = new(DispatchStatus.Rejected, Reason: DecisionReason.Rejected);
        Assert.AreEqual(DecisionResult.DispatchError, (await f.Execute()).Decisions.Single().Result);
        Assert.AreEqual(0, f.State.Reservations.Count);
        Assert.AreEqual(Due.AddMinutes(5), f.State.Schedules.Single().NextRunAtUtc);
        f.Now = Due.AddMinutes(1);
        await f.Execute();
        Assert.AreEqual(1, f.GitHub.Posts.Count);
    }
}
