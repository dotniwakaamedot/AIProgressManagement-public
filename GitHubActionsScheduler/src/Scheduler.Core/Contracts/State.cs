namespace Scheduler.Core.Contracts;

public sealed record ScheduleState(
    string Id, DateTimeOffset? NextRunAtUtc, string TimeZoneId,
    DateTimeOffset? LastEvaluatedAtUtc = null, DateTimeOffset? LastDispatchedAtUtc = null,
    DecisionResult? LastResult = null, DateTimeOffset? RetryScheduledAtUtc = null);

public enum ReservationStatus { Reserved, Dispatched, DispatchUnknown }

public sealed record Reservation(
    Guid DecisionId, string TaskId, WorkflowTarget Target, DateTimeOffset ReservedAtUtc,
    DateTimeOffset ExpiresAtUtc, ReservationStatus Status,
    DateTimeOffset? ScheduledAtUtc = null, Guid? RequestId = null, long? RunId = null);

public sealed record TrackedRun(Guid DecisionId, WorkflowTarget Target, long RunId);

public sealed record RateLimit(string Host, DateTimeOffset RetryAfterUtc);

public sealed record SchedulerState(
    int SchemaVersion, long Generation, long Revision,
    IReadOnlyList<ScheduleState> Schedules, IReadOnlyList<Reservation> Reservations,
    IReadOnlyList<TrackedRun> TrackedRuns, IReadOnlyList<RateLimit> RateLimits,
    IReadOnlyList<DecisionRecord> PendingHistory, IReadOnlyList<Guid> ProcessedRequestIds,
    DateTimeOffset? LastStartedAtUtc = null, DateTimeOffset? LastSucceededAtUtc = null);
