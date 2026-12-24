using System.Text.RegularExpressions;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Operations;

namespace Scheduler.GUI.Monitoring;

internal static partial class MonitorText
{
    // 外部から来る表示名・パスなどに認証情報や複数行の出力が混入したら全体を伏せる。
    [GeneratedRegex(@"gh[pousr]_|github_pat_|bearer\b|token|password|secret|authorization|://[^/\s]+@|[?&]\w+=|[\r\n]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();

    public static string Label(string? value) => string.IsNullOrWhiteSpace(value) ? "—"
        : Sensitive().IsMatch(value) ? "（非表示）" : value;

    public static string Utc(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "—";

    public static string Target(WorkflowTarget target) =>
        $"{Label(target.Repository.Host)}/{Label(target.Repository.Repository)}  ·  {Label(target.Workflow)} @ {Label(target.Ref)}";

    public static string Status(OperationStatus status) => status switch
    {
        OperationStatus.Completed => "処理完了",
        OperationStatus.Busy => "他の操作が進行中です。しばらく待ってください。",
        OperationStatus.InvalidRequest => "要求内容を確認してください。",
        OperationStatus.Conflict => "状態が変更されました。再読み込みしてください。",
        OperationStatus.StorageError => "設定または状態の読み書きに失敗しました。",
        OperationStatus.HistoryError => "履歴の記録に失敗しました。状態を確認してください。",
        _ => "結果不明"
    };

    public static string Read(ReadStatus status) => status switch
    {
        ReadStatus.AuthError => "認証失敗",
        ReadStatus.PermissionDenied => "権限不足",
        ReadStatus.RateLimited => "レート制限",
        ReadStatus.NotFound => "対象なし",
        ReadStatus.Incomplete => "部分取得",
        _ => "取得不可"
    };

    private static string Check(CheckStatus status) => status switch
    {
        CheckStatus.Passed => "確認済み",
        CheckStatus.Failed => "失敗",
        _ => "未確認"
    };

    public static string Diagnosis(MonitorDiagnosis result)
    {
        var connection = result.Connection is { Status: ReadStatus.Complete, Data: { } c }
            ? $"接続成功　{Label(c.Host)} / {Label(c.User)}　既定ブランチ {Label(c.DefaultBranch)}\n" +
              $"Workflow 有効 {Check(c.WorkflowEnabled)}　ref {Check(c.RefExists)}　入力 {Check(c.InputsValid)}　起動権限 {Check(c.DispatchPermission)}"
            : $"接続確認　{Read(result.Connection.Status)}";
        var runners = result.Runners is { Status: ReadStatus.Complete, Data: { } r }
                      && r.Online >= r.Busy && r.Busy >= 0
            ? $"空き {r.Online - r.Busy} 台（オンライン {r.Online} 台、使用中 {r.Busy} 台）"
            : $"取得不可（{Read(result.Runners.Status)}）";
        return $"{connection}\nRunner　{runners}";
    }

    public static string TaskReport(WindowsTaskReport report)
    {
        var invalidPath = report is { Status: WindowsTaskStatus.InvalidPath, Definition: not null, Enabled: not null };
        if (report.Status != WindowsTaskStatus.Succeeded && !invalidPath)
            return report.Status switch
            {
                WindowsTaskStatus.Missing => "未登録",
                WindowsTaskStatus.Conflict => "同名の別タスクがあります。",
                WindowsTaskStatus.AccessDenied => "タスクの操作権限がありません。",
                WindowsTaskStatus.InvalidPath => "実行ファイルまたは作業フォルダーを確認してください。",
                _ => "タスクの操作に失敗しました。"
            };

        var enabled = report.Enabled switch { true => "有効", false => "無効", _ => "設定不明" };
        var actual = report.Definition is { } task
            ? $"\n登録先　{Label(task.ExecutablePath)}\n作業場所　{Label(task.WorkingDirectory)}　ユーザー　{Label(task.User)}"
            : "";
        var warning = invalidPath ? "実行ファイルまたは作業フォルダーを確認してください。\n" : "";
        return $"{warning}登録済み（{enabled}）　前回 {Utc(report.LastRunAtUtc)}　最終結果 {report.LastResult?.ToString() ?? "—"}　次回 {Utc(report.NextRunAtUtc)}{actual}";
    }

    public static string Decision(DecisionResult result) => result switch
    {
        DecisionResult.Dispatched => "受付済み",
        DecisionResult.SkippedCapacity => "枠で見送り",
        DecisionResult.SkippedDisabled => "無効で見送り",
        DecisionResult.SkippedDuplicate => "重複で見送り",
        DecisionResult.SkippedCatchUp => "回収見送り",
        DecisionResult.ApiError => "API エラー",
        DecisionResult.AuthError => "認証エラー",
        DecisionResult.DispatchError => "送信拒否",
        DecisionResult.DispatchUnknown => "受付不明",
        DecisionResult.WouldDispatch => "起動可能（模擬）",
        _ => "不明"
    };

    public static string Reason(DecisionReason reason) => reason switch
    {
        DecisionReason.Accepted => "GitHub が受理",
        DecisionReason.LimitReached => "上限到達",
        DecisionReason.WorkerActive => "同じワーカーが未完了",
        DecisionReason.Disabled => "タスク無効",
        DecisionReason.AlreadyProcessed => "処理済み",
        DecisionReason.UnresolvedReservation => "未解決の予約あり",
        DecisionReason.CatchUpDisabled => "回収無効",
        DecisionReason.IncompleteData => "取得不完全",
        DecisionReason.RateLimited => "レート制限",
        DecisionReason.AuthenticationFailed => "認証失敗",
        DecisionReason.PermissionDenied => "権限不足",
        DecisionReason.ReadFailed => "読み取り失敗",
        DecisionReason.Rejected => "受付拒否",
        DecisionReason.ResponseLost => "応答なし",
        DecisionReason.MissingRunId => "Run ID 不明",
        DecisionReason.Interrupted => "処理中断",
        DecisionReason.DryRun => "模擬実行",
        _ => "不明"
    };

    public static string RunStatus(ActionStatus? status) => status switch
    {
        ActionStatus.Requested => "要求済み",
        ActionStatus.Queued => "キュー待ち",
        ActionStatus.Waiting => "待機中",
        ActionStatus.Pending => "保留中",
        ActionStatus.InProgress => "実行中",
        ActionStatus.Completed => "完了",
        _ => "未確認"
    };

    public static object HistoryRow(DecisionRecord entry) => new
    {
        Name = Label(entry.TaskName),
        Target = Target(entry.Target),
        Scheduled = Utc(entry.ScheduledAtUtc),
        Evaluated = Utc(entry.EvaluatedAtUtc),
        Trigger = entry.Trigger switch
        {
            Trigger.Manual => "手動", Trigger.Scheduled => "定期", Trigger.CatchUp => "回収", _ => "不明"
        },
        Capacity = entry.Slots is { } s
            ? $"実行 {s.Running}　待機 {s.Queued}（{(s.CountQueuedJobs ? "含む" : "除外")}）　予約 {s.Reserved}　上限 {s.Limit}"
            : "未取得",
        Result = Decision(entry.Result),
        Reason = Reason(entry.Reason),
        RunId = (entry.RunId ?? entry.Resolution?.RunId)?.ToString() ?? "—",
        Resolution = entry.Resolution?.Kind switch
        {
            ResolutionKind.LinkRun => "Run ID を紐付け",
            ResolutionKind.ConfirmNotAccepted => "未受理を確認",
            _ => "—"
        },
        Run = RunStatus(entry.RunStatus),
        Final = entry.Conclusion switch
        {
            null => "未確定", "success" => "成功", "failure" => "失敗", "cancelled" => "取消",
            "timed_out" => "時間切れ", "skipped" => "スキップ", "neutral" => "中立",
            "action_required" => "操作が必要", "stale" => "期限切れ", "startup_failure" => "起動失敗",
            _ => "不明"
        },
        Window = entry.Window is { } w ? $"{Utc(w.FirstAtUtc)} ～ {Utc(w.LastAtUtc)}（{w.DueCount} 件中 {w.AggregatedCount} 件集約）" : "—",
        entry.DecisionId,
        entry.RequestId
    };
}
