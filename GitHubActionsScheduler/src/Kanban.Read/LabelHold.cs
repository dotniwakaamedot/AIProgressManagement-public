using System.Text.Json;

namespace Kanban.Read;

using static Fields;

public sealed partial class BoardReader
{
    internal static bool IsReadFailure(Exception error) => error is Failed;

    private async Task<JsonElement> LastHold(int number, CancellationToken ct)
    {
        var history = await Pages($"issues/{number}/events", ct);
        return history.Where(e => e.Text("event") is "labeled" or "unlabeled" &&
                e.GetProperty("label").Text("name") == "ai-needs-review")
            .OrderBy(e => e.Created()).ThenBy(e => e.Id()).LastOrDefault();
    }

    private async Task<JsonElement[]> HoldComments(JsonElement issue, CancellationToken ct)
    {
        int number = issue.Number();
        var comments = (await Pages($"issues/{number}/comments", ct)).OrderBy(c => c.Id()).ToArray();
        if (comments.Length != issue.GetProperty("comments").GetInt32() ||
            comments.Any(c => !Same(c.Text("issue_url"), $"https://api.github.com/{_base}/issues/{number}")))
            throw new JsonException();
        return comments;
    }

    // ラベルが付いてから開始の記録までの間は、以前の完了コメントで解除を許可しない。
    internal async Task<(long? Id, string? Reason)> LabelHold(JsonElement issue, CancellationToken ct)
    {
        int number = issue.Number();
        var last = await LastHold(number, ct);
        if (last.ValueKind != JsonValueKind.Object || last.Text("event") != "labeled")
            return (null, "保留の付与履歴を確認できません。");
        if (!last.GetProperty("actor").Bot())
            return (last.Id(), "ワーカー以外による保留です。GitHub で理由を確認してください。");

        var comments = await HoldComments(issue, ct);
        var records = Records(comments.Where(c => c.Created() >= last.Created()).ToArray());
        var reason = records.LastOrDefault()?.Kind switch
        {
            "question" => "回答後の再評価には ai-ready と ai-needs-review を維持してください。",
            "test_failed" => "個別テスト失敗",
            "no_changes" => "変更なし",
            "failure" => "失敗・確認待ち",
            "published" => "ドラフト PR を作成",
            _ => "保留の理由を確認できません。"
        };
        var result = records.LastOrDefault();
        return (last.Id(), result is { Run: > 0 }
            ? $"{reason}（Run {result.Run}・試行 {result.Attempt}・記録 {result.Comment}）" : reason);
    }

    internal async Task<bool> CanRelease(LabelSession session, CancellationToken ct)
    {
        if (session.HoldId == null) return false;
        int number = session.Number;
        var branch = $"codex/issue-{number}";
        if (Pulls(await Pages("pulls?state=all", ct), branch).Length != 0 ||
            (await Pages("branches", ct)).Any(b => b.Text("name") == branch)) return false;

        var repo = await Get(_base, ct);
        var workflow = await Get($"{_base}/actions/workflows/{Workflow}", ct);
        if (repo.Id() != session.RepositoryId || workflow.Text("path") != WorkflowPath) return false;
        var runs = await Pages($"actions/workflows/{Workflow}/runs", ct, "workflow_runs");
        // 通常の起動は開始コメントが付く前に対象を特定できない。
        if (runs.Any(r => r.Text("status") != "completed")) return false;
        var activity = ParseRuns(runs, workflow.Id(), repo.Text("default_branch"));

        var issue = await Get($"{_base}/issues/{number}", ct);
        if (issue.Id() != session.IssueId || issue.Number() != number || issue.TryGetProperty("pull_request", out _))
            return false;
        var comments = await HoldComments(issue, ct);
        if (!ValidClaims(number, comments, activity)) return false;
        var records = Records(comments);
        if (records is not [.., { Kind: "start" } start, { Kind: "test_failed" or "no_changes" or "failure" } result] ||
            start.Run != result.Run || start.Attempt != result.Attempt ||
            !activity.TryGetValue(start.Run, out var run) || run.Attempt != start.Attempt ||
            run.Target != null && run.Target != number || run.Conclusion == null) return false;
        var current = (await Evidence(number, records, comments, activity, null, ct)).SingleOrDefault(r => r.Current);
        if (current?.Id != start.Run || current.State is not ("failure" or "success") ||
            current.Result != result.Kind) return false;

        var last = await LastHold(number, ct);
        return last.ValueKind == JsonValueKind.Object && last.Id() == session.HoldId &&
            last.Text("event") == "labeled" && last.GetProperty("actor").Bot() &&
            comments.Single(c => c.Id() == start.Comment).Created() >= last.Created();
    }
}
