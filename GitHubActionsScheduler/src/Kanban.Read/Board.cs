using Scheduler.Core.Contracts;

namespace Kanban.Read;

public sealed record BoardSnapshot(
    RepositoryKey Repository, string DefaultBranch, string Login, DateTimeOffset CheckedAt,
    IReadOnlyList<IssueCard> Cards);

public sealed record IssueCard(
    int Number, string Title, string Body, string Priority,
    int? Parent, IReadOnlyList<int> Children, IReadOnlyList<int> BlockedBy, IReadOnlyList<int> ClosedDependencies,
    CardFacts Facts, IReadOnlyList<RunEvidence> Runs, IReadOnlyList<Pull> Pulls)
{
    public CardStatus Status => Facts.Decide();
    public IReadOnlyList<BoardLabel> Labels { get; init; } = [];
    internal bool WorkflowActive { get; init; } = true;
    // 通常選定では依頼者の権限と過去の失敗は選定条件に含まれない。
    public string AutomaticSelection => Facts switch
    {
        { Complete: false } or { Run: "unknown" or "rerun" } => "未確認（取得不足または実行の照合が必要）",
        _ when !WorkflowActive => "対象外（ワークフロー無効）",
        { Issue: "closed" } => "対象外（クローズ済み）",
        { Ready: false } => "対象外（ai-ready なし）",
        { Parent: true } => "対象外（子 Issue あり）",
        { Blocked: true } => "対象外（先行 Issue が未完了）",
        { Pr: not "none" } => "対象外（既存 PR あり）",
        { Held: true, Recheck: false } => "対象外（保留中）",
        { Held: true } => "候補（回答を再評価）",
        { Branch: true } => "選定候補（作業ブランチあり。実装前に要確認）",
        _ => "候補（ai-ready あり、保留なし）"
    };
    public RunEvidence? Current => Runs.FirstOrDefault(r => r.Current);
}

public sealed record Pull(int Number, string State, Uri Link);

public sealed record RunEvidence(long Id, int Attempt, string? RequestId, string State, string Result,
    Uri Link, Uri? ResultLink, Uri? QuestionLink, bool Current);

// #108 の入力・表示コード。取得側で観測した事実と、送信側だけが知る予約状態を分けて扱える。
public sealed record CardStatus(string Column, string Detail, bool CanRequest, string Reason);

public sealed record CardFacts(
    string Issue, string Run, string Result, string Pr, bool Ready, bool Complete, bool Authorized,
    bool Parent, bool Blocked, bool Held, bool Recheck, bool Branch, bool Reopened, bool Oversized = false)
{
    public CardStatus Decide()
    {
        static CardStatus Review(string detail, string? reason = null) => new("review", detail, false, reason ?? detail);

        if (Issue == "closed") return new("done", "closed", false, "closed");
        if (Issue != "open" || !Complete) return Review("incomplete");
        if (Run is "unknown" or "rerun") return Review(Run);
        if (Pr != "none")
            return Pr switch
            {
                "draft" => Review("draft", "pr_exists"),
                "open" => Review("open_pr", "pr_exists"),
                "merged" when Reopened => Review("reopened"),
                "merged" => Review("merged_open"),
                "closed" => Review("closed_pr", "pr_exists"),
                _ => Review("incomplete")
            };
        if (Run is "evaluating" or "implementing") return new("working", Run, false, "active");
        if (Run is "sending" or "accepted" or "queued" or "checking") return new("queued", Run, false, "active");
        if (Run is "cancelled" or "failure") return Review(Run);
        if (Run is not ("none" or "success")) return Review("unknown");
        if (Oversized) return Review("oversized");
        if (Result == "question" && !(Held && Recheck)) return Review("question");
        if (Result is "no_changes" or "test_failed" or "ineligible" or "failure") return Review(Result);
        if (Result is not ("none" or "question") || (Run == "success" && Result == "none"))
            return Review("unknown");
        if (Held && !Recheck) return Review("held");
        if (Branch) return Review("branch_exists");
        string? reason = !Authorized ? "permission" : !Ready ? "not_ready" :
            Parent ? "parent" : Blocked ? "blocked" : null;
        if (Held) return new("review", "answered", reason == null, reason ?? "eligible");
        return new("unstarted", reason ?? "ready", reason == null, reason ?? "eligible");
    }
}
