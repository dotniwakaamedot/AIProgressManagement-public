using System.Diagnostics;
using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Kanban.Dispatch;

// 定期実行の設定・履歴は共有しない。通信中も同一保存先で解決操作や旧応答の上書きを防ぐ。
internal sealed class RequestJournal(string directory)
{
    private readonly string file = Path.Combine(directory, "requests.json");

    public async Task<T> EditAsync<T>(Func<List<DispatchRequest>, Task<T>> action, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var handle = await AcquireAsync(token);
            var entries = Load();
            return await action(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or NotSupportedException)
        {
            // パス・JSON や元の例外に含まれ得る生の値は返さない。
            throw new IOException("指定実行の保存先を確認できません。予約を保全して照合してください。");
        }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return File.Open(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 &&
                                         started.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(30, token);
            }
        }
    }

    private List<DispatchRequest> Load()
    {
        try
        {
            using var input = File.OpenRead(file);
            var rows = JsonSerializer.Deserialize<List<DispatchRequest>>(input, SchedulerJson.Options)
                ?? throw new InvalidDataException();
            if (rows.Count == 0 || rows.Any(r => r is null || !Valid(r)) ||
                rows.DistinctBy(r => r.RequestId).Count() != rows.Count ||
                rows.Where(r => r.Pending).GroupBy(r => (r.Repository.ToLowerInvariant(), r.IssueNumber))
                    .Any(g => g.Count() > 1))
                throw new InvalidDataException();
            return rows;
        }
        catch (FileNotFoundException)
        {
            // 公開済みの履歴が失われた場合は新規の保存先として扱わない。
            if (File.Exists(file + ".initialized")) throw new InvalidDataException();
            return [];
        }
    }

    private static bool Valid(DispatchRequest r) =>
        TargetedDispatcher.ValidTarget(r.Repository, r.Branch) &&
        r.Workflow == TargetedDispatcher.Workflow && r.IssueNumber > 0 &&
        r.RequestId.Version == 4 && (r.RequestId.Variant & 12) == 8 &&
        r.ReservedUtc != default && r.State != RequestState.NotSent &&
        r.RunId is not <= 0 && (r.RunId.HasValue || r.Attempts.Length == 0) &&
        r.Attempts.All(a => a is { Attempt: > 0 } && (a.Status == ActionStatus.Completed) == a.Conclusion.HasValue) &&
        r.Attempts.SequenceEqual(r.Attempts.DistinctBy(a => a.Attempt).OrderBy(a => a.Attempt)) &&
        r.State switch
        {
            RequestState.Rejected => r.RunId is null && r.ResolvedUtc is null,
            RequestState.Accepted => r.RunId.HasValue && r.Attempt is null or 1,
            RequestState.Cancelled => r.Attempt == 1 && r.Attempts[0].Cancelled,
            RequestState.Rerun => r.Attempt > 1,
            _ => true
        };

    public void Save(List<DispatchRequest> entries)
    {
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries, SchedulerJson.Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file, overwrite: true);
            using var initialized = File.Open(file + ".initialized", FileMode.OpenOrCreate);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
