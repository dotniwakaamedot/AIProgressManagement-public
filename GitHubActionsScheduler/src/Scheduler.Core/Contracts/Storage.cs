namespace Scheduler.Core.Contracts;

public sealed record SchedulerSnapshot(
    SchedulesFile Schedules, RepositorySettingsFile Settings, SchedulerState State);

// 読み書きは排他を取得したセッション経由に限定する。
public interface ISchedulerStore
{
    string DataDirectory { get; }
    Task<IStoreSession?> TryAcquireAsync(CancellationToken cancellationToken);
}

public interface IStoreSession : IAsyncDisposable
{
    Task<SchedulerSnapshot> InitializeAsync(CancellationToken cancellationToken);
    Task<SchedulerSnapshot> LoadAsync(CancellationToken cancellationToken);
    Task<SchedulerSnapshot> SaveSettingsAsync(SchedulerSnapshot updated, long expectedGeneration,
        long expectedRevision, CancellationToken cancellationToken);
    Task<SchedulerState> SaveStateAsync(SchedulerState updated, long expectedRevision,
        CancellationToken cancellationToken);
}
