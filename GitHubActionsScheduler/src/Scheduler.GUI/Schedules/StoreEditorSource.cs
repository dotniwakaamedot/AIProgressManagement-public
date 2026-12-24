using System.Text.Json;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;
using Scheduler.Core.Scheduling;
using Scheduler.Core.Storage;

namespace Scheduler.GUI.Schedules;

public sealed class StoreEditorSource(ISchedulerStore store, IGitHubClient? github, TimeProvider clock) : IEditorSource
{
    private static readonly CancellationToken Token = CancellationToken.None;
    private readonly ScheduleCalculator calculator = new();
    private readonly CapacityEvaluator capacity = new();

    public string? ApprovedHost => (github as IRepositoryCatalog)?.ApprovedHost;

    public Task<ApiRead<IReadOnlyList<string>>> ListRepositoriesAsync(
        string host, string owner, CancellationToken cancellationToken) =>
        LookupAsync(host, c => c.ListRepositoriesAsync(host, owner, cancellationToken), cancellationToken);

    public Task<ApiRead<ScheduleOptions>> GetScheduleOptionsAsync(RepositoryKey repository, CancellationToken token) =>
        LookupAsync(repository.Host, c => c.GetScheduleOptionsAsync(repository, token), token);

    public Task<ApiRead<DispatchForm>> GetDispatchFormAsync(WorkflowTarget target, CancellationToken token) =>
        LookupAsync(target.Repository.Host, c => c.GetDispatchFormAsync(target, token), token);

    private Task<ApiRead<T>> LookupAsync<T>(string host, Func<IRepositoryCatalog, Task<ApiRead<T>>> read,
        CancellationToken cancellationToken) where T : class => Task.Run(async () =>
    {
        if (github is not IRepositoryCatalog catalog ||
            !host.Equals(catalog.ApprovedHost, StringComparison.OrdinalIgnoreCase))
            return new ApiRead<T>(ReadStatus.ApiError);

        await using (var session = await store.TryAcquireAsync(cancellationToken))
        {
            if (session is null) throw new Operations.StoreBusyException();
            var state = (await session.LoadAsync(cancellationToken)).State;
            if (state.RateLimits.Any(r => r.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                && r.RetryAfterUtc > clock.GetUtcNow()))
                return new ApiRead<T>(ReadStatus.RateLimited);
        }

        var result = await read(catalog);
        if (result.RetryAfterUtc is { } until)
        {
            await using var session = await AcquireForResultAsync(until);
            if (session != null)
            {
                var state = (await session.LoadAsync(Token)).State;
                var updated = ExtendLimit(state, host, until);
                if (state != updated)
                    await session.SaveStateAsync(updated, state.Revision, Token);
            }
        }
        return result;
    }, cancellationToken);

    private static EditorResponse Local(SchedulerSnapshot snapshot) =>
        new(OperationStatus.Completed, new(snapshot, new Dictionary<RepositoryKey, SlotUsage>()));

    public Task<EditorResponse> LoadLocalAsync() => Task.Run(async () =>
    {
        await using var session = await store.TryAcquireAsync(Token);
        return session is null ? new EditorResponse(OperationStatus.Busy) : Local(await session.LoadAsync(Token));
    });

    // 起動・保存時は通信せず、明示的な再読込時にだけリポジトリ単位で枠を取得する。
    public Task<EditorResponse> LoadAsync() => Task.Run(async () =>
    {
        var local = await LoadLocalAsync();
        if (github is null || local.Data is not { Snapshot: var snapshot })
            return local;

        var usage = new Dictionary<RepositoryKey, SlotUsage>();
        var failures = new Dictionary<RepositoryKey, ReadStatus>();
        foreach (var settings in snapshot.Settings.Repositories)
        {
            var key = settings.Repository;
            if (snapshot.State.RateLimits.Any(r => r.Host.Equals(key.Host, StringComparison.OrdinalIgnoreCase)
                && r.RetryAfterUtc > clock.GetUtcNow()))
            {
                failures[key] = ReadStatus.RateLimited;
                continue;
            }

            var activity = await github.GetActivityAsync(key, Token);
            // 通信中は Dispatcher を妨げない。別の更新があれば古い取得結果を捨てる。
            await using var session = await AcquireForResultAsync(activity.RetryAfterUtc);
            if (session is null)
                return new EditorResponse(OperationStatus.Busy);
            var latest = await session.LoadAsync(Token);
            var changed = latest.State.Revision != snapshot.State.Revision;
            if (activity.RetryAfterUtc is { } until)
            {
                var state = ExtendLimit(latest.State, key.Host, until);
                if (state != latest.State)
                    latest = latest with { State = await session.SaveStateAsync(state, latest.State.Revision, Token) };
            }
            if (changed)
            {
                if (latest.State.Generation == snapshot.State.Generation && activity.Status != ReadStatus.Complete)
                    failures[key] = activity.Status;
                return new EditorResponse(OperationStatus.Completed,
                    new(latest, new Dictionary<RepositoryKey, SlotUsage>()) { Failures = failures });
            }
            snapshot = latest;

            // 同一の認証でエラーを繰り返さない。権限不足や部分取得も0件と表示しない。
            if (activity.Status != ReadStatus.Complete)
            {
                failures[key] = activity.Status;
                if (activity.Status == ReadStatus.AuthError)
                    break;
                continue;
            }
            // タスク未登録のリポジトリも枠を表示する。タスク固有の可否は参照しない。
            var probe = new ScheduleDefinition("", "", false, new(key, "", ""), new IntervalSchedule(1),
                false, new Dictionary<string, JsonElement>());
            if (capacity.Evaluate(probe, settings, activity, snapshot.State.Reservations).Slots is { } slots)
                usage.Add(key, slots);
            else
                failures[key] = ReadStatus.Incomplete;
        }
        return new EditorResponse(OperationStatus.Completed, new(snapshot, usage) { Failures = failures });
    });

    // 通常の再読込は競合をすぐ通知する。制限応答だけは有効な間、排他解放を待ち、
    // 最新版に解除時刻を反映してから戻る。GitHub の再照会はしない。
    private async Task<IStoreSession?> AcquireForResultAsync(DateTimeOffset? retryAfterUtc)
    {
        var session = await store.TryAcquireAsync(Token);
        while (session is null && retryAfterUtc > clock.GetUtcNow())
        {
            await Task.Delay(250, Token);
            session = await store.TryAcquireAsync(Token);
        }
        return session;
    }

    internal static SchedulerState ExtendLimit(SchedulerState state, string host, DateTimeOffset retryAfterUtc)
    {
        bool SameHost(RateLimit limit) => limit.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
        if (state.RateLimits.Any(limit => SameHost(limit) && limit.RetryAfterUtc >= retryAfterUtc))
            return state;
        var others = state.RateLimits.Where(limit => !SameHost(limit));
        return state with { RateLimits = [.. others, new RateLimit(host, retryAfterUtc.ToUniversalTime())] };
    }

    public Task<EditorResponse> SaveAsync(SettingsEdit edit) => Task.Run(async () =>
    {
        await using var session = await store.TryAcquireAsync(Token);
        if (session is null)
            return new EditorResponse(OperationStatus.Busy);
        var current = await session.LoadAsync(Token);
        if (current.State.Generation != edit.ExpectedGeneration || current.State.Revision != edit.ExpectedRevision)
            return new EditorResponse(OperationStatus.Conflict);

        var previous = current.Schedules.Schedules.ToDictionary(s => s.Id);
        var states = current.State.Schedules.ToDictionary(s => s.Id);
        var now = clock.GetUtcNow();
        var zone = clock.LocalTimeZone;
        var updated = current with
        {
            Schedules = current.Schedules with { Schedules = edit.Schedules },
            Settings = current.Settings with { Repositories = edit.Repositories },
            State = current.State with
            {
                Schedules = edit.Schedules.Select(s => calculator.ApplyEdit(previous.GetValueOrDefault(s.Id),
                    s, states.GetValueOrDefault(s.Id), now, zone)).ToArray()
            }
        };

        try
        {
            return Local(await session.SaveSettingsAsync(updated, edit.ExpectedGeneration, edit.ExpectedRevision, Token));
        }
        catch (StoreConflictException)
        {
            return new EditorResponse(OperationStatus.Conflict);
        }
    });
}
