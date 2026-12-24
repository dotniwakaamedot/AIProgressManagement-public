using Scheduler.Core.Contracts;
using static Scheduler.Core.Dispatching.DispatchState;

namespace Scheduler.Core.Dispatching;

/// <summary>定期・手動とも読み込みから最後の履歴確定まで同じ排他を保持する。</summary>
public sealed class Dispatcher(ISchedulerStore store, IGitHubClient github, IHistoryStore history,
    IScheduleCalculator calculator, ICapacityEvaluator capacity, TimeProvider clock) : IDispatcher
{
    public async Task<DispatchReport> ExecuteAsync(DispatchRequest request, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var decisions = new List<DecisionRecord>();
        DispatchReport Report(OperationStatus status) => new(status, decisions, request.DryRun);
        var manual = request as ManualRequest;
        if (request is not ScheduledRequest && (manual is null || manual.RequestId == Guid.Empty
            || string.IsNullOrWhiteSpace(manual.TaskId)))
            return Report(OperationStatus.InvalidRequest);

        try
        {
            await using var session = await store.TryAcquireAsync(ct);
            if (session is null)
                return Report(OperationStatus.Busy);

            var snapshot = await session.LoadAsync(ct);
            var tasks = snapshot.Schedules.Schedules;
            if (manual is not null && !tasks.Any(t => t.Id == manual.TaskId))
                return Report(OperationStatus.InvalidRequest);

            var now = clock.GetUtcNow();
            var state = snapshot.State;
            if (!request.DryRun)
            {
                state = await SaveAsync(session, state with { LastStartedAtUtc = now }, ct);
                state = await FlushAsync(session, state, history, ct);
            }
            state = await ReservationReconciler.ReconcileAsync(snapshot with { State = state },
                github, history, now, ct);

            var plans = new Queue<DispatchPlan>(DispatchPlan.Create(calculator, tasks, ref state,
                manual, clock.GetUtcNow(), clock.LocalTimeZone));
            if (!request.DryRun)
                state = await CommitAsync(session, state, ct);

            var activity = new Dictionary<RepositoryKey, ApiRead<RepositoryActivity>>();
            while (plans.TryPeek(out var plan))
            {
                ct.ThrowIfCancellationRequested();
                var settings = snapshot.Settings.Repositories.Single(s =>
                    SameRepository(s.Repository, plan.Task.Target.Repository));
                var check = await CheckAsync(plan, state, settings, activity, clock.GetUtcNow(), ct);
                state = WithLimit(state, settings.Repository.Host, check.RetryAfterUtc);
                var time = clock.GetUtcNow();
                if (plan.Due?.NextRunAtUtc <= time)
                {
                    // 通信中に次の定期予定が来た。古い回を送らず未処理分だけを再集約・再整列する。
                    var remaining = plans.Select(p => p.Task.Id).ToHashSet(StringComparer.Ordinal);
                    var latest = DispatchPlan.Create(calculator, tasks, ref state, null, time, clock.LocalTimeZone);
                    plans = new(latest.Where(p => remaining.Contains(p.Task.Id)));
                    continue;
                }
                plans.Dequeue();
                var decision = check.Decision;
                if (decision.Result == DecisionResult.WouldDispatch)
                {
                    // 模擬実行でもメモリ上の枠は直ちに消費し、次のタスクに反映する。
                    decision = decision with { EvaluatedAtUtc = time };
                    var reservation = new Reservation(decision.DecisionId, decision.TaskId, decision.Target,
                        time, time.AddMinutes(10), ReservationStatus.Reserved, decision.ScheduledAtUtc, decision.RequestId);
                    state = state with { Reservations = [.. state.Reservations, reservation] };
                    if (!request.DryRun)
                        (state, decision) = await SendAsync(session, state, plan, decision, reservation, ct);
                }

                decisions.Add(decision);
                if (!request.DryRun)
                    state = await CommitAsync(session, plan.Consume(state, decision, check.Retry), ct);
            }

            if (!request.DryRun)
                await SaveAsync(session, state with { LastSucceededAtUtc = clock.GetUtcNow() }, ct);
            else if (!state.RateLimits.SequenceEqual(snapshot.State.RateLimits))
                // 模擬実行でも GET は実際に行う。仮の予約や照合結果は保存しない。
                await SaveAsync(session, snapshot.State with { RateLimits = state.RateLimits }, ct);
            return Report(OperationStatus.Completed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Report(Failure(error));
        }
    }

    private async Task<SchedulerState> CommitAsync(IStoreSession session, SchedulerState state, CancellationToken ct)
    {
        state = await SaveAsync(session, state, ct);
        return await FlushAsync(session, state, history, ct);
    }

    private sealed record Check(DecisionRecord Decision, bool Retry = false, DateTimeOffset? RetryAfterUtc = null);

    private async Task<Check> CheckAsync(DispatchPlan plan, SchedulerState state, RepositorySettings settings,
        Dictionary<RepositoryKey, ApiRead<RepositoryActivity>> cache, DateTimeOffset now, CancellationToken ct)
    {
        var duplicate = plan.RequestId is { } id
            ? state.ProcessedRequestIds.Contains(id) || state.Reservations.Any(r => r.RequestId == id)
            : state.Reservations.Any(r => r.TaskId == plan.Task.Id && r.ScheduledAtUtc == plan.Due!.ScheduledAtUtc);
        if (duplicate)
            return new(plan.Decision(now, DecisionResult.SkippedDuplicate, DecisionReason.AlreadyProcessed));
        if (!plan.Task.Enabled)
            return new(plan.Decision(now, DecisionResult.SkippedDisabled, DecisionReason.Disabled));
        if (plan.Due?.Action == ScheduleAction.SkipMissed)
            return new(plan.Decision(now, DecisionResult.SkippedCatchUp, DecisionReason.CatchUpDisabled));

        // 同一リポジトリの設定をキーにして表記違いでも取得結果を共有する。
        var key = settings.Repository;
        if (Limited(state, key.Host, now))
            return new(plan.Decision(now, DecisionResult.ApiError, DecisionReason.RateLimited), true);
        if (!cache.TryGetValue(key, out var read))
        {
            try
            {
                read = await github.GetActivityAsync(key, ct);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException ||
                error is OperationCanceledException && !ct.IsCancellationRequested)
            {
                read = new(ReadStatus.ApiError);
            }
            cache[key] = read;
        }

        if (read.Status != ReadStatus.Complete || read.Data is null)
        {
            var (result, reason, retry) = read.Status switch
            {
                ReadStatus.AuthError => (DecisionResult.AuthError, DecisionReason.AuthenticationFailed, false),
                ReadStatus.PermissionDenied => (DecisionResult.AuthError, DecisionReason.PermissionDenied, false),
                ReadStatus.RateLimited => (DecisionResult.ApiError, DecisionReason.RateLimited, true),
                ReadStatus.NotFound => (DecisionResult.ApiError, DecisionReason.ReadFailed, false),
                ReadStatus.ApiError => (DecisionResult.ApiError, DecisionReason.ReadFailed, true),
                _ => (DecisionResult.ApiError, DecisionReason.IncompleteData, true)
            };
            return new(plan.Decision(now, result, reason), retry, read.RetryAfterUtc);
        }

        var usage = capacity.Evaluate(plan.Task, settings, read, state.Reservations);
        var (outcome, why) = usage.Status switch
        {
            CapacityStatus.Available => (DecisionResult.WouldDispatch, DecisionReason.DryRun),
            CapacityStatus.LimitReached => (DecisionResult.SkippedCapacity, DecisionReason.LimitReached),
            CapacityStatus.WorkerActive => (DecisionResult.SkippedCapacity, DecisionReason.WorkerActive),
            CapacityStatus.UnresolvedReservation => (DecisionResult.SkippedDuplicate, DecisionReason.UnresolvedReservation),
            _ => (DecisionResult.ApiError, DecisionReason.IncompleteData)
        };
        return new(plan.Decision(now, outcome, why, usage.Slots), outcome == DecisionResult.ApiError);
    }

    private async Task<(SchedulerState, DecisionRecord)> SendAsync(IStoreSession session, SchedulerState state,
        DispatchPlan plan, DecisionRecord decision, Reservation reservation, CancellationToken ct)
    {
        // この時点で停止した場合だけ次回冒頭で仮記録を追記する。応答を得た場合は結果に差し替える。
        var interrupted = decision with { Result = DecisionResult.DispatchUnknown, Reason = DecisionReason.Interrupted };
        state = await SaveAsync(session, plan.Consume(state, interrupted), ct);
        ct.ThrowIfCancellationRequested();
        // 保存中のスリープなどで照合期間を外れた場合、POST 前なので未送信と確定できる。
        var now = clock.GetUtcNow();
        if (now >= reservation.ExpiresAtUtc || now >= plan.Due?.NextRunAtUtc)
            return (ReleaseUnsent(state, reservation), decision with
            {
                Result = DecisionResult.DispatchError, Reason = DecisionReason.Interrupted
            });

        DispatchResponse response;
        try
        {
            response = await github.DispatchAsync(plan.Task, ct);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        }

        state = WithLimit(state, reservation.Target.Repository.Host, response.RetryAfterUtc);
        if (response.Status == DispatchStatus.Rejected)
        {
            return (ReleaseUnsent(state, reservation), decision with
            {
                Result = DecisionResult.DispatchError, Reason = response.Reason ?? DecisionReason.Rejected
            });
        }

        if (response.Status == DispatchStatus.Accepted && response.RunId is > 0 and var run)
        {
            reservation = reservation with { Status = ReservationStatus.Dispatched, RunId = run };
            var tracked = new TrackedRun(decision.DecisionId, decision.Target, run);
            state = state with { TrackedRuns = [.. state.TrackedRuns, tracked] };
            decision = decision with { Result = DecisionResult.Dispatched, Reason = DecisionReason.Accepted, RunId = run };
        }
        else
        {
            // 成功応答から ID だけが欠けた場合は未受理としての解除を許さない。
            var received = response.Status == DispatchStatus.Accepted || response.Reason == DecisionReason.MissingRunId;
            reservation = reservation with
            {
                Status = received ? ReservationStatus.Dispatched : ReservationStatus.DispatchUnknown
            };
            decision = decision with
            {
                Result = DecisionResult.DispatchUnknown,
                Reason = received ? DecisionReason.MissingRunId : DecisionReason.ResponseLost
            };
        }

        return (state with
        {
            Reservations = state.Reservations.Select(r => r.DecisionId == reservation.DecisionId ? reservation : r).ToArray()
        }, decision);
    }

    private static SchedulerState ReleaseUnsent(SchedulerState state, Reservation reservation) => state with
    {
        Reservations = state.Reservations.Where(r => r.DecisionId != reservation.DecisionId).ToArray()
    };
}
