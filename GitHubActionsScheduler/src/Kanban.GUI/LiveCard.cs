using Kanban.Dispatch;
using DispatchRequest = Kanban.Dispatch.DispatchRequest;
using Kanban.Read;
using Scheduler.Core.Contracts;

namespace Kanban.GUI;

internal static class LiveCard
{
    internal static IssueCard Map(string repository, Read.IssueCard? source, DispatchRequest? request)
    {
        var number = source?.Number ?? request!.IssueNumber;
        var facts = source?.Facts ?? new CardFacts("unknown", "none", "none", "none",
            false, false, false, false, false, false, false, false, false);
        var run = source?.Current;
        var web = $"https://github.com/{repository}";
        var links = new Dictionary<string, string> { ["issue"] = $"{web}/issues/{number}" };

        if (request != null)
        {
            links["request"] = request.RunId is long id ? $"{web}/actions/runs/{id}" :
                $"{web}/actions/workflows/codex-issues.yml";
            // 一覧取得後の照合で試行が変わった場合、古い試行の結果やリンクを引き継がない。
            if (run != null && run.Id == request.RunId &&
                (run.RequestId != request.RequestId.ToString("D") || run.Attempt != request.Attempt))
            {
                run = null;
                facts = facts with { Run = request.State == RequestState.Rerun ? "rerun" : "unknown", Result = "none" };
            }
            else if (run == null || run.Id == request.RunId || facts.Decide().CanRequest)
            {
                // 別 Run で実際に作業中ならその表示を保ち、指定依頼は別枠で示す。
                if (run?.Id != request.RunId)
                {
                    run = null;
                    facts = facts with { Result = "none" };
                }
                facts = facts with { Run = ObservedState(request, run) };
            }
        }
        if (run != null) links["run"] = run.Link.AbsoluteUri;
        if (run?.QuestionLink != null) links["question"] = run.QuestionLink.AbsoluteUri;
        if (run?.ResultLink != null) links["result"] = run.ResultLink.AbsoluteUri;
        if (source?.Pulls.FirstOrDefault() is { } pull) links["pr"] = pull.Link.AbsoluteUri;
        var status = facts.Decide();
        if (request != null && status.CanRequest)
            status = status with { CanRequest = false, Reason = "pending" };

        var relations = new List<string>();
        if (source?.Parent is int parent) relations.Add($"親 #{parent}");
        if (source?.Children.Count > 0) relations.Add("子 " + Numbers(source.Children));
        if (source?.ClosedDependencies.Count > 0) relations.Add("完了済みの先行 " + Numbers(source.ClosedDependencies));
        return new IssueCard(number, source?.Title ?? "保存済みの指定依頼", source?.Body ?? "", source?.Priority ?? "",
            facts.Issue, facts.Run, facts.Result, facts.Pr, status.Column, status.Detail, status.CanRequest,
            status.Reason, source?.BlockedBy ?? [], links, facts.Complete)
        {
            Connected = true,
            IsParent = facts.Parent,
            Labels = source?.Labels ?? [],
            AutomaticSelection = source?.AutomaticSelection ?? "未確認（Issue 未取得）",
            Relations = string.Join("\n", relations),
            Attempt = run == null ? null : $"Run {run.Id} · 試行 {run.Attempt}",
            Tracking = request == null ? null : Describe(request)
        };
    }

    private static string ObservedState(DispatchRequest request, RunEvidence? run)
    {
        if (request.State == RequestState.Unknown) return "unknown";
        if (request.State == RequestState.Rerun) return "rerun";
        if (request.State == RequestState.Cancelled) return "cancelled";
        var latest = request.Attempts.LastOrDefault();
        if (latest == null) return "accepted";
        if (latest.Status == ActionStatus.Completed)
        {
            var expected = latest.Conclusion == RunConclusion.Success ? "success" : "failure";
            return run?.State == expected ? expected : "unknown";
        }
        if (run == null) return "checking";
        return run.State switch
        {
            "queued" => "queued",
            "implementing" or "evaluating" when latest.Status == ActionStatus.InProgress => run.State,
            "checking" => "checking",
            _ => "unknown"
        };
    }

    private static string Numbers(IReadOnlyList<int> numbers) => string.Join("、", numbers.Select(n => $"#{n}"));

    private static string Describe(DispatchRequest request)
    {
        var time = request.LastCheckedUtc?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss") ?? "未照合";
        var run = request.RunId == null ? "Run 未特定" :
            $"Run {request.RunId} · 試行 {request.Attempt?.ToString() ?? "未確認"}";
        var state = request.State switch
        {
            RequestState.Unknown when request.Reason == DecisionReason.ResponseLost => "結果不明（応答なし）",
            RequestState.Unknown when request.Reason == DecisionReason.Interrupted => "結果不明（送信中断）",
            RequestState.Unknown => "結果不明（実行を一意に確認できません）",
            RequestState.Cancelled => "取り消し",
            RequestState.Rerun => "再実行を要確認",
            _ when request.Attempts.LastOrDefault()?.Status == ActionStatus.Completed => "実行終了・結果を確認",
            _ => "受付済み"
        };
        return $"指定依頼 · {state}\n{request.RunTitle}\n{run}\n最終照合 {time}\n{request.Guidance}";
    }
}
