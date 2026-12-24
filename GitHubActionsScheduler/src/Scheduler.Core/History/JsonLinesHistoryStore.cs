using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.History;

/// <summary>
/// 判定時の UTC 日付に追記する。翌日に完了しても元の判定日時を使う。
/// 送信前後の状態更新と履歴追記は呼び出し側で同じストアの排他内に置く。
/// </summary>
public sealed class JsonLinesHistoryStore : IHistoryStore
{
    private readonly string directory;

    public JsonLinesHistoryStore(string historyDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(historyDirectory);
        directory = Path.GetFullPath(historyDirectory);
    }

    private string FileName(DateOnly day) =>
        Path.Combine(directory, FormattableString.Invariant($"{day:yyyy-MM-dd}.jsonl"));

    public async Task AppendAsync(DecisionRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var safe = HistoryFields.ForStorage(record);
        var day = DateOnly.FromDateTime(safe.EvaluatedAtUtc.UtcDateTime);

        Directory.CreateDirectory(directory);
        await using var stream = new FileStream(FileName(day), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous);
        var entries = await LoadAsync(stream, day, cancellationToken);
        if (entries.Add(safe))
        {
            var line = JsonSerializer.Serialize(safe, SchedulerJson.Options);
            // 最終行が完全な JSON で改行だけがない場合に限り、区切りを補う。
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n')
                    line = "\n" + line;
            }

            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken);
        }

        // 再試行時に同じ行が読めても、前回のディスク書き込みが完了したとは限らない。
        stream.Flush(flushToDisk: true);
    }

    /// <summary>判定結果を保持し、同じ判定 ID の Run と保留解決は最新の記録を返す。</summary>
    public async IAsyncEnumerable<DecisionRecord> ReadAsync(DateOnly day,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileStream stream;
        try
        {
            stream = new FileStream(FileName(day), FileMode.Open, FileAccess.Read,
                FileShare.Read, 4096, FileOptions.Asynchronous);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            yield break;
        }

        DayEntries entries;
        await using (stream)
            entries = await LoadAsync(stream, day, cancellationToken);

        foreach (var record in entries.Latest.Values.OrderBy(r => r.EvaluatedAtUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
    }

    private static async Task<DayEntries> LoadAsync(FileStream stream, DateOnly day, CancellationToken token)
    {
        var entries = new DayEntries();
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        try
        {
            while (await reader.ReadLineAsync(token) is { } line)
            {
                var record = JsonSerializer.Deserialize<DecisionRecord>(line, SchedulerJson.Options);
                if (record is null || DateOnly.FromDateTime(record.EvaluatedAtUtc.UtcDateTime) != day)
                    throw new InvalidDataException("履歴の判定日がファイルと一致しません。");

                entries.Add(HistoryFields.ForStorage(record));
            }
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            // 例外のメッセージや内部例外に元の JSON を含めない。破損ファイルは上書きしない。
            throw new InvalidDataException("履歴の形式が正しくありません。追記前に原本を保全して確認してください。");
        }

        return entries;
    }

    private sealed class DayEntries
    {
        private readonly HashSet<DecisionRecord> seen = [];
        public Dictionary<Guid, DecisionRecord> Latest { get; } = [];

        public bool Add(DecisionRecord next)
        {
            if (!seen.Add(next))
                return false;

            if (Latest.TryGetValue(next.DecisionId, out var previous))
            {
                // 許可する変更は Run の追跡と保留解決だけ。判定結果の書き換えは衝突。
                var expected = previous with
                {
                    RunId = previous.RunId ?? next.RunId,
                    RunStatus = previous.RunStatus is ActionStatus.Completed ? previous.RunStatus
                        : next.RunStatus ?? previous.RunStatus,
                    Conclusion = previous.Conclusion ?? next.Conclusion,
                    Resolution = previous.Resolution ?? next.Resolution
                };
                if (next != expected)
                    throw new InvalidDataException("同じ判定 ID の記録が矛盾しています。");
            }

            Latest[next.DecisionId] = next;
            return true;
        }
    }
}
