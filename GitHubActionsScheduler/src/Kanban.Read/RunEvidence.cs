using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kanban.Read;

using static Fields;

public sealed partial class BoardReader
{
    private const string Uuid = "[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}";
    private const string Start = "Codex execution started; this issue is on hold pending its result. Run: ";
    private const string Heading = "### Codex の実行結果：";

    private sealed record Run(long Id, int Attempt, int? Target, string? Request, DateTimeOffset CreatedAt,
        string Status, string? Conclusion);
    private sealed record Record(long Run, int Attempt, long Comment, string Kind, string Body);

    private Dictionary<long, Run> ParseRuns(List<JsonElement> items, long workflow, string branch)
    {
        var result = new Dictionary<long, Run>();
        foreach (var run in items)
        {
            if (!Same(run.GetProperty("repository").Text("full_name"), _repository.Repository) ||
                run.Id("workflow_id") != workflow ||
                (run.Text("path") != WorkflowPath && run.Text("path") != WorkflowPath + "@" + branch) ||
                run.Text("event") is not ("workflow_dispatch" or "schedule") ||
                run.GetProperty("head_branch").GetString() != branch) continue;
            var title = run.Text("display_title");
            var target = Regex.Match(title, @"\Acodex-targeted ([1-9][0-9]*) (" + Uuid + @")\z");
            int? number = null;
            string? request = null;
            if (title.StartsWith("codex-targeted ", StringComparison.Ordinal))
            {
                if (!target.Success || run.Text("event") != "workflow_dispatch" ||
                    !int.TryParse(target.Groups[1].Value, out int n)) continue;
                number = n;
                request = target.Groups[2].Value;
            }
            result.Add(run.Id(), new(run.Id(), run.Number("run_attempt"), number, request, run.Created(),
                run.Text("status"), run.GetProperty("conclusion").GetString()));
        }
        return result;
    }

    private Uri RunLink(long id, int attempt) => new($"{_web}/actions/runs/{id}/attempts/{attempt}");
    private Uri CommentLink(int number, long id) => new($"{_web}/issues/{number}#issuecomment-{id}");

    private static bool ValidClaims(int number, JsonElement[] comments, Dictionary<long, Run> activity)
    {
        var known = new HashSet<string>();
        var pattern = @"\A<!-- codex-request:v1:" + number + ":(" + Uuid + @"):([1-9][0-9]*):1 -->\z";
        foreach (var c in comments)
        {
            if (!c.GetProperty("user").Bot()) continue;
            var text = c.Text("body");
            if (!text.TrimStart().StartsWith("<!-- codex-request:", StringComparison.Ordinal)) continue;
            var match = Regex.Match(text, pattern);
            if (!match.Success || c.Created() != c.GetProperty("updated_at").GetDateTimeOffset() ||
                !known.Add(match.Groups[1].Value)) return false;
            // 他端末には送信予約がない。開始コメントより前に停止した依頼も Run と照合する。
            if (!long.TryParse(match.Groups[2].Value, out var id) ||
                !activity.TryGetValue(id, out var run) || run.Target != number ||
                run.Request != match.Groups[1].Value) return false;
        }
        return true;
    }

    private Record[] Records(JsonElement[] comments)
    {
        var records = new List<Record>();
        var prefix = Regex.Escape(_web) + @"/actions/runs/([1-9][0-9]*)/attempts/([1-9][0-9]*)";
        foreach (var comment in comments)
        {
            if (!comment.GetProperty("user").Bot()) continue;
            var body = comment.Text("body").Replace("\r\n", "\n").TrimEnd();
            bool start = body.StartsWith("Codex execution started", StringComparison.Ordinal);
            if (!start && !body.StartsWith(Heading, StringComparison.Ordinal)) continue;
            var match = Regex.Match(body, start
                ? @"\A" + Regex.Escape(Start) + prefix + @"\z"
                : @"\n\[Actions 実行\]\(" + prefix + @"\)(?:\n\n<!-- codex-(?:clarify|recheck):v1:[0-9a-f:-]+ -->)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, out long run) ||
                !int.TryParse(match.Groups[2].Value, out int attempt))
            {
                // ワーカーも履歴の末尾を検査する。破損した記録を飛ばして古い質問を採用しない。
                records.Add(new(0, 0, comment.Id(), "unknown", body));
                continue;
            }
            string kind = start ? "start" : body.Split('\n', 2)[0][Heading.Length..] switch
            {
                "ドラフト PR を作成" => "published",
                "要件確認待ち" or "回答の再評価待ち" => "question",
                "個別テスト失敗" => "test_failed",
                "変更なし" => "no_changes",
                "失敗・確認待ち" => "failure",
                _ => "unknown"
            };
            if (comment.Created() != comment.GetProperty("updated_at").GetDateTimeOffset()) kind = "unknown";
            records.Add(new(run, attempt, comment.Id(), kind, body));
        }
        return records.ToArray();
    }

    private async Task<RunEvidence[]> Evidence(int number, Record[] records, JsonElement[] comments,
        Dictionary<long, Run> activity, DateTimeOffset? since, CancellationToken ct)
    {
        var claims = comments.Where(c => c.GetProperty("user").Bot() &&
            c.Text("body").StartsWith("<!-- codex-request:v1:", StringComparison.Ordinal)).ToArray();
        var candidates = new List<(RunEvidence Evidence, bool Started, bool Live)>();
        var history = new List<RunEvidence>();
        var referenced = records.Select(r => r.Run).ToHashSet();
        var historical = new HashSet<long>();
        var applicable = activity.Values.Where(r => r.Target == number || r.Target == null && referenced.Contains(r.Id));
        foreach (var run in applicable.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id))
        {
            var matching = records.Where(r => r.Run == run.Id).ToArray();
            foreach (var group in matching.Where(r => r.Attempt < run.Attempt).GroupBy(r => r.Attempt))
            {
                if (group.ToArray() is not [{ Kind: "start" }, var previous] ||
                    previous.Kind is "unknown" or "start") continue;
                var priorQuestion = previous.Kind == "question" ? Question(records, previous) : null;
                history.Add(new(run.Id, group.Key, run.Request, "history", previous.Kind,
                    RunLink(run.Id, group.Key), CommentLink(number, previous.Comment),
                    priorQuestion == null ? null : CommentLink(number, priorQuestion.Comment), false));
            }
            var attempt = matching.Where(r => r.Attempt == run.Attempt).ToArray();
            bool started = attempt.FirstOrDefault()?.Kind == "start";
            // 作成時点が古くても、待機中の指定実行や再オープン後に選定したバッチは現在の対象。
            bool oldStart = started && since != null && comments.Single(c => c.Id() == attempt[0].Comment).Created() <= since;
            if (since != null && run.CreatedAt <= since && run.Status == "completed" && (!started || oldStart))
                historical.Add(run.Id);
            var result = started && attempt.Length == 2 ? attempt[1] : null;
            string? claim = run.Request == null ? null :
                $"<!-- codex-request:v1:{number}:{run.Request}:{run.Id}:{run.Attempt} -->";
            var inconsistent = attempt.Length > 2 || (attempt.Length > 0 && !started) ||
                result?.Kind is "unknown" or "start" ||
                (started && claim != null && claims.Count(c => c.Text("body").TrimEnd() == claim &&
                    c.Created() == c.GetProperty("updated_at").GetDateTimeOffset()) != 1);
            var state = run.Status switch
            {
                "requested" or "queued" or "pending" or "waiting" or "in_progress" => "checking",
                "completed" when run.Conclusion is "cancelled" => "cancelled",
                "completed" when run.Conclusion is "success" => "success",
                "completed" when run.Conclusion != null => "failure",
                _ => "unknown"
            };
            var outcome = result?.Kind ?? "none";
            bool live = state == "checking";
            if (run.Attempt > 1 && (run.Request != null || attempt.Length == 0)) state = "rerun";
            else if (inconsistent) state = "unknown";
            else if (oldStart && live) state = "checking";
            else if (result == null && !historical.Contains(run.Id) &&
                (live || (state == "success" && run.Request != null && !started)))
            {
                var jobs = await Pages($"actions/runs/{run.Id}/attempts/{run.Attempt}/jobs", ct, "jobs");
                (state, outcome) = Steps(number, run, jobs, started, state, outcome);
            }

            Uri? resultLink = result != null && !inconsistent ? CommentLink(number, result.Comment) : null;
            var question = outcome == "question" && result != null ? Question(records, result) : null;
            Uri? questionLink = question == null || inconsistent ? null : CommentLink(number, question.Comment);
            var evidence = new RunEvidence(run.Id, run.Attempt, run.Request, state, inconsistent ? "none" : outcome,
                RunLink(run.Id, run.Attempt), resultLink, questionLink, false);
            candidates.Add((evidence, started, live));
        }

        // 同時に拒否された指定起動で、定期バッチが実際に処理した対象を上書きしない。
        var relevant = candidates.Where(c => !historical.Contains(c.Evidence.Id)).ToArray();
        // 結果を記録したバッチは終了まで再評価不可。別途待機中の指定 Run も隠さない。
        var current = relevant.FirstOrDefault(c => c.Started && c.Live && c.Evidence.Result == "none").Evidence ??
            relevant.FirstOrDefault(c => c.Live && c.Evidence.Result == "none").Evidence ??
            relevant.FirstOrDefault(c => c.Live && c.Evidence.Result != "ineligible").Evidence ??
            relevant.FirstOrDefault(c => c.Evidence.Result != "ineligible").Evidence ??
            relevant.FirstOrDefault().Evidence;
        if (current != null)
        {
            var index = candidates.FindIndex(c => c.Evidence == current);
            var item = candidates[index];
            if (relevant.Count(c => c.Live && c.Started && c.Evidence.Result == "none") > 1 ||
                (current.RequestId != null && !item.Started &&
                 relevant.Count(c => c.Evidence.RequestId == current.RequestId) > 1))
                current = current with { State = "unknown" };
            candidates[index] = (current with { Current = true }, item.Started, item.Live);
        }
        return candidates.Select(c => c.Evidence).Concat(history).ToArray();
    }

    private static (string State, string Result) Steps(int number, Run run, List<JsonElement> jobs,
        bool started, string state, string result)
    {
        bool queued = false;
        foreach (var job in jobs)
        {
            // URL 自体に試行を指定済み。応答にも試行があれば一致を必須にする。
            if (job.Id("run_id") != run.Id ||
                (job.TryGetProperty("run_attempt", out _) && job.Number("run_attempt") != run.Attempt))
                throw new JsonException();
            var target = $"Codex issue #{number}";
            var name = job.Text("name");
            bool match = name == target || name.EndsWith(" / " + target, StringComparison.Ordinal);
            if (state == "checking" && job.Text("status") == "queued" && (match || run.Request != null))
                queued = true;
            if (!job.TryGetProperty("steps", out var steps) || steps.ValueKind == JsonValueKind.Null) continue;
            foreach (var step in steps.EnumerateArray())
            {
                if (run.Request != null && !started && step.Text("name") == "Codex target rejected" &&
                    step.GetProperty("conclusion").GetString() == "success") return ("success", "ineligible");
                if (!started || !match || run.Status != "in_progress" || job.Text("status") != "in_progress" ||
                    step.Text("status") != "in_progress") continue;
                if (step.Text("name") == "Classify issue without modifying files") return ("evaluating", result);
                if (step.Text("name") == "Run Codex with ChatGPT login") return ("implementing", result);
            }
        }
        return (queued ? "queued" : state, result);
    }
}
