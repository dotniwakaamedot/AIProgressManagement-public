using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;
using Scheduler.GUI.RepositorySettingsView;

namespace Scheduler.GUI.Schedules;

public partial class ScheduleForm : UserControl
{
    private readonly string id;
    private readonly DateTimeOffset? originalFirst;

    internal ScheduleForm(RepositoryRow[] repositories, ScheduleDefinition? schedule, IRepositoryCatalog catalog)
    {
        InitializeComponent();
        this.catalog = catalog;
        id = schedule?.Id ?? Guid.NewGuid().ToString("N");
        TaskName.Text = schedule?.Name ?? "";
        Enabled.IsChecked = schedule?.Enabled ?? false;
        CatchUp.IsChecked = schedule?.CatchUp ?? false;
        Repository.ItemsSource = repositories;
        Repository.SelectedItem = schedule == null ? repositories[0] :
            repositories.Single(r => RepositoryRow.Normalize(r.Settings.Repository) ==
                RepositoryRow.Normalize(schedule.Target.Repository));
        Workflow.Text = schedule?.Target.Workflow ?? "";
        Ref.Text = schedule?.Target.Ref ?? "";
        Inputs.Text = schedule == null ? "{}" : JsonSerializer.Serialize(schedule.Inputs, SchedulerJson.Options);
        InitializeLookup();

        Interval.Checked += (_, _) => ShowPlan(false);
        Daily.Checked += (_, _) => ShowPlan(true);
        var interval = schedule?.Schedule as IntervalSchedule;
        var daily = schedule?.Schedule as DailySchedule;
        var minutes = Enumerable.Range(1, 60).Concat([90, 120])
            .Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        Amount.ItemsSource = minutes;
        Amount.Text = interval?.IntervalMinutes.ToString(CultureInfo.InvariantCulture) ?? "60";
        Unit.SelectionChanged += (_, _) =>
        {
            var text = Amount.Text;
            Amount.ItemsSource = Unit.SelectedIndex == 1
                ? Enumerable.Range(1, 24).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray()
                : minutes;
            Amount.Text = text;
        };
        static string[] Parts(int count) => Enumerable.Range(0, count)
            .Select(i => i.ToString("00", CultureInfo.InvariantCulture)).ToArray();
        FirstHour.ItemsSource = DailyHour.ItemsSource = Parts(24);
        FirstMinute.ItemsSource = DailyMinute.ItemsSource = Parts(60);
        originalFirst = interval?.FirstRunAtUtc;
        var local = originalFirst?.LocalDateTime ?? DateTime.Now.AddHours(1);
        SpecifyFirst.IsChecked = originalFirst.HasValue;
        FirstDate.SelectedDate = local.Date;
        FirstHour.SelectedIndex = local.Hour;
        FirstMinute.SelectedIndex = local.Minute;
        DailyHour.SelectedIndex = daily?.LocalTime.Hour ?? 9;
        DailyMinute.SelectedIndex = daily?.LocalTime.Minute ?? 0;
        if (daily == null)
            Interval.IsChecked = true;
        else
            Daily.IsChecked = true;
    }

    private void ShowPlan(bool daily)
    {
        DailyPanel.Visibility = daily ? Visibility.Visible : Visibility.Collapsed;
        IntervalPanel.Visibility = daily ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Repository_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.RemovedItems.Count > 0)
            ResetOptions();
        if (Repository.SelectedItem is RepositoryRow row)
            Limit.Text = $"共通設定で管理   上限 {row.Settings.MaxConcurrentJobs} 枠   待機を{row.CountQueued}   空き {row.Available}";
    }

    internal ScheduleDefinition Read()
    {
        if (string.IsNullOrWhiteSpace(TaskName.Text))
            throw new FormatException("名称を入力してください。");
        var target = ReadTarget();
        var inputs = ReadInputs();
        CheckInputs(target, inputs);
        return new ScheduleDefinition(id, TaskName.Text.Trim(), Enabled.IsChecked == true, target,
            ReadRule(), CatchUp.IsChecked == true, inputs);
    }

    private WorkflowTarget ReadTarget()
    {
        if (Repository.SelectedItem is not RepositoryRow repository)
            throw new FormatException("リポジトリを選択してください。");
        if (!GitHubCliClient.IsWorkflowFile(Workflow.Text))
            throw new FormatException("Workflow は .yml または .yaml のファイル名を指定してください。");
        if (!ValidRef(Ref.Text))
            throw new FormatException("Ref に有効なブランチ名かタグ名を入力してください。");

        return new WorkflowTarget(repository.Settings.Repository, Workflow.Text, Ref.Text);
    }

    private static bool ValidRef(string value) =>
        value.Length > 0 && value != "@" && !value.StartsWith('-') && !value.StartsWith("refs/") &&
        !value.EndsWith('.') && !value.Contains("..") && !value.Contains("@{") &&
        !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "~^:?*[\\".Contains(c)) &&
        value.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith(".lock"));

    private ScheduleRule ReadRule()
    {
        static TimeOnly Time(ComboBox hour, ComboBox minute)
        {
            if (hour.SelectedIndex < 0 || minute.SelectedIndex < 0)
                throw new FormatException("時と分を選択してください。");
            return new TimeOnly(hour.SelectedIndex, minute.SelectedIndex);
        }
        if (Daily.IsChecked == true)
            return new DailySchedule(Time(DailyHour, DailyMinute));

        var factor = Unit.SelectedIndex == 1 ? 60 : 1;
        if (!int.TryParse(Amount.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            count < 1 || count > int.MaxValue / factor)
            throw new FormatException("間隔は1以上の整数で、分に換算できる範囲で入力してください。");
        if (SpecifyFirst.IsChecked != true)
            return new IntervalSchedule(count * factor);
        if (FirstDate.SelectedDate is not { } date)
            throw new FormatException("初回の日付を選択してください。");
        var local = DateOnly.FromDateTime(date).ToDateTime(Time(FirstHour, FirstMinute));
        // 夏時間の終了で同じ現地時刻が2回ある場合も、編集前の UTC を保つ。
        if (originalFirst?.LocalDateTime == local)
            return new IntervalSchedule(count * factor, originalFirst);
        if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
            throw new FormatException("夏時間の切替で時刻を特定できません。別の時刻を選択してください。");
        var first = TimeZoneInfo.ConvertTimeToUtc(local);
        if (first == DateTime.MinValue || first == DateTime.MaxValue)
            throw new FormatException("初回日時が保存可能な範囲外です。");
        return new IntervalSchedule(count * factor, new DateTimeOffset(first));
    }

    private Dictionary<string, JsonElement> ReadInputs()
    {
        const string message = "Inputs は重複のない JSON オブジェクトで、値は文字列・数値・真偽値のみ指定できます。";
        try
        {
            var inputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Inputs.Text, SchedulerJson.Options);
            if (inputs == null)
                throw new FormatException(message);
            if (inputs.Count > 25)
                throw new FormatException("Inputs は25項目以内にしてください。");
            foreach (var (key, value) in inputs)
            {
                if (string.IsNullOrWhiteSpace(key) || key != key.Trim() || key.Any(char.IsControl))
                    throw new FormatException("Inputs のキーを入力し、前後の空白と制御文字を除いてください。");
                if (value.ValueKind is not
                    (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                    throw new FormatException(message);
                // 文字列のデコードは GetString まで遅延し、不正なサロゲートで例外になる。
                if (Regex.IsMatch(key, @"(?i)(token|password|secret|api[-_]?key)") ||
                    (value.ValueKind == JsonValueKind.String &&
                     Regex.IsMatch(value.GetString()!, @"(?i)(gh[pousr]_|github_pat_|bearer\s+)")))
                    throw new FormatException("秘密情報に見える Inputs を削除してください。");
            }
            // GitHubCliClient と同じく、空白の除去や Unicode エスケープ後の長さで判定する。
            if (JsonSerializer.Serialize(inputs).Length > 65_535)
                throw new FormatException("Inputs は JSON 変換後に 65,535 文字以内になるよう短くしてください。");
            return inputs;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new FormatException(message);
        }
    }
}
