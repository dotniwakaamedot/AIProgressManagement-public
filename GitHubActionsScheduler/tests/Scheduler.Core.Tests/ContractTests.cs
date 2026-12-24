using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.Tests;

[TestClass]
public sealed class ContractTests
{
    private static string Example(string file) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "v1", file));

    private static T RoundTrip<T>(string json) where T : class
    {
        var value = JsonSerializer.Deserialize<T>(json, SchedulerJson.Options);
        Assert.IsNotNull(value);
        var encoded = JsonSerializer.Serialize(value, SchedulerJson.Options);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(encoded)), typeof(T).Name);
        return JsonSerializer.Deserialize<T>(encoded, SchedulerJson.Options)!;
    }

    [TestMethod]
    public void SettingsShareRepositoryAndPreserveBothScheduleTypes()
    {
        var schedules = RoundTrip<SchedulesFile>(Example("schedules.json"));
        var settings = RoundTrip<RepositorySettingsFile>(Example("repository-settings.json"));
        Assert.AreEqual(SchedulerJson.SchemaVersion, schedules.SchemaVersion);
        Assert.AreEqual(schedules.SchemaVersion, settings.SchemaVersion);
        Assert.AreEqual(schedules.Generation, settings.Generation);
        var repository = settings.Repositories.Single();
        Assert.AreEqual(3, repository.MaxConcurrentJobs);
        Assert.IsTrue(repository.CountQueuedJobs);
        Assert.IsTrue(schedules.Schedules.All(s => s.Target.Repository == repository.Repository));

        var first = schedules.Schedules[0];
        Assert.AreEqual(new IntervalSchedule(5, new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero)), first.Schedule);
        Assert.IsTrue(first.CatchUp);
        Assert.IsFalse(first.Inputs["verbose"].GetBoolean());
        Assert.AreEqual(new DailySchedule(new TimeOnly(9, 0)), schedules.Schedules[1].Schedule);
    }

    [TestMethod]
    public void ReservationHistoryAndRunStayLinkedAcrossSnapshots()
    {
        var schedules = RoundTrip<SchedulesFile>(Example("schedules.json"));
        var state = RoundTrip<SchedulerState>(Example("state.json"));
        var decision = RoundTrip<DecisionRecord>(Example("2026-12-13.jsonl"));
        var activity = RoundTrip<RepositoryActivity>(Example("activity.json"));
        Assert.AreEqual(SchedulerJson.SchemaVersion, state.SchemaVersion);
        Assert.AreEqual(SchedulerJson.SchemaVersion, decision.SchemaVersion);
        Assert.AreEqual(schedules.Generation, state.Generation);
        var reservation = state.Reservations.Single();
        var tracked = state.TrackedRuns.Single();
        var schedule = schedules.Schedules.Single(s => s.Id == reservation.TaskId);
        Assert.AreEqual(reservation.TaskId, decision.TaskId);
        Assert.AreEqual(schedule.Target, reservation.Target);
        Assert.AreEqual(reservation.Target, decision.Target);
        Assert.AreEqual(reservation.Target, tracked.Target);
        Assert.AreEqual(reservation.DecisionId, tracked.DecisionId);
        Assert.AreEqual(reservation.DecisionId, decision.DecisionId);
        Assert.AreEqual(reservation.ScheduledAtUtc, decision.ScheduledAtUtc);
        Assert.AreEqual(reservation.Target.Repository, activity.Repository);
        Assert.AreEqual(reservation.RunId, decision.RunId);
        Assert.AreEqual(reservation.RunId, tracked.RunId);
        Assert.AreEqual(4L, decision.Window!.DueCount);
        Assert.AreEqual(3L, decision.Window.AggregatedCount);
        Assert.AreEqual(TimeSpan.Zero, decision.EvaluatedAtUtc.Offset);
        Assert.AreEqual(DecisionResult.Dispatched, decision.Result);
        Assert.IsNull(decision.Conclusion);
        var run = activity.Runs.Single();
        Assert.AreEqual(decision.RunId, run.Id);
        Assert.AreEqual(decision.Target.Workflow, run.Workflow);
        Assert.AreEqual(decision.Target.Ref, run.Ref);
        Assert.AreEqual(6_000_000_001L, run.Jobs.Single().Id);
        Assert.AreEqual(ActionStatus.InProgress, run.Jobs.Single().Status);
    }

    [TestMethod]
    public void UnknownManualDispatchKeepsRequestIdWithoutScheduleOrRun()
    {
        var source = JsonSerializer.Deserialize<DecisionRecord>(Example("2026-12-13.jsonl"), SchedulerJson.Options)!;
        var manual = source with
        {
            RequestId = Guid.NewGuid(), Trigger = Trigger.Manual, ScheduledAtUtc = null,
            Window = null, RunId = null, RunStatus = null, Result = DecisionResult.DispatchUnknown,
            Reason = DecisionReason.ResponseLost
        };
        var json = JsonSerializer.Serialize(manual, SchedulerJson.Options);
        Assert.AreEqual(manual, RoundTrip<DecisionRecord>(json));
    }

    [DataTestMethod]
    [DataRow("""{"type":"weekly","localTime":"09:00:00"}""")]
    [DataRow("""{"type":"daily"}""")]
    [DataRow("""{"type":"interval","intervalMinutes":1,"intervalMinutes":2}""")]
    [DataRow("""{"type":"interval","intervalMinutes":1,"localTime":"09:00:00"}""")]
    public void InvalidScheduleIsRejected(string json)
    {
        Assert.ThrowsException<JsonException>(() => JsonSerializer.Deserialize<ScheduleRule>(json, SchedulerJson.Options));
    }

    [DataTestMethod]
    [DataRow("Reserved, Dispatched")]
    [DataRow("DispatchUnknown, Dispatched")]
    [DataRow("dispatched")]
    [DataRow("1")]
    [DataRow("Unknown")]
    public void ReservationStatusMustBeOneDefinedName(string status)
    {
        var state = JsonNode.Parse(Example("state.json"))!;
        state["reservations"]![0]!["status"] = status;
        Assert.ThrowsException<JsonException>(() => state.Deserialize<SchedulerState>(SchedulerJson.Options));
    }

    [TestMethod]
    public void CombinedNamesCannotTurnRunOrJobIntoCompleted()
    {
        var activity = JsonNode.Parse(Example("activity.json"))!;
        var run = activity["runs"]![0]!;
        run["status"] = "Queued, InProgress";
        Assert.ThrowsException<JsonException>(() => activity.Deserialize<RepositoryActivity>(SchedulerJson.Options));

        run["status"] = "InProgress";
        run["jobs"]![0]!["status"] = "Queued, InProgress";
        Assert.ThrowsException<JsonException>(() => activity.Deserialize<RepositoryActivity>(SchedulerJson.Options));
    }

    [TestMethod]
    public void NullableStatusRejectsCombinedNamesAndAllowsNull()
    {
        var decision = JsonNode.Parse(Example("2026-12-13.jsonl"))!;
        decision["runStatus"] = "Queued, InProgress";
        Assert.ThrowsException<JsonException>(() => decision.Deserialize<DecisionRecord>(SchedulerJson.Options));
        decision["runStatus"] = null;
        Assert.IsNull(decision.Deserialize<DecisionRecord>(SchedulerJson.Options)!.RunStatus);
    }

    [TestMethod]
    public void NumericAndUndefinedEnumValuesAreRejected()
    {
        Assert.ThrowsException<JsonException>(() => JsonSerializer.Deserialize<ActionStatus>("5", SchedulerJson.Options));
        Assert.ThrowsException<JsonException>(() => JsonSerializer.Serialize((ReservationStatus)3, SchedulerJson.Options));
    }

    [TestMethod]
    public void DryRunReportDistinguishesEligibilityFromAcceptance()
    {
        var source = JsonSerializer.Deserialize<DecisionRecord>(Example("2026-12-13.jsonl"), SchedulerJson.Options)!;
        var preview = source with
        {
            Result = DecisionResult.WouldDispatch, Reason = DecisionReason.DryRun,
            RunId = null, RunStatus = null, Conclusion = null
        };
        var report = new DispatchReport(OperationStatus.Completed, [preview], DryRun: true);
        var restored = RoundTrip<DispatchReport>(JsonSerializer.Serialize(report, SchedulerJson.Options));
        Assert.IsTrue(restored.DryRun);
        Assert.AreEqual(preview, restored.Decisions.Single());
        Assert.AreNotEqual(DecisionResult.Dispatched, restored.Decisions.Single().Result);
    }

    [TestMethod]
    public void CompletedCandidateDoesNotRequireAKnownRunId()
    {
        var state = JsonSerializer.Deserialize<SchedulerState>(Example("state.json"), SchedulerJson.Options)!;
        var pending = state.Reservations.Single() with { Status = ReservationStatus.DispatchUnknown, RunId = null };
        var completed = new WorkflowRun(5_000_000_001, pending.Target.Workflow, pending.Target.Ref,
            pending.ReservedAtUtc, ActionStatus.Completed, [], "success");
        var review = new ReservationReview(pending, new ApiRead<IReadOnlyList<WorkflowRun>>(ReadStatus.Complete, [completed]));
        var restored = RoundTrip<ReservationReview>(JsonSerializer.Serialize(review, SchedulerJson.Options));
        Assert.IsNull(restored.Reservation.RunId);
        Assert.AreEqual(ReservationStatus.DispatchUnknown, restored.Reservation.Status);
        Assert.AreEqual(ActionStatus.Completed, restored.Candidates.Data!.Single().Status);
        Assert.AreEqual(completed.Id, restored.Candidates.Data!.Single().Id);
    }

    [TestMethod]
    public void DecisionHistoryCannotIncludeWorkflowInputs()
    {
        var node = JsonNode.Parse(Example("2026-12-13.jsonl"))!;
        node["inputs"] = new JsonObject();
        Assert.ThrowsException<JsonException>(() => node.Deserialize<DecisionRecord>(SchedulerJson.Options));
    }
}
