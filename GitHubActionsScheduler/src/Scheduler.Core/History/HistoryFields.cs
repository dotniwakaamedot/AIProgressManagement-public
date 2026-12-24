using System.Text.RegularExpressions;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.History;

internal static class HistoryFields
{
    private const string Hidden = "非表示";
    private const RegexOptions SafeOptions = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private static readonly Regex Metadata = new(@"\A[\p{L}\p{M}\p{N} ./_()（）\-]+\z", SafeOptions);
    private static readonly Regex Sensitive = new(
        @"github_pat_|gh[pousr]_|bearer|authorization|password|secret|token|inputs?|stdout|stderr|gh api|error|エラー",
        SafeOptions | RegexOptions.IgnoreCase);

    // 設定や CLI の出力は受け取らない。文字列を持つ項目は読み出し時も検査する。
    public static DecisionRecord ForStorage(DecisionRecord record)
    {
        if (record.SchemaVersion != SchedulerJson.SchemaVersion || record.DecisionId == Guid.Empty ||
            record.EvaluatedAtUtc.Offset != TimeSpan.Zero ||
            record.ScheduledAtUtc is { Offset.Ticks: not 0 } ||
            record.Window is { FirstAtUtc.Offset.Ticks: not 0 } or { LastAtUtc.Offset.Ticks: not 0 } ||
            record.RunId is <= 0 || record.RunId is null && record.RunStatus is not null ||
            record.Conclusion is not null && record.RunStatus != ActionStatus.Completed)
            throw new InvalidDataException("履歴のバージョン、判定 ID、UTC 時刻または Run 情報が不正です。");

        var resolution = record.Resolution;
        if (resolution is not null)
        {
            if (resolution.DecisionId != record.DecisionId || resolution.ResolvedAtUtc.Offset != TimeSpan.Zero ||
                string.IsNullOrWhiteSpace(resolution.Reason) ||
                (resolution.Kind == ResolutionKind.LinkRun
                    ? resolution.RunId is not > 0 || resolution.RunId != record.RunId
                    : resolution.RunId is not null || record.RunId is not null))
                throw new InvalidDataException("履歴の保留解決情報が不正です。");

            resolution = resolution with
            {
                Reason = (resolution.Kind, resolution.Reason) switch
                {
                    (ResolutionKind.LinkRun, "GitHub の実行記録で対象と Run ID の一致を確認") => resolution.Reason,
                    (ResolutionKind.ConfirmNotAccepted, "GitHub の監査記録で未受理を確認") => resolution.Reason,
                    _ => Hidden
                }
            };
        }

        var target = record.Target;
        var repository = target.Repository;
        return record with
        {
            TaskId = Clean(record.TaskId),
            TaskName = Clean(record.TaskName),
            Target = new WorkflowTarget(new RepositoryKey(Clean(repository.Host), Clean(repository.Repository)),
                Clean(target.Workflow), Clean(target.Ref)),
            Conclusion = record.Conclusion switch
            {
                null or "success" or "failure" or "neutral" or "cancelled" or "skipped" or "timed_out"
                    or "action_required" or "stale" or "startup_failure" => record.Conclusion,
                _ => Hidden
            },
            Resolution = resolution
        };
    }

    private static string Clean(string text) =>
        text.Length <= 512 && Metadata.IsMatch(text) && !Sensitive.IsMatch(text) ? text : Hidden;
}
