using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Operations;
using Scheduler.GUI.RepositorySettingsView;

namespace Scheduler.GUI.Schedules;

public partial class ScheduleForm
{
    private readonly IRepositoryCatalog catalog;
    private CancellationTokenSource? lookup;
    private string? suggestedName;

    private void InitializeLookup()
    {
        Workflow.SelectionChanged += (_, _) =>
        {
            if (Workflow.SelectedItem is WorkflowOption option &&
                (string.IsNullOrWhiteSpace(TaskName.Text) || TaskName.Text == suggestedName))
                TaskName.Text = suggestedName = option.Name;
        };
        foreach (var box in new[] { Workflow, Ref })
        {
            box.SelectionChanged += (_, _) => ClearFields();
            box.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => ClearFields()), true);
        }
        Inputs.TextChanged += (_, _) =>
        {
            if (!updatingJson && InputFields.Children.Count != 0)
            {
                InputFields.Children.Clear();
                InputStatus.Text = "JSON を編集中です。再取得すると入力欄に反映されます。";
            }
        };
    }

    internal void CancelLookup()
    {
        lookup?.Cancel();
        lookup = null;
    }

    private void ResetOptions()
    {
        CancelLookup();
        SetBusy(false);
        Workflow.ItemsSource = Ref.ItemsSource = null;
        Workflow.Text = Ref.Text = LookupStatus.Text = "";
        if (TaskName.Text == suggestedName) TaskName.Text = "";
        ClearFields();
    }

    private void SetBusy(bool busy)
    {
        FetchOptions.IsEnabled = FetchInputs.IsEnabled = Workflow.IsEnabled = Ref.IsEnabled =
            Inputs.IsEnabled = InputFields.IsEnabled = !busy;
    }

    private async Task LookupAsync<T>(TextBlock status, Func<CancellationToken, Task<ApiRead<T>>> read,
        Action<T> apply) where T : class
    {
        if (Repository.SelectedItem is not RepositoryRow row || lookup != null) return;
        if (!row.Settings.Repository.Host.Equals(catalog.ApprovedHost, StringComparison.OrdinalIgnoreCase))
        {
            status.Text = "接続先が未設定または対象外です。GAS_GH_PATH と GAS_GITHUB_HOST を確認してください。";
            return;
        }

        using var request = new CancellationTokenSource();
        lookup = request;
        SetBusy(true);
        status.Text = "GitHub から取得しています…";
        try
        {
            var result = await read(request.Token);
            if (request.IsCancellationRequested) return;
            if (result is { Status: ReadStatus.Complete, Data: { } data })
                apply(data);
            else
                status.Text = LookupError(result);
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
                status.Text = error is StoreBusyException ? "他の処理の終了後に再試行してください。" :
                    "取得できませんでした。接続設定と保存先を確認してください。";
        }
        finally
        {
            if (lookup == request)
            {
                lookup = null;
                SetBusy(false);
            }
        }
    }

    private static string LookupError<T>(ApiRead<T> result) where T : class
    {
        var reason = result.Status switch
        {
            ReadStatus.AuthError => "GitHub CLI の認証に失敗しました。ログイン状態を確認してください。",
            ReadStatus.PermissionDenied => "閲覧権限がありません。リポジトリの権限を確認してください。",
            ReadStatus.RateLimited => "レート制限中です。時間をおいて再読込してください。",
            ReadStatus.NotFound => "対象が見つかりません。Workflow、Ref、閲覧権限を確認してください。",
            ReadStatus.Incomplete => "応答や Workflow の定義を読み取れませんでした。内容を確認してください。",
            _ => result.Problem switch
            {
                ReadProblem.Timeout => "取得がタイムアウトしました。接続を確認して再度取得してください。",
                ReadProblem.Network => "通信が中断しました。接続を確認して再度取得してください。",
                ReadProblem.CliUnavailable => "GitHub CLI を実行できません。GAS_GH_PATH と実行権限を確認してください。",
                ReadProblem.NoResponse => "GitHub CLI から HTTP 応答を取得できません。接続とログイン状態を確認してください。",
                _ => "GitHub から取得できませんでした。時間をおいて再度取得してください。"
            }
        };
        return result.HttpStatus > 0 ? $"HTTP {result.HttpStatus}　{reason}" : reason;
    }

    private async void FetchOptions_Click(object sender, RoutedEventArgs e)
    {
        if (Repository.SelectedItem is not RepositoryRow row) return;
        await LookupAsync(LookupStatus, token => catalog.GetScheduleOptionsAsync(row.Settings.Repository, token), data =>
        {
            var file = Workflow.Text;
            var reference = Ref.Text;
            Workflow.ItemsSource = data.Workflows;
            Ref.ItemsSource = data.References;
            Workflow.Text = file;
            if (file.Length == 0 && data.Workflows.Count == 1)
                Workflow.SelectedIndex = 0;
            Ref.Text = reference.Length == 0 ? data.DefaultBranch : reference;
            LookupStatus.Text = $"有効な Workflow {data.Workflows.Count} 件　ブランチ・タグ {data.References.Count} 件" +
                $"　既定ブランチ {data.DefaultBranch}";
        });
    }

    private async void FetchInputs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var target = ReadTarget();
            var values = ReadInputs();
            await LookupAsync(InputStatus, token => catalog.GetDispatchFormAsync(target, token),
                data => ShowFields(target, data, values));
        }
        catch (FormatException error)
        {
            InputStatus.Text = error.Message;
        }
    }
}
