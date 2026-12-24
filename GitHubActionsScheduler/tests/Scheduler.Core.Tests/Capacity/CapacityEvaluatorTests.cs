using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.Tests.Capacity;

[TestClass]
public sealed class CapacityEvaluatorTests
{
    private static readonly RepositoryKey Repo = new("github.example.com", "example/project");
    private static readonly WorkflowTarget Target = new(Repo, "build.yml", "main");
    private static readonly ScheduleDefinition Schedule = new("task", "定期", true, Target,
        new IntervalSchedule(5), true, new Dictionary<string, JsonElement>());
    private static readonly RepositorySettings Settings = new(Repo, 3, true);
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const string Worker = "codex-issues.yml";

    private static Reservation Hold(long? runId = 10, string taskId = "other") =>
        new(Guid.NewGuid(), taskId, Target, Now, Now.AddMinutes(5),
            ReservationStatus.Dispatched, RunId: runId);

    private static WorkflowRun Run(long id, params WorkflowJob[] jobs) =>
        new(id, Target.Workflow, Target.Ref, Now, ActionStatus.InProgress, jobs);

    private static CapacityDecision Evaluate(WorkflowRun[] runs, Reservation[] reservations,
        bool countQueued = true, int limit = 3, ScheduleDefinition? schedule = null) =>
        new CapacityEvaluator().Evaluate(schedule ?? Schedule,
            new RepositorySettings(Repo, limit, countQueued),
            new(ReadStatus.Complete, new(Repo, runs)), reservations);

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HoldTransfersToJobAndReleasesOnCompletion(bool countQueued)
    {
        var external = Run(20, new WorkflowJob(21, ActionStatus.InProgress), new WorkflowJob(22, ActionStatus.InProgress));
        var hold = Hold();
        var full = new CapacityDecision(CapacityStatus.LimitReached, new(2, 0, 1, 3, countQueued));
        Assert.AreEqual(full, Evaluate([external], [hold], countQueued));
        Assert.AreEqual(full, Evaluate([external, Run(10)], [hold], countQueued));

        var job = new WorkflowJob(11, ActionStatus.InProgress);
        Assert.AreEqual(new CapacityDecision(CapacityStatus.LimitReached, new(3, 0, 0, 3, countQueued)),
            Evaluate([external, Run(10, job)], [hold], countQueued));
        var complete = Run(10, job with { Status = ActionStatus.Completed }) with { Status = ActionStatus.Completed };
        Assert.AreEqual(new CapacityDecision(CapacityStatus.Available, new(2, 0, 0, 3, countQueued)),
            Evaluate([external, complete], [hold], countQueued));
    }

    [DataTestMethod]
    [DataRow(ActionStatus.Requested)]
    [DataRow(ActionStatus.Queued)]
    [DataRow(ActionStatus.Waiting)]
    [DataRow(ActionStatus.Pending)]
    public void WaitingJobReplacesReservationEvenWhenExcludedFromLimit(ActionStatus status)
    {
        var waiting = Run(10, new WorkflowJob(11, status)) with { Status = status };
        Assert.AreEqual(new CapacityDecision(CapacityStatus.LimitReached, new(0, 1, 0, 1, true)),
            Evaluate([waiting], [Hold()], true, 1));
        Assert.AreEqual(new CapacityDecision(CapacityStatus.Available, new(0, 1, 0, 1, false)),
            Evaluate([waiting], [Hold()], false, 1));
    }

    [TestMethod]
    public void SharedLimitIncludesOtherTasksAndExternalJobsOnlyInTheSameRepository()
    {
        var alias = new RepositoryKey(" GITHUB.example.COM ", "Example/PROJECT");
        var shared = Hold() with { Target = new(alias, "deploy.yml", "test") };
        var otherRepo = Hold() with { Target = Target with { Repository = Repo with { Repository = "other/repo" } } };
        var otherHost = Hold() with { Target = Target with { Repository = Repo with { Host = "github.com" } } };
        var external = Run(20, new WorkflowJob(21, ActionStatus.InProgress)) with { Workflow = "external.yml" };
        var decision = new CapacityEvaluator().Evaluate(Schedule, new(alias, 2, true),
            new(ReadStatus.Complete, new(alias, [external])), [shared, otherHost, otherRepo]);
        Assert.AreEqual(new CapacityDecision(CapacityStatus.LimitReached, new(1, 0, 1, 2, true)), decision);
    }

    [DataTestMethod]
    [DataRow(ReservationStatus.Reserved)]
    [DataRow(ReservationStatus.DispatchUnknown)]
    [DataRow(ReservationStatus.Dispatched)]
    public void HoldWithoutConfirmedIdBlocksSameTaskAndKeepsSlotForOtherTasks(ReservationStatus status)
    {
        var hold = Hold(null, Schedule.Id) with { Status = status };
        var candidate = Run(10, new WorkflowJob(11, ActionStatus.InProgress));
        var slots = new SlotUsage(1, 0, 1, 3, true);
        Assert.AreEqual(new CapacityDecision(CapacityStatus.UnresolvedReservation, slots),
            Evaluate([candidate], [hold]));
        Assert.AreEqual(new CapacityDecision(CapacityStatus.Available, slots),
            Evaluate([candidate], [hold], schedule: Schedule with { Id = "another" }));
        var moved = hold with { Target = Target with { Repository = new("github.com", "example/project") } };
        Assert.AreEqual(new CapacityDecision(CapacityStatus.UnresolvedReservation, new(0, 0, 0, 3, true)),
            Evaluate([], [moved]));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SerialJobGapKeepsOneSlotWithOrWithoutAReservation(bool countQueued)
    {
        var gap = Run(10, new WorkflowJob(11, ActionStatus.Completed));
        var expected = new CapacityDecision(CapacityStatus.LimitReached, new(0, 0, 1, 1, countQueued));
        Assert.AreEqual(expected, Evaluate([gap], [Hold()], countQueued, 1));
        Assert.AreEqual(expected, Evaluate([gap], [], countQueued, 1));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void WorkerNeverOverlapsEvenAcrossRefsOrWithSpareCapacity(bool countQueued)
    {
        var worker = Schedule with { Target = Target with { Workflow = Worker } };
        var run = Run(10) with { Workflow = ".github/workflows/codex-issues.yml", Ref = "other" };
        var reservation = Hold() with { Target = worker.Target };
        Assert.AreEqual(CapacityStatus.WorkerActive,
            Evaluate([], [reservation], countQueued, schedule: worker).Status);
        foreach (var active in new[]
        {
            run,
            run with { Jobs = [new(11, ActionStatus.InProgress)] },
            run with { Jobs = [new(11, ActionStatus.Queued)], Status = ActionStatus.Queued },
            run with { Jobs = [new(11, ActionStatus.Completed)] }
        })
        {
            Assert.AreEqual(CapacityStatus.WorkerActive, Evaluate([active], [], countQueued, schedule: worker).Status);
            Assert.AreEqual(CapacityStatus.Available, Evaluate([active], [], countQueued).Status);
        }

        var finished = run with { Status = ActionStatus.Completed, Conclusion = "cancelled" };
        Assert.AreEqual(CapacityStatus.Available, Evaluate([finished], [reservation], countQueued, schedule: worker).Status);
        var unrelated = run with { Workflow = "reusable-codex-issues.yml" };
        Assert.AreEqual(CapacityStatus.Available, Evaluate([unrelated], [], countQueued, schedule: worker).Status);
    }

    [TestMethod]
    public void IncompleteOrUnrelatedSnapshotsCannotAuthorizeDispatch()
    {
        var evaluator = new CapacityEvaluator();
        var snapshot = new RepositoryActivity(Repo, []);
        var unknown = new CapacityDecision(CapacityStatus.Unavailable, null);
        foreach (var status in Enum.GetValues<ReadStatus>().Where(s => s != ReadStatus.Complete))
            Assert.AreEqual(unknown, evaluator.Evaluate(Schedule, Settings, new(status, snapshot), []));
        Assert.AreEqual(unknown, evaluator.Evaluate(Schedule, Settings, new(ReadStatus.Complete), []));
        var other = Repo with { Repository = "example/other" };
        Assert.AreEqual(unknown, evaluator.Evaluate(Schedule, Settings,
            new(ReadStatus.Complete, snapshot with { Repository = other }), []));
        Assert.AreEqual(unknown, evaluator.Evaluate(Schedule, Settings with { Repository = other },
            new(ReadStatus.Complete, snapshot), []));
        Assert.AreEqual(unknown, Evaluate([], [], limit: 0));
        Assert.AreEqual(unknown, Evaluate([Run(10) with { Status = (ActionStatus)100 }], []));
        Assert.AreEqual(unknown, Evaluate([Run(10, new WorkflowJob(11, (ActionStatus)100))], []));
    }

    [TestMethod]
    public void DuplicateIdsAreCountedOnceAndContradictionsRejectTheSnapshot()
    {
        var job = new WorkflowJob(11, ActionStatus.InProgress);
        var run = Run(10, job, job);
        var hold = Hold(20);
        Assert.AreEqual(new CapacityDecision(CapacityStatus.Available, new(1, 0, 1, 3, true)),
            Evaluate([run, run], [hold, hold]));
        var unknown = new CapacityDecision(CapacityStatus.Unavailable, null);
        Assert.AreEqual(unknown, Evaluate([run, Run(10)], []));
        Assert.AreEqual(unknown, Evaluate([run, Run(20, job)], []));
        Assert.AreEqual(unknown, Evaluate([run with { Status = ActionStatus.Completed }], []));
        Assert.AreEqual(unknown, Evaluate([], [hold, hold with { RunId = 30 }]));
    }
}
