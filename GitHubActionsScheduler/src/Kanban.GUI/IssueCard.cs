using System.Text.RegularExpressions;

namespace Kanban.GUI;

// Display data only. Eligibility and column decisions belong to the reader.
public sealed record IssueCard(
    int Number, string Title, string Body, string Priority,
    string Issue, string Run, string Result, string Pr,
    string Column, string Detail, bool CanRequest, string Reason,
    IReadOnlyList<int> BlockedBy, IReadOnlyDictionary<string, string> Links,
    bool Complete = true)
{
    public string NumberLabel => $"#{Number}";
    public string? Tracking { get; init; }
    public string? Relations { get; init; }
    public string? Attempt { get; init; }
    public bool Connected { get; init; }
    public bool IsParent { get; init; }
    public IReadOnlyList<Read.BoardLabel> Labels { get; init; } = [];
    public string AutomaticSelection { get; init; } = "未確認（デモ）";
    public string PriorityLabel => Priority switch
    {
        "high" => "優先度 高", "medium" => "優先度 中", "low" => "優先度 低", _ => "優先度 不明"
    };

    public string Dependencies => !Complete ? "取得できません" :
        BlockedBy.Count == 0 ? "なし" : string.Join("、", BlockedBy.Select(n => $"#{n}"));

    public string IssueLabel => Issue switch
    {
        "open" => "オープン", "closed" => "クローズ", _ => "不明"
    };
    public string RunLabel => Run == "none" ? "なし" : Status(Run);
    public string ResultLabel => Result == "none" ? "記録なし" : Status(Result);
    public string PrLabel => Pr switch
    {
        "none" => "なし", "draft" => "ドラフト", "open" => "公開中",
        "merged" => "マージ済み", "closed" => "未統合でクローズ", _ => "不明"
    };

    public string StatusLabel => Connected && Detail == "ready" ? "依頼候補" : Status(Detail);

    private static string Status(string key) => key switch
    {
        "ready" => "依頼可能", "not_ready" => "許可ラベルなし", "blocked" => "依存待ち",
        "parent" => "親 Issue", "permission" => "実行条件を要確認", "branch_exists" => "作業ブランチあり",
        "oversized" => "コメント量超過", "closed_pr" => "PR 未統合でクローズ",
        "incomplete" => "取得不足", "held" => "保留中", "answered" => "回答済み",
        "ineligible" => "対象外", "accepted" => "受付済み", "checking" => "確認中",
        "evaluating" => "要件判定中", "implementing" => "実装中", "queued" => "Runner 待ち",
        "cancelled" => "取り消し", "unknown" => "結果不明", "question" => "回答待ち",
        "no_changes" => "変更なし", "test_failed" => "テスト失敗", "failure" => "実行失敗",
        "draft" => "レビュー待ち", "open_pr" => "PR 公開中", "merged_open" => "統合後も未完了",
        "closed" => "クローズ", "reopened" => "再オープン", "success" => "実行成功",
        "published" => "PR 作成済み", "sending" => "送信中", "rerun" => "再実行を要確認",
        _ => "状態不明"
    };

    public string Eligibility => CanRequest ? Connected ? "依頼候補" : "依頼可能" : "依頼不可";
    public string Explanation => Reason switch
    {
        "eligible" when CanRequest => Detail == "answered" ? "回答を再評価できます。" :
            Connected ? "送信前に最新の条件を確認します。" : "実行条件を満たしています。",
        "pending" => "未解決の指定依頼があります。再送せず、指定実行と Issue を照合してください。",
        "parent" => "親 Issue は対象外です。子 Issue を選択してください。",
        "permission" => "アカウントの種類、リポジトリの書き込み権限、ワークフローが有効かを確認してください。",
        "branch_exists" => $"作業ブランチ codex/issue-{Number} が既にあります。変更を確認してください。",
        "oversized" => "質問や回答を含むコメントの量が処理上限を超えています。",
        "rerun" => "同じ実行が再試行されました。実行ログで試行ごとの結果を確認してください。",
        "pr_exists" when Detail == "closed_pr" => "関連する PR は未マージで閉じられています。以前の変更を確認してください。",
        "not_ready" => "ai-ready ラベルがありません。",
        "blocked" => "先行 Issue の完了を待っています。",
        "incomplete" => "必要な情報を取得できません。再読み込みしてください。",
        "held" => "保留されています。Issue のコメントを確認してください。",
        "ineligible" => "対象外です。実行ログで理由を確認してください。",
        "active" when Detail == "sending" => "送信中です。受付の確認をお待ちください。",
        "active" => "進行中の依頼があります。",
        "cancelled" => "取り消されました。残った変更や実行を確認してください。",
        "unknown" => "結果不明です。再送せず Actions と Issue の記録を照合してください。",
        "question" => "質問への回答を待っています。",
        "no_changes" => "変更がありません。結果コメントを確認してください。",
        "test_failed" => "テストに失敗しました。結果コメントを確認してください。",
        "failure" => "実行に失敗しました。実行ログを確認してください。",
        "pr_exists" => "関連する PR があります。変更を確認してください。",
        "merged_open" => "マージ済みです。Issue の状態を確認してください。",
        "closed" => "Issue はクローズ済みです。",
        "reopened" => "再オープンされました。以前の PR を確認してください。",
        _ => "条件を確認できません。"
    };

    public Uri? Destination(string repository, string kind)
    {
        if (!Links.TryGetValue(kind, out var url) ||
            !Regex.IsMatch(repository, @"\A[A-Za-z0-9-]+/[A-Za-z0-9._-]+\z") ||
            repository.Split('/')[1] is "." or "..") return null;

        var path = kind switch
        {
            "run" => @"actions/runs/[1-9][0-9]*(/attempts/[1-9][0-9]*)?",
            "request" => @"actions/(runs/[1-9][0-9]*|workflows/codex-issues\.yml)",
            "issue" => $"issues/{Number}",
            "question" or "result" => $"issues/{Number}#issuecomment-[1-9][0-9]*",
            "pr" => "pull/[1-9][0-9]*",
            _ => null
        };
        // Validate the raw URL before any URI normalization or shell invocation.
        return path != null && Regex.IsMatch(url, $@"\Ahttps://github\.com/{Regex.Escape(repository)}/{path}\z")
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
    }
}
