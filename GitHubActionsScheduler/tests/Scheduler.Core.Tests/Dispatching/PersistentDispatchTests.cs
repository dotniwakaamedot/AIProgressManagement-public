using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;
using Scheduler.Core.Dispatching;
using Scheduler.Core.History;
using Scheduler.Core.Scheduling;
using Scheduler.Core.Storage;

namespace Scheduler.Core.Tests.Dispatching;

[TestClass]
public sealed class PersistentDispatchTests
{
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("scheduler-dispatch-");
    private readonly FakeGitHub github = new();
    private readonly DateTimeOffset due = new(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);
    private FileSchedulerStore Store => new(root.FullName);
    private JsonLinesHistoryStore History => new(Path.Combine(root.FullName, "history"));
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestCleanup]
    public void Cleanup() => root.Delete(recursive: true);

    private async Task<IStoreSession> Acquire() =>
        await Store.TryAcquireAsync(Token) ?? throw new AssertFailedException("排他競合");

    private Task<DispatchReport> Execute(DateTimeOffset now) =>
        new Dispatcher(Store, github, History, new ScheduleCalculator(), new CapacityEvaluator(),
            new TestClock(now)).ExecuteAsync(new ScheduledRequest(), Token);

    [TestInitialize]
    public async Task Seed()
    {
        await using var session = await Acquire();
        var data = await session.InitializeAsync(Token);
        // 履歴で非表示になる文字列。予約時の実際の対象を使わないと状態の保存に失敗する。
        var target = new WorkflowTarget(new("github.com", "example/token-test"), "ci.yml", "main");
        var task = new ScheduleDefinition("A", "確認", true, target, new IntervalSchedule(5), true,
            new Dictionary<string, System.Text.Json.JsonElement>());
        await session.SaveSettingsAsync(new SchedulerSnapshot(
            data.Schedules with { Schedules = [task] },
            data.Settings with { Repositories = [new(target.Repository, 1, true)] },
            data.State with { Schedules = [new(task.Id, due, TimeZoneInfo.Utc.Id)] }), 0, 0, Token);
    }

    [TestMethod]
    public async Task RestartAfterDeletionUpdatesOriginalDayAndReleasesCompletedRun()
    {
        var report = await Execute(due);
        Assert.AreEqual(OperationStatus.Completed, report.Status);
        var sent = report.Decisions.Single();
        Assert.AreEqual(DecisionResult.Dispatched, sent.Result);
        await using (var session = await Acquire())
        {
            var data = await session.LoadAsync(Token);
            Assert.AreEqual(sent.DecisionId, data.State.Reservations.Single().DecisionId);
            await session.SaveSettingsAsync(new SchedulerSnapshot(
                data.Schedules with { Schedules = [] }, data.Settings with { Repositories = [] },
                data.State with { Schedules = [] }), data.State.Generation, data.State.Revision, Token);
        }

        github.Run = new(sent.RunId!.Value, "ci.yml", "main", due, ActionStatus.Completed, [], "failure");
        Assert.AreEqual(OperationStatus.Completed, (await Execute(due.AddMinutes(2))).Status);
        await using var check = await Acquire();
        var state = (await check.LoadAsync(Token)).State;
        Assert.AreEqual(0, state.Reservations.Count + state.TrackedRuns.Count + state.PendingHistory.Count);
        var rows = await History.ReadAsync(new DateOnly(2026, 12, 13), Token).ToListAsync();
        var row = rows.Single();
        Assert.AreEqual(sent.DecisionId, row.DecisionId);
        Assert.AreEqual(DecisionResult.Dispatched, row.Result);
        Assert.AreEqual("failure", row.Conclusion);
        Assert.AreEqual("非表示", row.Target.Repository.Repository);
        Assert.AreEqual(1, github.Posts.Count);
    }

    [TestMethod]
    public async Task CompletedRunCannotBeLinkedAgainWhenHistoryHidesTheRepository()
    {
        var sent = (await Execute(due)).Decisions.Single();
        // 同じ秒の手動要求が応答を失い、直前に完了した Run が候補に現れた。
        var run = new WorkflowRun(sent.RunId!.Value, "ci.yml", "main", due,
            ActionStatus.Completed, [], "success");
        github.Run = run;
        github.Response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        var clock = new TestClock(due);
        var dispatcher = new Dispatcher(Store, github, History, new ScheduleCalculator(),
            new CapacityEvaluator(), clock);
        var manual = await dispatcher.ExecuteAsync(new ManualRequest("A", Guid.NewGuid()), Token);
        var unknown = manual.Decisions.Single();
        Assert.AreEqual(DecisionResult.DispatchUnknown, unknown.Result);

        github.Candidates = new(ReadStatus.Complete, [run]);
        var reconciler = new ReservationReconciler(Store, github, History, clock);
        var result = await reconciler.ResolveAsync(new(unknown.DecisionId, ResolutionKind.LinkRun,
            "GitHub の実行記録で対象と Run ID の一致を確認", due, run.Id), Token);

        Assert.AreEqual(OperationStatus.Conflict, result);
        await using var session = await Acquire();
        Assert.AreEqual(unknown.DecisionId, (await session.LoadAsync(Token)).State.Reservations.Single().DecisionId);
    }

    [TestMethod]
    public async Task LockedHistoryStopsDispatchUntilPersistedDecisionCanBeFlushed()
    {
        var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "history"));
        var path = Path.Combine(directory.FullName, "2026-12-13.jsonl");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.AreEqual(OperationStatus.HistoryError, (await Execute(due)).Status);
            Assert.AreEqual(OperationStatus.HistoryError, (await Execute(due.AddMinutes(5))).Status);
        }
        Assert.AreEqual(1, github.Posts.Count);
        await using (var session = await Acquire())
        {
            var state = (await session.LoadAsync(Token)).State;
            Assert.AreEqual(state.Reservations.Single().DecisionId, state.PendingHistory.Single().DecisionId);
        }
        Assert.AreEqual(OperationStatus.Completed, (await Execute(due.AddMinutes(5))).Status);
        Assert.AreEqual(1, github.Posts.Count);
        Assert.AreEqual(1, File.ReadAllLines(path).Length);
    }

    [TestMethod]
    public async Task ConcurrentEditorAndCorruptStateBothStopSending()
    {
        await using (var session = await Acquire())
            Assert.AreEqual(OperationStatus.Busy, (await Execute(due)).Status);
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "state.json"), "{");
        Assert.AreEqual(OperationStatus.StorageError, (await Execute(due)).Status);
        Assert.AreEqual(0, github.Posts.Count);
    }
}
