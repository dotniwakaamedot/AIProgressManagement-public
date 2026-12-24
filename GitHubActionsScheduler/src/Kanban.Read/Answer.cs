using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kanban.Read;

public sealed partial class BoardReader
{
    private static string Visible(string body)
    {
        var text = Regex.Replace(body.Replace("\r\n", "\n").Trim(), @"<!--[\s\S]*?-->", "\0",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        return Regex.Replace(text, @"^[ \t]*(?:\x00[ \t]*)+\n?", "", RegexOptions.Multiline,
            TimeSpan.FromSeconds(1)).Replace("\0", "").Trim();
    }

    private static bool TrustedReply(JsonElement c) =>
        c.GetProperty("user").ValueKind == JsonValueKind.Object && c.GetProperty("user").Text("type") == "User" &&
        c.Text("author_association") is "OWNER" or "MEMBER" or "COLLABORATOR" &&
        Visible(c.Text("body")).Length > 0;

    // #109 と同じ JSON.stringify の UTF-16 長。非 ASCII 文字を \uXXXX に展開しない。
    private static int QuotedLength(string text)
    {
        int length = 2;
        foreach (char c in text)
            length += c switch
            {
                '\\' or '"' or '\b' or '\f' or '\n' or '\r' or '\t' => 2,
                < ' ' => 6,
                _ => 1
            };
        return length;
    }

    private static bool Oversized(JsonElement[] entries)
    {
        int length = "{\"discussion\":[]}".Length;
        bool first = true;
        string? pending = null;
        foreach (var entry in entries)
        {
            var text = entry.Text("body");
            if (entry.GetProperty("user").Bot() && text.StartsWith(Heading + "要件確認待ち", StringComparison.Ordinal))
            {
                var question = text.Replace("\r\n", "\n").Split("\n### Questions\n")
                    .ElementAtOrDefault(1)?.Trim().Split("\n\n")[0];
                if (question?.StartsWith("- ", StringComparison.Ordinal) == true) pending = question;
            }
            else if (TrustedReply(entry))
            {
                length += "{\"author\":,\"answer\":}".Length + (first ? 0 : 1) +
                    QuotedLength(entry.GetProperty("user").Text("login")) + QuotedLength(text);
                if (pending != null) length += "\"questions\":,".Length + QuotedLength(pending);
                pending = null;
                first = false;
                if (length > 32000) return true;
            }
        }
        if (pending != null) length += ",\"pendingQuestions\":".Length + QuotedLength(pending);
        return length > 32000;
    }

    private static Match Recheck(Record record) =>
        Regex.Match(record.Body, @"\n<!-- codex-recheck:v1:(\d+):(\d+):(?:-|([a-f0-9]{64}):(\d+)) -->\z");

    private static Record? Question(Record[] records, Record result)
    {
        if (result.Body.StartsWith(Heading + "要件確認待ち\n", StringComparison.Ordinal)) return result;
        var receipt = Recheck(result);
        return receipt.Success ? records.FirstOrDefault(r => r.Kind == "question" &&
            r.Comment.ToString() == receipt.Groups[2].Value &&
            r.Body.StartsWith(Heading + "要件確認待ち\n", StringComparison.Ordinal)) : null;
    }

    private async Task<bool> Answered(int number, string body, JsonElement[] entries, JsonElement[] events,
        Record[] records, RunEvidence current, Dictionary<long, Run> activity, CancellationToken ct)
    {
        // 保留の付け直し・途中停止・別試行・既読回答の再使用を除外する。最終判断はワーカーで再確認。
        var hold = events.LastOrDefault(e => e.Text("event") is "labeled" or "unlabeled" &&
            e.GetProperty("label").Text("name") == "ai-needs-review");
        if (hold.ValueKind != JsonValueKind.Object || hold.Text("event") != "labeled" ||
            !hold.GetProperty("actor").Bot()) return false;
        var last = records.LastOrDefault();
        if (last == null || last.Run != current.Id || last.Attempt != current.Attempt ||
            !activity.TryGetValue(current.Id, out var latest) || latest.Status != "completed" ||
            latest.Attempt != current.Attempt) return false;
        var question = Question(records, last);
        if (question == null || !question.Body.Contains("\n### Questions\n\n- ", StringComparison.Ordinal)) return false;
        var marker = Regex.Match(question.Body, @"\n<!-- codex-clarify:v1:(\d+):(\d+):(\d+):([a-f0-9]{64}) -->\z");
        if (!marker.Success || marker.Groups[1].Value != question.Run.ToString() ||
            marker.Groups[2].Value != question.Attempt.ToString() || marker.Groups[3].Value != hold.Id().ToString() ||
            !activity.TryGetValue(question.Run, out var run) || run.Attempt != question.Attempt ||
            run.Status != "completed") return false;

        string? evaluated = null, cursor = null;
        for (int i = records.Length - 1; i >= 0 && records[i] != question; i -= 2)
        {
            var record = records[i];
            var receipt = Recheck(record);
            if (i < 1 || record.Kind != "question" || record.Attempt != 1 || !receipt.Success ||
                receipt.Groups[1].Value != record.Run.ToString() || receipt.Groups[2].Value != question.Comment.ToString() ||
                records[i - 1].Kind != "start" || records[i - 1].Run != record.Run || records[i - 1].Attempt != 1)
                return false;
            if (receipt.Groups[3].Success)
            {
                evaluated ??= receipt.Groups[3].Value;
                cursor ??= receipt.Groups[4].Value;
            }
        }
        var replies = entries.Where(c => c.Id() > question.Comment && TrustedReply(c)).ToArray();
        if (cursor != null && cursor != "0" && !replies.Any(c => c.Id().ToString() == cursor)) return false;
        if (replies.Length > 0 && replies[^1].Id().ToString() != cursor) return true;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Visible(body))));
        if (hash == (evaluated ?? marker.Groups[4].Value)) return false;
        var edit = Require(await _client.ReadKanbanEditAsync(_repository, number, ct));
        return edit.GetProperty("editor").ValueKind == JsonValueKind.Object &&
            edit.GetProperty("editor").Text("__typename") == "User" &&
            (edit.GetProperty("body").GetString() ?? "") == body &&
            edit.GetProperty("lastEditedAt").GetDateTimeOffset() >
                entries.Single(c => c.Id() == question.Comment).Created();
    }
}
