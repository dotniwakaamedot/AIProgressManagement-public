namespace Scheduler.Core.Contracts;

public enum ActionStatus { Requested, Queued, Waiting, Pending, InProgress, Completed }

public sealed record WorkflowJob(long Id, ActionStatus Status, string? Conclusion = null);

public sealed record WorkflowRun(
    long Id, string Workflow, string Ref, DateTimeOffset CreatedAtUtc,
    ActionStatus Status, IReadOnlyList<WorkflowJob> Jobs, string? Conclusion = null);

public enum ReadStatus
{
    Complete, Incomplete, AuthError, PermissionDenied, RateLimited, NotFound, ApiError
}

public enum ReadProblem { None, CliUnavailable, NoResponse, Network, Timeout }

public sealed record ApiRead<T>(ReadStatus Status, T? Data = null, DateTimeOffset? RetryAfterUtc = null)
    where T : class
{
    public ReadProblem Problem { get; init; }
    public int HttpStatus { get; init; }
}

public sealed record RepositoryActivity(RepositoryKey Repository, IReadOnlyList<WorkflowRun> Runs);

public sealed record RunnerSummary(int Online, int Busy);

public enum CheckStatus { Unknown, Passed, Failed }

public sealed record ConnectionReport(
    string Host, string? User, string? DefaultBranch, CheckStatus WorkflowEnabled,
    CheckStatus RefExists, CheckStatus InputsValid, CheckStatus DispatchPermission);

public enum DispatchStatus { Accepted, Rejected, Unknown }

public sealed record DispatchResponse(
    DispatchStatus Status, long? RunId = null, DecisionReason? Reason = null,
    DateTimeOffset? RetryAfterUtc = null);

public sealed record WorkflowOption(string File, string Name);
public sealed record RefOption(string Name, bool IsTag);
public sealed record ScheduleOptions(string DefaultBranch, IReadOnlyList<WorkflowOption> Workflows,
    IReadOnlyList<RefOption> References);
public sealed record DispatchInput(string Name, string Type, bool Required, bool HasDefault,
    IReadOnlyList<string> Options);
public sealed record DispatchForm(bool CanDispatch, bool Scheduled, IReadOnlyList<DispatchInput> Inputs);

public interface IRepositoryCatalog
{
    string? ApprovedHost { get; }
    Task<ApiRead<IReadOnlyList<string>>> ListRepositoriesAsync(
        string host, string owner, CancellationToken cancellationToken);
    Task<ApiRead<ScheduleOptions>> GetScheduleOptionsAsync(RepositoryKey repository, CancellationToken token);
    Task<ApiRead<DispatchForm>> GetDispatchFormAsync(WorkflowTarget target, CancellationToken token);
}

public interface IGitHubClient
{
    Task<ApiRead<ConnectionReport>> DiagnoseAsync(ScheduleDefinition schedule, CancellationToken cancellationToken);
    Task<ApiRead<RepositoryActivity>> GetActivityAsync(RepositoryKey repository, CancellationToken cancellationToken);
    Task<ApiRead<RunnerSummary>> GetRunnersAsync(RepositoryKey repository, CancellationToken cancellationToken);
    Task<ApiRead<WorkflowRun>> GetRunAsync(RepositoryKey repository, long runId, CancellationToken cancellationToken);
    // 対象の workflow_dispatch を作成日時 [fromUtc, toUtc) で検索。完了済みも含め、候補だけで紐付けない。
    Task<ApiRead<IReadOnlyList<WorkflowRun>>> FindRunCandidatesAsync(
        WorkflowTarget target, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken);

    Task<DispatchResponse> DispatchAsync(ScheduleDefinition schedule, CancellationToken cancellationToken);
}
