using Scheduler.Core.Contracts;
using Scheduler.Core.Storage;

namespace Scheduler.Core.Dispatching;

// 呼び出し側で取得した同じセッションを使い、保存が返した版だけを次の更新に渡す。
internal static class DispatchState
{
    public static Task<SchedulerState> SaveAsync(IStoreSession session, SchedulerState state, CancellationToken ct)
        => session.SaveStateAsync(state, state.Revision, ct);

    // 追記後、クリア前に停止しても、同じ判定 ID と内容で追記を再試行できる。
    public static async Task<SchedulerState> FlushAsync(IStoreSession session, SchedulerState state,
        IHistoryStore history, CancellationToken ct)
    {
        if (state.PendingHistory.Count == 0)
            return state;

        try
        {
            foreach (var record in state.PendingHistory)
                await history.AppendAsync(record, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new DispatchHistoryException();
        }

        return await SaveAsync(session, state with { PendingHistory = [] }, ct);
    }

    public static async Task<DecisionRecord> FindAsync(IHistoryStore history, Reservation reservation,
        CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(reservation.ReservedAtUtc.UtcDateTime);
        try
        {
            await foreach (var record in history.ReadAsync(day, ct))
            {
                if (record.DecisionId != reservation.DecisionId)
                    continue;

                // 履歴のメタデータはマスクされる場合がある。設定変更前の対象は予約が保持する。
                return record with { Target = reservation.Target };
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new DispatchHistoryException();
        }

        // 別の日付や現在の設定から判定を作り直すと、履歴欠落を見逃す。
        throw new DispatchHistoryException();
    }

    public static OperationStatus Failure(Exception error) => error switch
    {
        DispatchHistoryException => OperationStatus.HistoryError,
        StoreConflictException => OperationStatus.Conflict,
        _ => OperationStatus.StorageError
    };

    public static bool SameRepository(RepositoryKey left, RepositoryKey right)
        => string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Repository, right.Repository, StringComparison.OrdinalIgnoreCase);

    public static bool Limited(SchedulerState state, string host, DateTimeOffset nowUtc)
        => state.RateLimits.Any(limit => limit.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            && limit.RetryAfterUtc > nowUtc);

    public static SchedulerState WithLimit(SchedulerState state, string host, DateTimeOffset? retryAfterUtc)
    {
        if (retryAfterUtc is not { } until || Limited(state, host, until))
            return state;

        var others = state.RateLimits.Where(limit => !limit.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        return state with { RateLimits = [.. others, new RateLimit(host, until.ToUniversalTime())] };
    }
}

internal sealed class DispatchHistoryException : Exception;
