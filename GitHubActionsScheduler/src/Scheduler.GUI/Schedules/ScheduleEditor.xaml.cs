using System.Windows;
using System.Windows.Controls;
using Scheduler.Core.Contracts;
using Scheduler.GUI.RepositorySettingsView;

namespace Scheduler.GUI.Schedules;

public partial class ScheduleEditor : UserControl
{
    private readonly IEditorSource source;
    private EditorData data;
    private RepositoryRow[] repositories = [];
    private ScheduleDefinition? deleting;

    public ScheduleEditor(IEditorSource source, EditorData initial)
    {
        InitializeComponent();
        this.source = source;
        data = initial;
        Refresh();
    }

    private void Refresh()
    {
        repositories = RepositoryRow.Create(data);
        var byKey = repositories.ToDictionary(r => RepositoryRow.Normalize(r.Settings.Repository));
        var states = data.Snapshot.State.Schedules.ToDictionary(s => s.Id);
        RepositoryGrid.ItemsSource = repositories;
        ScheduleGrid.ItemsSource = data.Snapshot.Schedules.Schedules.Select(schedule => new ScheduleRow(
            schedule, byKey[RepositoryRow.Normalize(schedule.Target.Repository)],
            states.GetValueOrDefault(schedule.Id))).ToArray();
        CloseForm();
    }

    private void CloseForm()
    {
        deleting = null;
        Editing.Visibility = Visibility.Collapsed;
        Lists.Visibility = Visibility.Visible;
        (Form.Content as RepositoryForm)?.CancelLookup();
        (Form.Content as ScheduleForm)?.CancelLookup();
        Form.Content = null;
        Reload.Content = "再読込";
        Notice.Text = repositories.Length == 0 ? "最初に「リポジトリ共通設定」で対象を登録してください。" : "";
    }

    private void OpenForm(FrameworkElement form)
    {
        Notice.Text = "";
        Save.Content = deleting is null ? "保存" : "削除を確定";
        Save.IsEnabled = true;
        Form.Content = form;
        Editing.Visibility = Visibility.Visible;
        Lists.Visibility = Visibility.Collapsed;
        Reload.Content = "編集を破棄して再読込";
    }

    private ScheduleDefinition? SelectedSchedule()
    {
        if (ScheduleGrid.SelectedItem is ScheduleRow row)
            return row.Definition;
        Notice.Text = "スケジュールを選択してください。";
        return null;
    }

    private void Schedule_Click(object sender, RoutedEventArgs e)
    {
        if (repositories.Length == 0)
        {
            Lists.SelectedIndex = 1;
            return;
        }
        var current = sender == AddSchedule ? null : SelectedSchedule();
        if (sender == AddSchedule || current != null)
            OpenForm(new ScheduleForm(repositories, current, source));
    }

    private void Repository_Click(object sender, RoutedEventArgs e)
    {
        var current = sender == AddRepository ? null : RepositoryGrid.SelectedItem as RepositoryRow;
        if (sender == AddRepository || current != null)
            OpenForm(new RepositoryForm(current, source));
        else
            Notice.Text = "リポジトリを選択してください。";
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSchedule() is not { } selected)
            return;
        deleting = selected;
        OpenForm(new TextBlock
        {
            Text = $"「{selected.Name}」（{selected.Id}）を削除しますか？ 既存の予約は維持されます。",
            TextWrapping = TextWrapping.Wrap
        });
    }

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSchedule() is { } selected)
            await SaveAsync(ReplaceSchedule(selected with { Enabled = !selected.Enabled }));
    }

    private IReadOnlyList<ScheduleDefinition> ReplaceSchedule(ScheduleDefinition updated)
    {
        var schedules = data.Snapshot.Schedules.Schedules.ToList();
        var index = schedules.FindIndex(s => s.Id == updated.Id);
        if (index < 0)
            schedules.Add(updated);
        else
            schedules[index] = updated;
        return schedules;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (deleting != null)
                await SaveAsync(data.Snapshot.Schedules.Schedules.Where(s => s.Id != deleting.Id).ToArray());
            else if (Form.Content is ScheduleForm schedule)
                await SaveAsync(ReplaceSchedule(schedule.Read()));
            else if (Form.Content is RepositoryForm repository)
                await SaveAsync(data.Snapshot.Schedules.Schedules, repository.Read(repositories));
        }
        catch (FormatException error)
        {
            Notice.Text = error.Message;
        }
    }

    private Task SaveAsync(IReadOnlyList<ScheduleDefinition> schedules,
        IReadOnlyList<RepositorySettings>? settings = null)
    {
        var snapshot = data.Snapshot;
        var edit = new SettingsEdit(snapshot.State.Generation, snapshot.State.Revision, schedules,
            settings ?? snapshot.Settings.Repositories);
        return UpdateAsync(() => source.SaveAsync(edit));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseForm();

    private async void Reload_Click(object sender, RoutedEventArgs e) => await UpdateAsync(source.LoadAsync);

    private async Task UpdateAsync(Func<Task<EditorResponse>> submit)
    {
        if (!Workspace.IsEnabled)
            return;
        Workspace.IsEnabled = false;
        try
        {
            var response = await submit();
            if (response is { Status: OperationStatus.Completed, Data: not null })
            {
                data = response.Data;
                Refresh();
                return;
            }
            if (response.Status == OperationStatus.Conflict)
                Save.IsEnabled = false;
            Notice.Text = response.Status switch
            {
                OperationStatus.Conflict => "別の変更がありました。編集内容を控えてから再読込してください。",
                OperationStatus.Busy => "別の処理が実行中です。しばらく待ってから再試行してください。",
                _ => "設定を更新できません。入力内容と保存先を確認してください。"
            };
        }
        catch (Exception)
        {
            // 生の例外には設定値やパスが含まれ得る。
            Notice.Text = "設定を更新できません。保存先とアクセス権を確認してください。";
        }
        finally
        {
            Workspace.IsEnabled = true;
        }
    }
}
