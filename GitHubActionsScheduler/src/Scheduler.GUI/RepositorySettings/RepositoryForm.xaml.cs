using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Monitoring;
using Scheduler.GUI.Operations;

namespace Scheduler.GUI.RepositorySettingsView;

public partial class RepositoryForm : UserControl
{
    private readonly RepositoryRow? current;
    private readonly IRepositoryCatalog catalog;
    private CancellationTokenSource? lookup;
    private const string Hint = "「一覧を取得」で候補を選択できます。リポジトリ名の直接入力も可能です。";

    internal RepositoryForm(RepositoryRow? row, IRepositoryCatalog catalog)
    {
        InitializeComponent();
        current = row;
        this.catalog = catalog;
        Host.Text = row?.Settings.Repository.Host ?? catalog.ApprovedHost ?? "github.com";
        if (row != null)
        {
            var parts = row.Settings.Repository.Repository.Split('/');
            Owner.Text = parts[0];
            Repository.Text = parts[1];
            Host.IsReadOnly = Owner.IsReadOnly = Repository.IsReadOnly = true;
            FetchRepositories.Visibility = LookupStatus.Visibility = Visibility.Collapsed;
        }
        else
        {
            Host.TextChanged += ResetLookup;
            Owner.TextChanged += ResetLookup;
            LookupStatus.Text = Hint;
        }
        Limit.Text = row?.Settings.MaxConcurrentJobs.ToString(CultureInfo.InvariantCulture) ?? "1";
        IncludeQueued.IsChecked = row?.Settings.CountQueuedJobs ?? true;
        Affected.Text = row?.Affected ?? "なし";
        Limit.TextChanged += (_, _) => UpdatePreview();
        IncludeQueued.Checked += (_, _) => UpdatePreview();
        IncludeQueued.Unchecked += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    internal void CancelLookup()
    {
        lookup?.Cancel();
        lookup = null;
    }

    private void ResetLookup(object sender, TextChangedEventArgs e)
    {
        CancelLookup();
        Repository.ItemsSource = null;
        Repository.Text = "";
        Repository.IsEnabled = FetchRepositories.IsEnabled = true;
        LookupStatus.Text = Hint;
    }

    private static bool ValidOwner(string owner) =>
        Regex.IsMatch(owner, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?\z");

    private async void FetchRepositories_Click(object sender, RoutedEventArgs e)
    {
        var host = Host.Text.Trim().ToLowerInvariant();
        var owner = Owner.Text.Trim();
        if (!ValidOwner(owner))
        {
            LookupStatus.Text = "オーナーにユーザー名または組織名を入力してください。";
            return;
        }
        if (catalog.ApprovedHost is not { } approved)
        {
            LookupStatus.Text = "GAS_GH_PATH と GAS_GITHUB_HOST を設定して再起動するか、リポジトリ名を入力してください。";
            return;
        }
        if (!host.Equals(approved, StringComparison.OrdinalIgnoreCase))
        {
            LookupStatus.Text = $"一覧を取得できるホストは {approved} です。GAS_GITHUB_HOST を確認してください。";
            return;
        }

        using var request = new CancellationTokenSource();
        lookup = request;
        FetchRepositories.IsEnabled = Repository.IsEnabled = false;
        Repository.ItemsSource = null;
        LookupStatus.Text = "リポジトリ一覧を取得しています…";
        try
        {
            var result = await catalog.ListRepositoriesAsync(host, owner, request.Token);
            if (request.IsCancellationRequested) return;
            if (result is { Status: ReadStatus.Complete, Data: { } names })
            {
                Repository.ItemsSource = names;
                LookupStatus.Text = names.Count == 0
                    ? "表示できるリポジトリがありません。オーナーと閲覧権限を確認してください。"
                    : $"{names.Count} 件取得しました。リポジトリを選択してください。";
            }
            else
                LookupStatus.Text = $"一覧を取得できませんでした（{MonitorText.Read(result.Status)}）。" +
                    (result.Status == ReadStatus.RateLimited ? "時間をおいて再読込してください。" : "直接入力も可能です。");
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
                LookupStatus.Text = error is StoreBusyException
                    ? "別の処理が実行中です。しばらく待ってから再試行してください。"
                    : "一覧を取得できませんでした。接続設定と保存先を確認してください。";
        }
        finally
        {
            if (lookup == request)
            {
                lookup = null;
                FetchRepositories.IsEnabled = Repository.IsEnabled = true;
            }
        }
    }

    private bool ValidLimit(out int limit) =>
        int.TryParse(Limit.Text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit > 0;

    private void UpdatePreview()
    {
        if (!ValidLimit(out int limit))
            Preview.Text = "上限は1以上の整数を指定してください。";
        else if (current?.Slots == null)
            Preview.Text = "使用枠・予約・空きは未取得です。";
        else
        {
            var (used, available) = current.Usage(limit, IncludeQueued.IsChecked == true);
            Preview.Text = $"実行中 {current.Running}   待機 {current.Queued}   予約 {current.Reserved}   使用 {used}   空き {available}";
        }
    }

    internal RepositorySettings[] Read(RepositoryRow[] rows)
    {
        var owner = Owner.Text.Trim();
        var name = Repository.Text.Trim();
        // 従来の owner/repo の貼り付けにも対応する。
        if (owner.Length == 0 && name.Split('/') is [var pastedOwner, var pastedName])
            (owner, name) = (pastedOwner, pastedName);
        var key = RepositoryRow.Normalize(new(Host.Text, $"{owner}/{name}"));
        if (key.Host.Length > 253 || key.Host.Split('.').Any(label =>
                !Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")))
            throw new FormatException("ホストには URL やパスを含めずホスト名を指定してください。");
        if (!ValidOwner(owner))
            throw new FormatException("オーナーにユーザー名または組織名を入力してください。");
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_.-]+\z") || key.Repository.EndsWith(".git") || name is "." or "..")
            throw new FormatException("リポジトリ名を選択または入力してください。");
        if (!ValidLimit(out int limit))
            throw new FormatException("上限は1以上の整数を指定してください。");
        var settings = rows.Select(r => r.Settings).ToList();
        var updated = new RepositorySettings(key, limit, IncludeQueued.IsChecked == true);
        if (current != null)
            settings[Array.IndexOf(rows, current)] = updated with { Repository = current.Settings.Repository };
        else if (settings.Any(s => RepositoryRow.Normalize(s.Repository) == key))
            throw new FormatException("登録済みのリポジトリです。既存の共通設定を編集してください。");
        else
            settings.Add(updated);
        return settings.ToArray();
    }
}
