using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.Storage;

/// <summary>編集開始後に保存内容が変更された。最新の設定と状態を読み直す必要がある。</summary>
public sealed class StoreConflictException() : InvalidOperationException("保存内容が変更されました。再読み込みしてください。");

public sealed class FileSchedulerStore : ISchedulerStore
{
    private const string LockName = ".scheduler.lock";
    private const string Location = "store.path";
    private const string Schedules = "schedules.json";
    private const string Settings = "repository-settings.json";
    private const string State = "state.json";
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string DataDirectory { get; }

    public FileSchedulerStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubActionsScheduler"))
    {
    }

    public FileSchedulerStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (!Path.IsPathFullyQualified(dataDirectory))
            throw new ArgumentException("保存先には絶対パスが必要です。", nameof(dataDirectory));

        DataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (DataDirectory.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), PathComparison)
            || Directory.GetParent(DataDirectory) is null)
            throw new ArgumentException("実行ファイルの場所やドライブ直下には保存できません。", nameof(dataDirectory));
    }

    public Task<IStoreSession?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(DataDirectory);
        try
        {
            // 名前付き Mutex のセッション境界やスレッド所有権に依存せず、プロセス終了でも解放される。
            var handle = File.Open(Path.Combine(DataDirectory, LockName), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            return Task.FromResult<IStoreSession?>(new Session(DataDirectory, handle));
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            return Task.FromResult<IStoreSession?>(null);
        }
    }

    private sealed class Session(string directory, FileStream handle) : IStoreSession
    {
        private readonly Lock gate = new();
        private bool disposed;

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                disposed = true;
                handle.Dispose();
            }
            return ValueTask.CompletedTask;
        }

        // 同一セッションへの並行操作と解放も直列化し、Flush(true) で UI を止めない。
        private Task<T> Execute<T>(Func<T> action, CancellationToken token) => Task.Run(() =>
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                token.ThrowIfCancellationRequested();
                return action();
            }
        }, token);

        public Task<SchedulerSnapshot> InitializeAsync(CancellationToken cancellationToken) => Execute(() =>
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(p => Path.GetFileName(p) != LockName))
                throw new InvalidDataException("新規初期化には空の保存先が必要です。");

            const int schema = SchedulerJson.SchemaVersion;
            var empty = new SchedulerSnapshot(new(schema, 0, []), new(schema, 0, []),
                new(schema, 0, 0, [], [], [], [], [], []));
            Publish((Location, directory), (Schedules, empty.Schedules), (Settings, empty.Settings),
                (State, empty.State));
            return empty;
        }, cancellationToken);

        public Task<SchedulerSnapshot> LoadAsync(CancellationToken cancellationToken) =>
            Execute(Load, cancellationToken);

        private SchedulerSnapshot Load()
        {
            if (!string.Equals(Read<string>(Location), directory, PathComparison))
                throw new InvalidDataException("初期化した保存先と一致しません。");

            var snapshot = new SchedulerSnapshot(Read<SchedulesFile>(Schedules),
                Read<RepositorySettingsFile>(Settings), Read<SchedulerState>(State));
            SnapshotValidator.Validate(snapshot);
            return snapshot;
        }

        private T Read<T>(string name) where T : class
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            try
            {
                return JsonSerializer.Deserialize<T>(file, SchedulerJson.Options)
                    ?? throw new InvalidDataException($"{name} が空です。");
            }
            catch (Exception error) when (error is JsonException or NotSupportedException)
            {
                // JSON の値やエラーに含まれ得る入力を外に出さない。
                throw new InvalidDataException($"{name} の形式が不正です。");
            }
        }

        public Task<SchedulerSnapshot> SaveSettingsAsync(SchedulerSnapshot updated,
            long expectedGeneration, long expectedRevision, CancellationToken cancellationToken) => Execute(() =>
        {
            var current = Load().State;
            if (current.Generation != expectedGeneration || current.Revision != expectedRevision ||
                updated.State.Revision != expectedRevision || updated.State.Generation != expectedGeneration ||
                updated.Schedules.Generation != expectedGeneration || updated.Settings.Generation != expectedGeneration)
                throw new StoreConflictException();

            // GUI が渡す状態のうち、設定に連動する予定だけを取り込む。
            // 削除されたタスクも含め、予約・追跡・履歴等は必ず直前の永続版を使用する。
            var generation = checked(expectedGeneration + 1);
            var next = new SchedulerSnapshot(
                updated.Schedules with { Generation = generation },
                updated.Settings with { Generation = generation },
                current with
                {
                    Generation = generation,
                    Revision = checked(expectedRevision + 1),
                    Schedules = updated.State.Schedules
                });
            SnapshotValidator.Validate(next);
            Publish((Schedules, next.Schedules), (Settings, next.Settings), (State, next.State));
            return next;
        }, cancellationToken);

        public Task<SchedulerState> SaveStateAsync(SchedulerState updated, long expectedRevision,
            CancellationToken cancellationToken) => Execute(() =>
        {
            var current = Load();
            if (current.State.Revision != expectedRevision || updated.Revision != expectedRevision ||
                current.State.Generation != updated.Generation)
                throw new StoreConflictException();

            var next = updated with { Revision = checked(expectedRevision + 1) };
            SnapshotValidator.Validate(current with { State = next });
            Publish((State, next));
            return next;
        }, cancellationToken);

        private void Publish(params (string Name, object Value)[] files)
        {
            // 全ファイルの書き込みが成功してから置換。置換途中の停止は Load の世代照合で検出する。
            // state.json を最後に置き、設定保存が途中で止まっても未反映予約を含む旧状態を残す。
            var staged = new List<(string Temp, string Target)>();
            try
            {
                foreach (var (name, value) in files)
                {
                    var target = Path.Combine(directory, name);
                    var temp = $"{target}.{Guid.NewGuid():N}.tmp";
                    using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    staged.Add((temp, target));
                    JsonSerializer.Serialize(file, value, value.GetType(), SchedulerJson.Options);
                    file.Flush(flushToDisk: true);
                }

                foreach (var (temp, target) in staged)
                    File.Move(temp, target, overwrite: true);
            }
            finally
            {
                foreach (var (temp, _) in staged)
                    File.Delete(temp);
            }
        }
    }
}
