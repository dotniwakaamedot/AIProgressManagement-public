using System.Windows;
using System.Windows.Controls;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Operations;
using static Scheduler.GUI.Monitoring.MonitorText;

namespace Scheduler.GUI.Monitoring;

public partial class MonitoringView : UserControl
{
    private const string LinkEvidence = "GitHub の実行記録で対象と Run ID の一致を確認";
    private const string RejectionEvidence = "GitHub の監査記録で未受理を確認";

    private readonly MonitorServices services;
    private readonly TimeProvider clock;
    private WindowsTaskReport? taskReport;
    private IReadOnlyList<MonitorTask> schedules = [];
    private ReservationReview[] reviews = [];
    private bool busy;
    private bool loadedSnapshot;

    private MonitorTask? SelectedSchedule => Schedules.SelectedIndex < 0 ? null : schedules[Schedules.SelectedIndex];
    private ReservationReview? Review => Reviews.SelectedIndex < 0 ? null : reviews[Reviews.SelectedIndex];

    public MonitoringView(MonitorServices services, TimeProvider? clock = null)
    {
        this.services = services;
        this.clock = clock ?? TimeProvider.System;
        InitializeComponent();
        Link.Content = LinkEvidence;
        NotAccepted.Content = RejectionEvidence;
        Day.SelectedDate = this.clock.GetUtcNow().UtcDateTime.Date;
        UpdateActions();
        Loaded += async (_, _) => await ReloadAsync();
    }

    // 連打と非同期操作中の選択変更を防ぐ。例外の生メッセージは画面に出さない。
    private async Task RunAsync(Func<Task<string>> action)
    {
        if (busy) return;
        busy = true;
        Pages.IsEnabled = Refresh.IsEnabled = false;
        Notice.Text = "処理中…";
        try
        {
            Notice.Text = await action();
        }
        catch (StoreBusyException)
        {
            Notice.Text = Status(OperationStatus.Busy);
        }
        catch (Scheduler.Core.Storage.StoreConflictException)
        {
            Notice.Text = Status(OperationStatus.Conflict);
        }
        catch (UnauthorizedAccessException)
        {
            Notice.Text = "アクセス権がありません。実行ユーザーと保存先の権限を確認してください。";
        }
        catch (Exception)
        {
            Notice.Text = "操作結果を確認できません。再操作の前に状態と履歴を確認してください。";
        }
        finally
        {
            busy = false;
            Pages.IsEnabled = Refresh.IsEnabled = true;
            UpdateActions();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    public Task ReloadAsync() => RunAsync(async () =>
    {
        Schedules.ItemsSource = null;
        Reviews.ItemsSource = null;
        History.ItemsSource = null;
        taskReport = null;
        loadedSnapshot = false;
        ConfirmRemoval.IsChecked = false;
        TaskInfo.Text = EnvironmentInfo.Text = "";
        // データの破損・ロック時にも停止、解除できるようにする。
        await QueryTaskAsync();
        var snapshot = await services.LoadSnapshot(CancellationToken.None);
        loadedSnapshot = true;
        var definition = services.TaskDefinition;
        EnvironmentInfo.Text =
            $"gh　{Label(snapshot.GitHubCliPath)}\nDispatcher　{Label(definition.ExecutablePath)}\n" +
            $"データ　{Label(snapshot.DataDirectory)}\n履歴ログ　{Label(snapshot.HistoryDirectory)}\n" +
            $"前回開始　{Utc(snapshot.LastStartedAtUtc)}　正常終了　{Utc(snapshot.LastSucceededAtUtc)}\n" +
            $"タスク　{Label(definition.Name)}　登録ユーザー　{Label(definition.User)}";
        schedules = snapshot.Schedules;
        Schedules.ItemsSource = schedules.Select(s => new
        {
            Title = $"{Label(s.Name)}（{Label(s.Id)}）{(s.Enabled ? "" : " 無効")}"
        }).ToArray();
        Schedules.SelectedIndex = schedules.Count > 0 ? 0 : -1;
        if (services.Dispatcher is null)
            return "GitHub 接続設定が無効です。GAS_GH_PATH と GAS_GITHUB_HOST を設定し、再起動してください。";
        return schedules.Count == 0 ? "スケジュールがありません。" : "実行環境を更新しました。";
    });

    private void UpdateActions(object? sender = null, RoutedEventArgs? e = null)
    {
        if (!IsInitialized) return;
        var configured = loadedSnapshot && services.Dispatcher != null;
        Diagnose.IsEnabled = configured && SelectedSchedule != null;
        ConfirmManual.IsEnabled = configured && SelectedSchedule?.Enabled == true;
        Inspect.IsEnabled = loadedSnapshot && services.Reservations != null;
        Execute.IsEnabled = ConfirmManual.IsEnabled && ConfirmManual.IsChecked == true;

        // 実行ファイル移動後も、所有確認された同一定義だけは停止・解除できる。
        var registered = taskReport is { Status: WindowsTaskStatus.Succeeded or WindowsTaskStatus.InvalidPath,
            Enabled: not null, Definition: { } definition } && definition == services.TaskDefinition;
        Register.IsEnabled = configured && taskReport?.Status == WindowsTaskStatus.Missing;
        Enable.IsEnabled = configured && registered && taskReport is { Status: WindowsTaskStatus.Succeeded, Enabled: false };
        Disable.IsEnabled = registered && taskReport!.Enabled == true;
        ConfirmRemoval.IsEnabled = registered;
        Unregister.IsEnabled = registered && ConfirmRemoval.IsChecked == true;

        var verifiable = Review is { Reservation.RunId: null, Candidates: { Status: ReadStatus.Complete, Data: not null } };
        Link.IsEnabled = verifiable && Candidates.SelectedItem is Candidate;
        NotAccepted.IsEnabled = verifiable && Review!.Reservation.Status != ReservationStatus.Dispatched;
        Resolve.IsEnabled = (Link.IsEnabled && Link.IsChecked == true)
                            || (NotAccepted.IsEnabled && NotAccepted.IsChecked == true);
    }

    private void ScheduleChanged(object sender, SelectionChangedEventArgs e)
    {
        ConfirmManual.IsChecked = false;
        Diagnosis.Text = "接続未確認";
        SelectedTarget.Text = SelectedSchedule is { } task ? Target(task.Target) : "";
        UpdateActions();
    }

    private async void Diagnose_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSchedule is not { } task) return;
        await RunAsync(async () =>
        {
            Diagnosis.Text = "接続未確認";
            Diagnosis.Text = MonitorText.Diagnosis(await services.Diagnose(task.Id, CancellationToken.None));
            return "診断が終了しました。";
        });
    }

    private async void Execute_Click(object sender, RoutedEventArgs e)
    {
        if (!Execute.IsEnabled || SelectedSchedule is not { Enabled: true } task || services.Dispatcher is null) return;
        ConfirmManual.IsChecked = false;
        await RunAsync(async () =>
        {
            var request = new ManualRequest(task.Id, Guid.NewGuid());
            var report = await services.Dispatcher.ExecuteAsync(request, CancellationToken.None);
            if (report.Status != OperationStatus.Completed) return Status(report.Status);
            var matches = report.Decisions.Where(d => d.RequestId == request.RequestId
                && d.TaskId == request.TaskId && d.Trigger == Scheduler.Core.Contracts.Trigger.Manual);
            return matches.Take(2).ToArray() is [var d]
                ? $"{Label(task.Name)}　{Decision(d.Result)}（{Reason(d.Reason)}）　Run ID {d.RunId?.ToString() ?? "—"}　手動要求 ID {request.RequestId}"
                : "今回の判定結果を特定できません。履歴を確認してください。";
        });
    }

    private void DayChanged(object sender, SelectionChangedEventArgs e) => History.ItemsSource = null;

    private async void ReadHistory_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        History.ItemsSource = null;
        if (Day.SelectedDate is not { } date) return "判定日を指定してください。";
        var rows = new List<object>();
        await foreach (var entry in services.History.ReadAsync(DateOnly.FromDateTime(date), CancellationToken.None))
            rows.Add(HistoryRow(entry));
        History.ItemsSource = rows;
        return $"履歴 {rows.Count} 件";
    });

    private async Task QueryTaskAsync()
    {
        taskReport = await services.Tasks.QueryAsync(services.TaskDefinition.Name, CancellationToken.None);
        TaskInfo.Text = TaskReport(taskReport);
    }

    private async void Task_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true }) return;
        await RunAsync(async () =>
        {
            ConfirmRemoval.IsChecked = false;
            taskReport = null;
            TaskInfo.Text = "操作後の状態は未確認です。";
            var definition = services.TaskDefinition;
            var result = sender == Register
                ? await services.Tasks.RegisterAsync(definition, CancellationToken.None)
                : sender == Unregister
                    ? await services.Tasks.UnregisterAsync(definition.Name, CancellationToken.None)
                    : await services.Tasks.SetEnabledAsync(definition.Name, sender == Enable, CancellationToken.None);
            await QueryTaskAsync();
            return result.Status == WindowsTaskStatus.Succeeded ? "Windows タスクを更新しました。" : TaskReport(result);
        });
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        Reviews.ItemsSource = null;
        if (services.Reservations is null) return "GitHub 接続設定を確認してください。";
        IReadOnlyList<ReservationReview> results;
        try
        {
            results = await services.Reservations.InspectAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            return "予約を照合できません。他の処理との競合や保存状態を確認し、再読み込みしてください。";
        }
        var now = clock.GetUtcNow();
        reviews = results.Where(r => r.Reservation.ExpiresAtUtc <= now).ToArray();
        Reviews.ItemsSource = reviews.Select(r => new
        {
            Title = $"{Label(r.Reservation.TaskId)}　予約 {Utc(r.Reservation.ReservedAtUtc)}　判定 {r.Reservation.DecisionId}"
        }).ToArray();
        Reviews.SelectedIndex = reviews.Length > 0 ? 0 : -1;
        return $"期限超過の予約 {reviews.Length} 件";
    });

    private sealed record Candidate(long Id, string Title);

    private void ReviewChanged(object sender, SelectionChangedEventArgs e)
    {
        Candidates.ItemsSource = null;
        Link.IsChecked = NotAccepted.IsChecked = false;
        ReviewInfo.Text = "";
        if (Review is { Reservation: var reservation, Candidates: var runs })
        {
            var elapsed = clock.GetUtcNow() - reservation.ReservedAtUtc;
            var count = runs is { Status: ReadStatus.Complete, Data: not null }
                ? $"{runs.Data.Count} 件" : $"{Read(runs.Status)}（解決不可）";
            ReviewInfo.Text = $"{Target(reservation.Target)}\n予定 {Utc(reservation.ScheduledAtUtc)}　" +
                              $"経過 {elapsed.TotalMinutes:N0} 分　期限 {Utc(reservation.ExpiresAtUtc)}\n" +
                              $"既知の Run ID {reservation.RunId?.ToString() ?? "—"}　候補 {count}";
            Candidates.ItemsSource = runs.Data?.Where(r => r.Id > 0).Select(r => new Candidate(r.Id,
                $"Run {r.Id}　作成 {Utc(r.CreatedAtUtc)}　{Label(r.Workflow)} @ {Label(r.Ref)}　{RunStatus(r.Status)}")).ToArray();
        }
        UpdateActions();
    }

    private void CandidateChanged(object sender, SelectionChangedEventArgs e)
    {
        Link.IsChecked = NotAccepted.IsChecked = false;
        UpdateActions();
    }

    private async void Resolve_Click(object sender, RoutedEventArgs e)
    {
        if (!Resolve.IsEnabled || Review is not { } review || services.Reservations is null) return;
        var id = review.Reservation.DecisionId;
        var now = clock.GetUtcNow();
        ReservationResolution resolution;
        if (Link.IsChecked == true && Link.IsEnabled && Candidates.SelectedItem is Candidate candidate)
            resolution = new(id, ResolutionKind.LinkRun, LinkEvidence, now, candidate.Id);
        else if (NotAccepted.IsChecked == true && NotAccepted.IsEnabled)
            resolution = new(id, ResolutionKind.ConfirmNotAccepted, RejectionEvidence, now);
        else
            return;
        Reviews.ItemsSource = null; // 競合や応答喪失でも古い照合結果を再利用しない。
        await RunAsync(async () => Status(await services.Reservations.ResolveAsync(resolution, CancellationToken.None)));
    }
}
