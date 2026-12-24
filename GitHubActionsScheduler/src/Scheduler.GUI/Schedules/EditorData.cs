using Scheduler.Core.Contracts;
using Scheduler.GUI.RepositorySettingsView;

namespace Scheduler.GUI.Schedules;

// #59 の接続先。保存側で版を照合し、予定の再計算と状態の保全を行う。
// 画面の古い SchedulerState で予約・履歴を上書きできないよう、設定のみを渡す。
public sealed record SettingsEdit(
    long ExpectedGeneration, long ExpectedRevision,
    IReadOnlyList<ScheduleDefinition> Schedules, IReadOnlyList<RepositorySettings> Repositories);

public sealed record EditorData(
    SchedulerSnapshot Snapshot, IReadOnlyDictionary<RepositoryKey, SlotUsage> Usage)
{
    public IReadOnlyDictionary<RepositoryKey, ReadStatus> Failures { get; init; } =
        new Dictionary<RepositoryKey, ReadStatus>();
}

public sealed record EditorResponse(OperationStatus Status, EditorData? Data = null);

public interface IEditorSource : IRepositoryCatalog
{
    Task<EditorResponse> LoadAsync();
    Task<EditorResponse> SaveAsync(SettingsEdit edit);
}

internal sealed record ScheduleRow(
    ScheduleDefinition Definition, RepositoryRow Repository, ScheduleState? State)
{
    public string Enabled => Definition.Enabled ? "有効" : "無効";
    public string Plan => Definition.Schedule switch
    {
        DailySchedule day => $"毎日 {day.LocalTime:HH:mm}",
        IntervalSchedule interval => $"{interval.IntervalMinutes} 分ごと",
        _ => "不明"
    };
    public string Next => Format(State?.NextRunAtUtc);
    public string Previous => Format(State?.LastEvaluatedAtUtc);
    public string Result => State?.LastResult switch
    {
        DecisionResult.Dispatched => "起動受付",
        DecisionResult.SkippedCapacity => "枠不足",
        DecisionResult.SkippedDisabled => "無効",
        DecisionResult.SkippedDuplicate => "重複",
        DecisionResult.SkippedCatchUp => "回収なし",
        DecisionResult.ApiError => "API エラー",
        DecisionResult.AuthError => "認証エラー",
        DecisionResult.DispatchError => "起動拒否",
        DecisionResult.DispatchUnknown => "起動結果不明",
        DecisionResult.WouldDispatch => "起動可能（模擬）",
        _ => "未判定"
    };

    private static string Format(DateTimeOffset? time) =>
        time?.ToLocalTime().ToString("yyyy/MM/dd HH:mm") ?? "—";
}
