namespace Scheduler.Core.Contracts;

public enum Trigger { Scheduled, CatchUp, Manual }

public enum DecisionResult
{
    Dispatched, SkippedCapacity, SkippedDisabled, SkippedDuplicate, SkippedCatchUp,
    ApiError, AuthError, DispatchError, DispatchUnknown, WouldDispatch
}

public enum DecisionReason
{
    Accepted, LimitReached, WorkerActive, Disabled, AlreadyProcessed, UnresolvedReservation,
    CatchUpDisabled, IncompleteData, RateLimited, AuthenticationFailed, PermissionDenied,
    ReadFailed, Rejected, ResponseLost, MissingRunId, Interrupted, DryRun
}

public sealed record ScheduleWindow(
    DateTimeOffset FirstAtUtc, DateTimeOffset LastAtUtc, long DueCount, long AggregatedCount);

public sealed record SlotUsage(int Running, int Queued, int Reserved, int Limit, bool CountQueuedJobs);

// 設定全体や CLI 出力は履歴に渡さない。
public sealed record DecisionRecord(
    int SchemaVersion, Guid DecisionId, string TaskId, string TaskName, WorkflowTarget Target,
    Trigger Trigger, DateTimeOffset EvaluatedAtUtc, DecisionResult Result, DecisionReason Reason,
    DateTimeOffset? ScheduledAtUtc = null, Guid? RequestId = null, ScheduleWindow? Window = null,
    SlotUsage? Slots = null, long? RunId = null, ActionStatus? RunStatus = null,
    string? Conclusion = null, ReservationResolution? Resolution = null);

public interface IHistoryStore
{
    Task AppendAsync(DecisionRecord record, CancellationToken cancellationToken);
    IAsyncEnumerable<DecisionRecord> ReadAsync(DateOnly day, CancellationToken cancellationToken);
}
