using Scheduler.Core.Contracts;
using Scheduler.Core.History;
using static Scheduler.Core.Dispatching.DispatchState;

namespace Scheduler.Core.Dispatching;

public sealed class ReservationReconciler(
    ISchedulerStore store, IGitHubClient github, IHistoryStore history, TimeProvider clock)
    : IReservationReconciler
{
    // Dispatcher の排他内で呼ぶ。元の判定日を維持するため Run 完了まで予約を保持し、
    // Job 反映後の二重計上は CapacityEvaluator が Run ID で除外する。
    internal static async Task<SchedulerState> ReconcileAsync(
        SchedulerSnapshot snapshot, IGitHubClient github, IHistoryStore history,
        DateTimeOffset nowUtc, CancellationToken ct)
    {
        var state = snapshot.State;
        if (state.TrackedRuns.Any(t => !state.Reservations.Any(r => r.DecisionId == t.DecisionId)))
            throw new InvalidDataException("追跡中の Run に対応する予約がありません。");

        // 後続の履歴欠落で、先に受け取ったレート制限を失わないように GET より先に全件確認する。
        var pending = new List<(Reservation Reservation, DecisionRecord Original)>();
        foreach (var reservation in state.Reservations)
        {
            ct.ThrowIfCancellationRequested();
            // 模擬実行では JSONL に追記していない判定も含める。
            var original = state.PendingHistory.LastOrDefault(d => d.DecisionId == reservation.DecisionId)
                ?? await FindAsync(history, reservation, ct);
            pending.Add((reservation, original));
        }

        foreach (var (reservation, original) in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (reservation.Status == ReservationStatus.Reserved)
            {
                // 前回の異常終了。POST の直前と直後を区別できない。
                state = Replace(state, reservation with { Status = ReservationStatus.DispatchUnknown });
            }

            var read = await ObserveAsync(github, state, reservation, nowUtc, ct);
            state = WithLimit(state, reservation.Target.Repository.Host, read.RetryAfterUtc);
            // ID 不明の予約は候補の有無・件数や経過時間だけでは確定しない。
            if (reservation.RunId is null || read is not { Status: ReadStatus.Complete, Data: [var run] })
                continue;

            var updated = WithRun(original, run);
            if (updated != original)
                state = state with { PendingHistory = [.. state.PendingHistory, updated] };
            if (run.Status == ActionStatus.Completed)
                state = Release(state, reservation);
        }
        return state;
    }

    public async Task<IReadOnlyList<ReservationReview>> InspectAsync(CancellationToken cancellationToken)
    {
        await using var session = await store.TryAcquireAsync(cancellationToken)
            ?? throw new InvalidOperationException("別の処理が実行中です。");
        var snapshot = await session.LoadAsync(cancellationToken);
        var state = snapshot.State;
        var now = clock.GetUtcNow();
        var reviews = new List<ReservationReview>();
        foreach (var reservation in state.Reservations)
        {
            var read = await ObserveAsync(github, state, reservation, now, cancellationToken);
            reviews.Add(new(reservation, read));
            state = WithLimit(state, reservation.Target.Repository.Host, read.RetryAfterUtc);
        }
        if (state != snapshot.State)
            await SaveAsync(session, state, cancellationToken);
        return reviews;
    }

    public async Task<OperationStatus> ResolveAsync(
        ReservationResolution resolution, CancellationToken cancellationToken)
    {
        if (!Valid(resolution))
            return OperationStatus.InvalidRequest;
        try
        {
            await using var session = await store.TryAcquireAsync(cancellationToken);
            if (session is null)
                return OperationStatus.Busy;

            var snapshot = await session.LoadAsync(cancellationToken);
            var state = await FlushAsync(session, snapshot.State, history, cancellationToken);
            var reservation = state.Reservations.SingleOrDefault(r => r.DecisionId == resolution.DecisionId);
            var now = clock.GetUtcNow();
            if (reservation is null || reservation.RunId is not null ||
                resolution.ResolvedAtUtc < reservation.ReservedAtUtc || resolution.ResolvedAtUtc > now ||
                (reservation.Status == ReservationStatus.Dispatched && resolution.Kind == ResolutionKind.ConfirmNotAccepted))
                return OperationStatus.Conflict;

            // 画面での候補取得後に状態や候補が変わり得るため、排他下でもう一度照合する。
            var read = await ObserveAsync(github, state, reservation, now, cancellationToken);
            if (read is not { Status: ReadStatus.Complete, Data: { } candidates })
            {
                if (read.RetryAfterUtc.HasValue)
                    await SaveAsync(session, WithLimit(state, reservation.Target.Repository.Host,
                        read.RetryAfterUtc), cancellationToken);
                return OperationStatus.Conflict;
            }

            var original = await FindAsync(history, reservation, cancellationToken);
            if (original.RunId is not null || original.Resolution is not null)
                return OperationStatus.Conflict;
            var updated = original with { Resolution = resolution };
            if (resolution.RunId is { } id)
            {
                var run = candidates.SingleOrDefault(r => r.Id == id);
                if (run is null || await AlreadyLinkedAsync(state, reservation, run, cancellationToken))
                    return OperationStatus.Conflict;

                updated = WithRun(updated, run);
                state = Link(state, reservation, run);
            }
            else
            {
                state = Release(state, reservation);
            }

            state = await SaveAsync(session, state with { PendingHistory = [updated] }, cancellationToken);
            await FlushAsync(session, state, history, cancellationToken);
            return OperationStatus.Completed;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Failure(error);
        }
    }

    // GUI で確認した根拠だけを状態と履歴に保存し、自由入力の秘密情報を持ち込まない。
    private static bool Valid(ReservationResolution resolution) =>
        resolution.DecisionId != Guid.Empty && resolution.ResolvedAtUtc.Offset == TimeSpan.Zero &&
        resolution is
            { Kind: ResolutionKind.LinkRun, RunId: > 0, Reason: "GitHub の実行記録で対象と Run ID の一致を確認" } or
            { Kind: ResolutionKind.ConfirmNotAccepted, RunId: null, Reason: "GitHub の監査記録で未受理を確認" };

    private static async Task<ApiRead<IReadOnlyList<WorkflowRun>>> ObserveAsync(
        IGitHubClient github, SchedulerState state, Reservation reservation, DateTimeOffset now,
        CancellationToken ct)
    {
        var target = reservation.Target;
        if (Limited(state, target.Repository.Host, now))
            return new(ReadStatus.RateLimited);

        try
        {
            if (reservation.RunId is { } id)
            {
                var read = await github.GetRunAsync(target.Repository, id, ct);
                if (read.Status != ReadStatus.Complete)
                    return new(read.Status, RetryAfterUtc: read.RetryAfterUtc);
                return read.Data is { } run && run.Id == id && Matches(run, target)
                    ? new(ReadStatus.Complete, [run]) : new(ReadStatus.Incomplete);
            }

            // GitHub の作成日時は秒単位。同じ秒内の POST も候補に含める。
            var from = DateTimeOffset.FromUnixTimeSeconds(reservation.ReservedAtUtc.ToUnixTimeSeconds());
            var to = reservation.ExpiresAtUtc;
            var candidates = await github.FindRunCandidatesAsync(target, from, to, ct);
            if (candidates.Status != ReadStatus.Complete)
                return new(candidates.Status, RetryAfterUtc: candidates.RetryAfterUtc);
            var ids = new HashSet<long>();
            if (candidates.Data is null || candidates.Data.Any(run =>
                !Matches(run, target) || !ids.Add(run.Id) || run.CreatedAtUtc < from || run.CreatedAtUtc >= to))
                return new(ReadStatus.Incomplete);
            return candidates;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TimeoutException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new(ReadStatus.ApiError);
        }
    }

    private static bool Matches(WorkflowRun run, WorkflowTarget target) =>
        run.Id > 0 && run.Workflow == target.Workflow && run.Ref == target.Ref && Enum.IsDefined(run.Status) &&
        (run.Status != ActionStatus.Completed || !string.IsNullOrWhiteSpace(run.Conclusion));

    private async Task<bool> AlreadyLinkedAsync(
        SchedulerState state, Reservation reservation, WorkflowRun run, CancellationToken ct)
    {
        var repository = reservation.Target.Repository;
        if (state.Reservations.Any(r => r.RunId == run.Id && SameRepository(r.Target.Repository, repository)) ||
            state.TrackedRuns.Any(t => t.RunId == run.Id && SameRepository(t.Target.Repository, repository)))
            return true;

        // 完了して予約が解放された Run も対象。10 分の候補期間が UTC の日付を
        // またぐため、Run 作成日とその前日（予約時刻が判定日）の履歴を確認する。
        var day = DateOnly.FromDateTime(run.CreatedAtUtc.UtcDateTime);
        try
        {
            foreach (var date in new[] { day, day.AddDays(-1) })
            {
                await foreach (var record in history.ReadAsync(date, ct))
                    if (record.RunId == run.Id && CouldBeSameRepository(record.Target.Repository, repository))
                        return true;
            }
            return false;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new DispatchHistoryException();
        }
    }

    // 履歴の匿名化で別のリポジトリと証明できないときは、同じ Run の再利用を拒否する。
    private static bool CouldBeSameRepository(RepositoryKey recorded, RepositoryKey target) =>
        (recorded.Host == "非表示" || recorded.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase)) &&
        (recorded.Repository == "非表示" || recorded.Repository.Equals(target.Repository, StringComparison.OrdinalIgnoreCase));

    private static DecisionRecord WithRun(DecisionRecord record, WorkflowRun run)
    {
        var updated = record with
        {
            RunId = run.Id,
            RunStatus = run.Status,
            Conclusion = run.Status == ActionStatus.Completed ? run.Conclusion : null
        };
        // JSONL 追記前の状態ファイルにも、許可した結論だけを残す。
        return updated with { Conclusion = HistoryFields.ForStorage(updated).Conclusion };
    }

    private static SchedulerState Link(SchedulerState state, Reservation reservation, WorkflowRun run)
    {
        state = state with
        {
            Schedules = state.Schedules.Select(s => s.Id == reservation.TaskId &&
                (s.LastDispatchedAtUtc is null || s.LastDispatchedAtUtc < reservation.ReservedAtUtc)
                ? s with { LastDispatchedAtUtc = reservation.ReservedAtUtc } : s).ToArray()
        };
        if (run.Status == ActionStatus.Completed)
            return Release(state, reservation);

        var linked = reservation with { RunId = run.Id, Status = ReservationStatus.Dispatched };
        return Replace(state, linked) with
        {
            TrackedRuns = [.. state.TrackedRuns, new(reservation.DecisionId, reservation.Target, run.Id)]
        };
    }

    private static SchedulerState Replace(SchedulerState state, Reservation replacement) => state with
    {
        Reservations = state.Reservations.Select(r =>
            r.DecisionId == replacement.DecisionId ? replacement : r).ToArray()
    };

    private static SchedulerState Release(SchedulerState state, Reservation reservation) => state with
    {
        Reservations = state.Reservations.Where(r => r.DecisionId != reservation.DecisionId).ToArray(),
        TrackedRuns = state.TrackedRuns.Where(t => t.DecisionId != reservation.DecisionId).ToArray()
    };
}
