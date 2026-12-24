using System.Runtime.CompilerServices;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;
using Scheduler.Core.Dispatching;
using Scheduler.Core.Scheduling;

namespace Scheduler.Core.Tests.Dispatching;

internal sealed class FakeGitHub : IGitHubClient
{
    public List<string> Posts { get; } = [];
    public List<RepositoryKey> Reads { get; } = [];
    public List<WorkflowTarget> Searches { get; } = [];
    public DispatchResponse? Response { get; set; }
    public WorkflowRun? Run { get; set; }
    public ApiRead<IReadOnlyList<WorkflowRun>> Candidates { get; set; } = new(ReadStatus.Complete, []);
    public Func<RepositoryKey, ApiRead<RepositoryActivity>> Activity { get; set; } =
        key => new(ReadStatus.Complete, new(key, []));

    public Task<ApiRead<RepositoryActivity>> GetActivityAsync(RepositoryKey repository, CancellationToken ct)
    {
        Reads.Add(repository);
        return Task.FromResult(Activity(repository));
    }

    public Task<DispatchResponse> DispatchAsync(ScheduleDefinition schedule, CancellationToken ct)
    {
        Posts.Add(schedule.Id);
        return Task.FromResult(Response ?? new DispatchResponse(DispatchStatus.Accepted,
            5000 + Posts.Count, DecisionReason.Accepted));
    }

    public Task<ApiRead<WorkflowRun>> GetRunAsync(RepositoryKey repository, long runId, CancellationToken ct) =>
        Task.FromResult(Run?.Id == runId
            ? new ApiRead<WorkflowRun>(ReadStatus.Complete, Run)
            : new ApiRead<WorkflowRun>(ReadStatus.NotFound));

    public Task<ApiRead<IReadOnlyList<WorkflowRun>>> FindRunCandidatesAsync(
        WorkflowTarget target, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        Searches.Add(target);
        return Task.FromResult(Candidates with
        {
            Data = Candidates.Data?.Where(r => r.CreatedAtUtc >= fromUtc && r.CreatedAtUtc < toUtc).ToArray()
        });
    }

    public Task<ApiRead<RunnerSummary>> GetRunnersAsync(RepositoryKey repository, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<ApiRead<ConnectionReport>> DiagnoseAsync(ScheduleDefinition schedule, CancellationToken ct) =>
        throw new NotSupportedException();
}

// サービスだけを毎回作り直し、再起動後にも保存済みの状態、履歴、送信件数を引き継ぐ。
internal sealed class DispatchFixture : TimeProvider, ISchedulerStore, IStoreSession, IHistoryStore
{
    public static readonly DateTimeOffset Due = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
    public static ScheduleDefinition Schedule(string id = "A", string repo = "example/project") =>
        new(id, id, true, new(new("github.com", repo), "test.yml", "main"),
            new IntervalSchedule(5), true, new Dictionary<string, System.Text.Json.JsonElement>());

    public DispatchFixture(params ScheduleDefinition[] tasks)
    {
        if (tasks.Length == 0)
            tasks = [Schedule()];
        var repos = tasks.Select(s => s.Target.Repository)
            .DistinctBy(r => $"{r.Host}/{r.Repository}", StringComparer.OrdinalIgnoreCase)
            .Select(r => new RepositorySettings(r, 1, true)).ToArray();
        var schedules = tasks.Select(s => new ScheduleState(s.Id, s.Enabled ? Due : null, "UTC")).ToArray();
        Snapshot = new(new(1, 1, tasks), new(1, 1, repos), new(1, 1, 0, schedules, [], [], [], [], []));
    }

    public DateTimeOffset Now { get; set; } = Due;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public SchedulerSnapshot Snapshot { get; set; }
    public SchedulerState State => Snapshot.State;
    public FakeGitHub GitHub { get; } = new();
    public Dictionary<Guid, DecisionRecord> Entries { get; } = [];
    public string DataDirectory => throw new NotSupportedException();
    public bool Busy { get; set; }
    public Action<SchedulerState>? BeforeSave { get; set; }
    public Action<SchedulerState>? AfterSave { get; set; }
    public bool FailHistory { get; set; }

    public ReservationReconciler Reconciler => new(this, GitHub, this, this);

    public Task<DispatchReport> Execute(DispatchRequest? request = null) =>
        new Dispatcher(this, GitHub, this, new ScheduleCalculator(), new CapacityEvaluator(), this)
            .ExecuteAsync(request ?? new ScheduledRequest(), CancellationToken.None);

    public Task<IStoreSession?> TryAcquireAsync(CancellationToken ct)
    {
        if (Busy)
            return Task.FromResult<IStoreSession?>(null);
        Busy = true;
        return Task.FromResult<IStoreSession?>(this);
    }

    public ValueTask DisposeAsync()
    {
        Busy = false;
        return ValueTask.CompletedTask;
    }

    public Task<SchedulerSnapshot> LoadAsync(CancellationToken ct) => Task.FromResult(Snapshot);

    public Task<SchedulerState> SaveStateAsync(SchedulerState updated, long expectedRevision, CancellationToken ct)
    {
        if (!Busy || State.Revision != expectedRevision)
            throw new InvalidOperationException();
        BeforeSave?.Invoke(updated);
        Snapshot = Snapshot with { State = updated with { Revision = expectedRevision + 1 } };
        AfterSave?.Invoke(State);
        return Task.FromResult(State);
    }

    public Task<SchedulerSnapshot> InitializeAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<SchedulerSnapshot> SaveSettingsAsync(SchedulerSnapshot updated, long expectedGeneration,
        long expectedRevision, CancellationToken ct) => throw new NotSupportedException();

    public Task AppendAsync(DecisionRecord record, CancellationToken ct)
    {
        if (FailHistory)
            throw new IOException();
        Entries[record.DecisionId] = record;
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<DecisionRecord> ReadAsync(DateOnly day,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var entry in Entries.Values.Where(d => DateOnly.FromDateTime(d.EvaluatedAtUtc.UtcDateTime) == day))
            yield return entry;
    }
}
