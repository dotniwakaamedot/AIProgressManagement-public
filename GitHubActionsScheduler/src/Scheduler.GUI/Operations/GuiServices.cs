using System.IO;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;
using Scheduler.Core.Dispatching;
using Scheduler.Core.GitHub;
using Scheduler.Core.History;
using Scheduler.Core.Scheduling;
using Scheduler.Core.Storage;
using Scheduler.Core.WindowsTasks;
using Scheduler.GUI.Schedules;

namespace Scheduler.GUI.Operations;

internal sealed class StoreBusyException : Exception;

public sealed class GuiServices
{
    private readonly ISchedulerStore store;
    public StoreEditorSource Editor { get; }
    public MonitorServices Monitor { get; }

    public static GuiServices Create()
    {
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var tasks = new WindowsTaskManager(Path.Combine(directory, "Scheduler.Dispatcher.exe"), directory);
        var path = Environment.GetEnvironmentVariable("GAS_GH_PATH");
        var host = Environment.GetEnvironmentVariable("GAS_GITHUB_HOST");
        return new GuiServices(new FileSchedulerStore(), tasks, tasks.Definition, path, host, TimeProvider.System);
    }

    public GuiServices(ISchedulerStore store, IWindowsTaskManager tasks, WindowsTaskDefinition definition,
        string? path, string? host, TimeProvider clock)
    {
        this.store = store;
        var github = Client(path, host, clock);
        var historyDirectory = Path.Combine(store.DataDirectory, "history");
        var history = new JsonLinesHistoryStore(historyDirectory);
        var displayed = new DisplayedSettingsStore(store);
        Editor = new StoreEditorSource(store, github, clock);
        Monitor = new MonitorServices(LoadSnapshot, Diagnose,
            github == null ? null : new Dispatcher(displayed, github, history,
                new ScheduleCalculator(), new CapacityEvaluator(), clock),
            github == null ? null : new ReservationReconciler(store, github, history, clock),
            history, tasks, definition);

        async Task<MonitorSnapshot> LoadSnapshot(CancellationToken ct)
        {
            await using var session = await store.TryAcquireAsync(ct) ?? throw new StoreBusyException();
            var snapshot = await session.LoadAsync(ct);
            displayed.Generation = snapshot.State.Generation;
            return new(github == null ? "未設定" : path!, store.DataDirectory, historyDirectory,
                snapshot.State.LastStartedAtUtc, snapshot.State.LastSucceededAtUtc,
                snapshot.Schedules.Schedules.Select(s => new MonitorTask(s.Id, s.Name, s.Target, s.Enabled)).ToArray());
        }

        async Task<MonitorDiagnosis> Diagnose(string id, CancellationToken ct)
        {
            if (github == null) throw new InvalidOperationException();
            await using var session = await displayed.TryAcquireAsync(ct) ?? throw new StoreBusyException();
            var snapshot = await session.LoadAsync(ct);
            var task = snapshot.Schedules.Schedules.Single(t => t.Id == id);
            var repository = task.Target.Repository;
            var state = snapshot.State;
            if (state.RateLimits.Any(r => r.Host.Equals(repository.Host, StringComparison.OrdinalIgnoreCase)
                && r.RetryAfterUtc > clock.GetUtcNow()))
                return new(new(ReadStatus.RateLimited), new(ReadStatus.RateLimited));

            var connection = await github.DiagnoseAsync(task, ct);
            // 診断失敗後に同じ認証で照会を続けない。Runner の権限不足は接続結果と分ける。
            var runners = connection is { Status: ReadStatus.Complete, Data: not null, RetryAfterUtc: null }
                ? await github.GetRunnersAsync(repository, ct)
                : new ApiRead<RunnerSummary>(ReadStatus.Incomplete);
            if ((connection.RetryAfterUtc ?? runners.RetryAfterUtc) is { } retry)
                await session.SaveStateAsync(StoreEditorSource.ExtendLimit(state, repository.Host, retry),
                    state.Revision, ct);
            return new(connection, runners);
        }
    }

    public async Task<EditorResponse> InitializeAsync()
    {
        // 空ディレクトリ以外への初期化はストアが排他下で拒否する。
        await using var session = await store.TryAcquireAsync(default);
        if (session == null) return new(OperationStatus.Busy);
        var snapshot = await session.InitializeAsync(default);
        return new(OperationStatus.Completed, new(snapshot, new Dictionary<RepositoryKey, SlotUsage>()));
    }

    private static GitHubCliClient? Client(string? path, string? host, TimeProvider clock)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) ||
            string.IsNullOrWhiteSpace(host) || host.EndsWith('.'))
            return null;
        try { return new GitHubCliClient(path, host, clock); }
        catch (ArgumentException) { return null; }
    }

    // 手動確認後に同じ ID の対象や入力が変わっても別の Workflow に送信しない。
    // Dispatcher が処理に使う排他を取得してから設定世代を照合し、そのまま渡す。
    private sealed class DisplayedSettingsStore(ISchedulerStore inner) : ISchedulerStore
    {
        public long? Generation { get; set; }
        public string DataDirectory => inner.DataDirectory;

        public async Task<IStoreSession?> TryAcquireAsync(CancellationToken ct)
        {
            var generation = Generation;
            var session = await inner.TryAcquireAsync(ct);
            if (session is null) return null;
            try
            {
                if ((await session.LoadAsync(ct)).State.Generation != generation)
                    throw new StoreConflictException();
                return session;
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }
    }
}
