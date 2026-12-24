namespace Scheduler.Core.Contracts;

public abstract record DispatchRequest(bool DryRun);
public sealed record ScheduledRequest(bool DryRun = false) : DispatchRequest(DryRun);
public sealed record ManualRequest(string TaskId, Guid RequestId, bool DryRun = false) : DispatchRequest(DryRun);

public enum OperationStatus { Completed, Busy, InvalidRequest, Conflict, StorageError, HistoryError }

// 模擬実行で起動可能な場合は WouldDispatch / DryRun を返し、Run ID や受理結果を付けない。
public sealed record DispatchReport(OperationStatus Status, IReadOnlyList<DecisionRecord> Decisions, bool DryRun);

public interface IDispatcher
{
    Task<DispatchReport> ExecuteAsync(DispatchRequest request, CancellationToken cancellationToken);
}

public enum ResolutionKind { LinkRun, ConfirmNotAccepted }

public sealed record ReservationResolution(
    Guid DecisionId, ResolutionKind Kind, string Reason, DateTimeOffset ResolvedAtUtc, long? RunId = null);

public sealed record ReservationReview(
    Reservation Reservation, ApiRead<IReadOnlyList<WorkflowRun>> Candidates);

public interface IReservationReconciler
{
    Task<IReadOnlyList<ReservationReview>> InspectAsync(CancellationToken cancellationToken);
    Task<OperationStatus> ResolveAsync(ReservationResolution resolution, CancellationToken cancellationToken);
}
