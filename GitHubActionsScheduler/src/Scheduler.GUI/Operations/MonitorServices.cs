using Scheduler.Core.Contracts;

namespace Scheduler.GUI.Operations;

// 未設定時も履歴の参照、登録済みタスクの停止と解除は可能。
public sealed record MonitorServices(
    Func<CancellationToken, Task<MonitorSnapshot>> LoadSnapshot,
    Func<string, CancellationToken, Task<MonitorDiagnosis>> Diagnose,
    IDispatcher? Dispatcher,
    IReservationReconciler? Reservations,
    IHistoryStore History,
    IWindowsTaskManager Tasks,
    WindowsTaskDefinition TaskDefinition);

public sealed record MonitorSnapshot(
    string GitHubCliPath, string DataDirectory, string HistoryDirectory,
    DateTimeOffset? LastStartedAtUtc, DateTimeOffset? LastSucceededAtUtc,
    IReadOnlyList<MonitorTask> Schedules);

public sealed record MonitorTask(string Id, string Name, WorkflowTarget Target, bool Enabled);

public sealed record MonitorDiagnosis(
    ApiRead<ConnectionReport> Connection, ApiRead<RunnerSummary> Runners);
