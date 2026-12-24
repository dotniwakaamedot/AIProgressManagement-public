using System.Text.Json.Serialization;
using Scheduler.Core.Contracts;

namespace Kanban.Dispatch;

public enum RequestState { NotSent, Unknown, Accepted, Rejected, Cancelled, Rerun }

public enum RunConclusion { Success, Failure, Neutral, Cancelled, Skipped, TimedOut, ActionRequired, Stale, StartupFailure }

public sealed record RunObservation(int Attempt, ActionStatus Status, RunConclusion? Conclusion)
{
    [JsonIgnore] public bool Cancelled => Conclusion == RunConclusion.Cancelled;
}

public sealed record DispatchRequest(
    string Repository, int IssueNumber, string Workflow, string Branch, Guid RequestId,
    DateTimeOffset ReservedUtc, DateTimeOffset? LastCheckedUtc, RequestState State,
    DecisionReason Reason, long? RunId, RunObservation[] Attempts, DateTimeOffset? ResolvedUtc)
{
    [JsonIgnore] public int? Attempt => Attempts.LastOrDefault()?.Attempt;
    [JsonIgnore] public bool Pending =>
        ResolvedUtc is null && State is not (RequestState.Rejected or RequestState.NotSent);
    [JsonIgnore] public string RunTitle => FormattableString.Invariant($"codex-targeted {IssueNumber} {RequestId:D}");
    [JsonIgnore] public Uri Actions => new($"https://github.com/{Repository}/actions/" +
        (RunId is long id ? $"runs/{id}" : $"workflows/{Workflow}"));

    [JsonIgnore] public string Guidance => State switch
    {
        RequestState.NotSent => "送信前の保存に失敗しました。保存先と既存の予約を確認してください。",
        RequestState.Rejected => "送信は拒否されました。認証、権限と対象を確認してください。",
        _ when !Pending => "照合済みの履歴です。",
        RequestState.Unknown => "再送せず、Actions の起動名と依頼 ID、Issue の記録、PR と作業ブランチを照合してください。",
        RequestState.Cancelled => "取消です。ジョブ、他の実行と残存変更を確認してください。",
        RequestState.Rerun => "再実行です。試行ごとの記録を分けて確認してください。",
        _ => "受付済みです。Actions の試行と Issue の開始・結果コメントを確認してください。"
    };
}
