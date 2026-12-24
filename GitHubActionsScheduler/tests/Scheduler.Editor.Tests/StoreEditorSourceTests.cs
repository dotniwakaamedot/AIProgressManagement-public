using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.Storage;
using Scheduler.GUI.Schedules;

namespace Scheduler.Editor.Tests;

[TestClass]
public class StoreEditorSourceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 8, 55, 0, TimeSpan.Zero);
    private static readonly RepositoryKey Repo = new("github.example.com", "example/project");
    private static readonly RepositorySettings Settings = new(Repo, 3, false);
    private static readonly ScheduleDefinition Schedule = new("a", "定期", true,
        new(Repo, "check.yml", "main"), new IntervalSchedule(5), true,
        new Dictionary<string, JsonElement> { ["mode"] = JsonSerializer.SerializeToElement("test") });
    private readonly TestClock clock = new();
    private readonly FileSchedulerStore store = new(Directory.CreateTempSubdirectory().FullName);
    private readonly ActivityClient client = new();
    private StoreEditorSource Source => new(store, client, clock);

    [TestInitialize]
    public async Task Initialize()
    {
        await using var session = await store.TryAcquireAsync(default);
        await session!.InitializeAsync(default);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(store.DataDirectory, true);

    [TestMethod]
    public async Task ReopenPreservesInputsAndOnlyTimeChangesResetTheSchedule()
    {
        var first = await Source.SaveAsync(new(0, 0, [Schedule], [Settings]));
        Assert.AreEqual(OperationStatus.Completed, first.Status);
        var restart = new StoreEditorSource(new FileSchedulerStore(store.DataDirectory), null, clock);
        var loaded = (await restart.LoadAsync()).Data!.Snapshot;
        var task = loaded.Schedules.Schedules.Single();
        Assert.AreEqual(Schedule.Id, task.Id);
        Assert.IsTrue(task.CatchUp);
        Assert.AreEqual("test", task.Inputs["mode"].GetString());
        Assert.AreEqual(Start.AddMinutes(5), loaded.State.Schedules.Single().NextRunAtUtc);

        clock.Now = Start.AddMinutes(2);
        var renamed = await Source.SaveAsync(new(1, 1, [task with { Name = "新名称" }], [Settings]));
        Assert.AreEqual(Start.AddMinutes(5), renamed.Data!.Snapshot.State.Schedules.Single().NextRunAtUtc);
        var changed = await Source.SaveAsync(new(2, 2, [task with { Schedule = new IntervalSchedule(10) }], [Settings]));
        Assert.AreEqual(Start.AddMinutes(12), changed.Data!.Snapshot.State.Schedules.Single().NextRunAtUtc);
        var off = await Source.SaveAsync(new(3, 3, [task with { Enabled = false }], [Settings]));
        Assert.IsNull(off.Data!.Snapshot.State.Schedules.Single().NextRunAtUtc);
        Assert.AreEqual(0, client.Calls);
    }

    [TestMethod]
    public async Task ConcurrentDispatchRejectsStaleEditsAndDeletionRetainsTheReservation()
    {
        var saved = await Source.SaveAsync(new(0, 0, [Schedule], [Settings]));
        var state = saved.Data!.Snapshot.State;
        var edit = new SettingsEdit(state.Generation, state.Revision, [], [Settings]);
        var reservation = new Reservation(Guid.NewGuid(), Schedule.Id, Schedule.Target, Start,
            Start.AddMinutes(10), ReservationStatus.DispatchUnknown, RequestId: Guid.NewGuid());
        await using (var session = await store.TryAcquireAsync(default))
        {
            Assert.AreEqual(OperationStatus.Busy, (await Source.SaveAsync(edit)).Status);
            Assert.AreEqual(OperationStatus.Busy, (await Source.LoadAsync()).Status);
            state = await session!.SaveStateAsync(state with { Reservations = [reservation] }, state.Revision, default);
        }
        Assert.AreEqual(OperationStatus.Conflict, (await Source.SaveAsync(edit)).Status);
        Assert.AreEqual(1, (await Source.LoadLocalAsync()).Data!.Snapshot.Schedules.Schedules.Count);
        var deleted = await Source.SaveAsync(edit with { ExpectedRevision = state.Revision });
        Assert.AreEqual(OperationStatus.Completed, deleted.Status);
        var current = (await Source.LoadAsync()).Data!;
        Assert.AreEqual(0, current.Snapshot.Schedules.Schedules.Count);
        Assert.AreEqual(0, current.Snapshot.State.Schedules.Count);
        Assert.AreEqual(reservation, current.Snapshot.State.Reservations.Single());
        Assert.AreEqual(new SlotUsage(0, 0, 1, 3, false), current.Usage[Repo]);
    }

    [TestMethod]
    public async Task ReloadCountsSharedJobsOnceAndDistinguishesIncompleteFromZero()
    {
        await Source.SaveAsync(new(0, 0, [Schedule, Schedule with { Id = "b" }], [Settings]));
        Assert.AreEqual(0, (await Source.LoadLocalAsync()).Data!.Usage.Count);
        Assert.AreEqual(0, client.Calls);

        var run = new WorkflowRun(1, "check.yml", "main", Start, ActionStatus.InProgress,
            [new(1, ActionStatus.InProgress), new(2, ActionStatus.Queued)]);
        client.Read = key => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.Complete, new(key, [run])));
        var result = (await Source.LoadAsync()).Data!;
        Assert.AreEqual(1, client.Calls);
        Assert.AreEqual(new SlotUsage(1, 1, 0, 3, false), result.Usage[Repo]);
        client.Read = key => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.Incomplete, new(key, [])));
        Assert.AreEqual(0, (await Source.LoadAsync()).Data!.Usage.Count);
        client.Read = key => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.Complete, new(key, [])));
        Assert.AreEqual(new SlotUsage(0, 0, 0, 3, false), (await Source.LoadAsync()).Data!.Usage[Repo]);
    }

    [TestMethod]
    public async Task RateLimitIsSavedAcrossReloadsAndAuthenticationFailureStopsFurtherQueries()
    {
        var other = new RepositoryKey(Repo.Host.ToUpperInvariant(), "example/other");
        await Source.SaveAsync(new(0, 0, [], [Settings, new(other, 2, true)]));
        var until = Start.AddHours(1);
        client.Read = _ => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.RateLimited, RetryAfterUtc: until));
        var result = (await Source.LoadAsync()).Data!;
        Assert.AreEqual(0, result.Usage.Count);
        Assert.AreEqual(ReadStatus.RateLimited, result.Failures[Repo]);
        Assert.AreEqual(ReadStatus.RateLimited, result.Failures[other]);
        Assert.AreEqual(until, result.Snapshot.State.RateLimits.Single().RetryAfterUtc);
        Assert.AreEqual(0, (await Source.LoadAsync()).Data!.Usage.Count);
        Assert.AreEqual(1, client.Calls);
        clock.Now = until;
        client.Read = _ => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.AuthError));
        Assert.AreEqual(ReadStatus.AuthError, (await Source.LoadAsync()).Data!.Failures[Repo]);
        Assert.AreEqual(2, client.Calls);
        client.Read = _ => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.PermissionDenied));
        Assert.AreEqual(ReadStatus.PermissionDenied, (await Source.LoadAsync()).Data!.Failures[other]);
    }

    [TestMethod]
    public async Task RateLimitSurvivesLockHeldAfterResponseAndRestart()
    {
        await Source.SaveAsync(new(0, 0, [], [Settings]));
        var acquired = new TaskCompletionSource<IStoreSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var until = Start.AddHours(1);
        client.Read = async _ =>
        {
            var session = await store.TryAcquireAsync(default);
            acquired.SetResult(session!);
            return new(ReadStatus.RateLimited, RetryAfterUtc: until);
        };
        var loading = Source.LoadAsync();
        await using (var held = await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            var state = (await held.LoadAsync(default)).State;
            await held.SaveStateAsync(state with { LastStartedAtUtc = Start }, state.Revision, default);
            await Task.Delay(300);
            Assert.IsFalse(loading.IsCompleted);
        }
        var result = await loading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ReadStatus.RateLimited, result.Data!.Failures[Repo]);
        var reopened = new StoreEditorSource(new FileSchedulerStore(store.DataDirectory), client, clock);
        var data = (await reopened.LoadAsync()).Data!;
        Assert.AreEqual(1, client.Calls);
        Assert.AreEqual(Start, data.Snapshot.State.LastStartedAtUtc);
        Assert.AreEqual(until, data.Snapshot.State.RateLimits.Single().RetryAfterUtc);
    }

    [TestMethod]
    public async Task NetworkDoesNotHoldStoreLockOrOverwriteConcurrentUpdates()
    {
        await Source.SaveAsync(new(0, 0, [Schedule], [Settings]));
        var longer = new RateLimit(Repo.Host.ToUpperInvariant(), Start.AddHours(2));
        client.Read = async _ =>
        {
            await using var session = await store.TryAcquireAsync(default);
            Assert.IsNotNull(session);
            var state = (await session.LoadAsync(default)).State;
            await session.SaveStateAsync(state with { LastStartedAtUtc = Start, RateLimits = [longer] },
                state.Revision, default);
            return new(ReadStatus.RateLimited, RetryAfterUtc: Start.AddHours(1));
        };
        var loaded = (await Source.LoadAsync()).Data!;
        Assert.AreEqual(Start, loaded.Snapshot.State.LastStartedAtUtc);
        Assert.AreEqual(longer, loaded.Snapshot.State.RateLimits.Single());
        Assert.AreEqual(0, loaded.Usage.Count);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [TestMethod]
    public async Task RepositoryLookupSharesHostRateLimitWithReload()
    {
        await Source.SaveAsync(new(0, 0, [], [Settings]));
        var blocked = await Source.ListRepositoriesAsync("other.example.com", "example", default);
        Assert.AreEqual(ReadStatus.ApiError, blocked.Status);
        var result = await Source.ListRepositoriesAsync(Repo.Host, "example", default);
        Assert.AreEqual(ReadStatus.RateLimited, result.Status);
        var retry = await Source.ListRepositoriesAsync(Repo.Host, "other", default);
        Assert.AreEqual(ReadStatus.RateLimited, retry.Status);
        var data = (await Source.LoadAsync()).Data!;
        Assert.AreEqual(ReadStatus.RateLimited, data.Failures[Repo]);
        Assert.AreEqual(1, client.Calls);
    }

    private sealed class ActivityClient : IGitHubClient, IRepositoryCatalog
    {
        public string ApprovedHost => Repo.Host;
        public Task<ApiRead<ScheduleOptions>> GetScheduleOptionsAsync(RepositoryKey repository, CancellationToken token)
            => throw new NotSupportedException();
        public Task<ApiRead<DispatchForm>> GetDispatchFormAsync(WorkflowTarget target, CancellationToken token)
            => throw new NotSupportedException();
        public Task<ApiRead<IReadOnlyList<string>>> ListRepositoriesAsync(
            string host, string owner, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ApiRead<IReadOnlyList<string>>(
                ReadStatus.RateLimited, RetryAfterUtc: Start.AddHours(1)));
        }

        public int Calls { get; private set; }
        public Func<RepositoryKey, Task<ApiRead<RepositoryActivity>>> Read { get; set; } =
            key => Task.FromResult(new ApiRead<RepositoryActivity>(ReadStatus.Complete, new(key, [])));

        public Task<ApiRead<RepositoryActivity>> GetActivityAsync(RepositoryKey repository, CancellationToken token)
        {
            Calls++;
            return Read(repository);
        }

        public Task<ApiRead<ConnectionReport>> DiagnoseAsync(ScheduleDefinition task, CancellationToken token)
            => throw new NotSupportedException();
        public Task<ApiRead<RunnerSummary>> GetRunnersAsync(RepositoryKey key, CancellationToken token)
            => throw new NotSupportedException();
        public Task<ApiRead<WorkflowRun>> GetRunAsync(RepositoryKey key, long id, CancellationToken token)
            => throw new NotSupportedException();
        public Task<ApiRead<IReadOnlyList<WorkflowRun>>> FindRunCandidatesAsync(
            WorkflowTarget target, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
            => throw new NotSupportedException();
        public Task<DispatchResponse> DispatchAsync(ScheduleDefinition task, CancellationToken token)
            => throw new NotSupportedException();
    }
}
