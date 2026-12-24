using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Kanban.Read;

namespace Kanban.GUI;

public partial class MainWindow : Window
{
    private readonly Demo? demo;
    private readonly LiveBoard? board;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private string Repository => board?.Repository ?? demo!.Repository;
    private readonly Lane[] lanes =
    [
        new("unstarted", "未着手", "#69788D"),
        new("queued", "実行待ち", "#8952BA"),
        new("working", "作業中", "#2868CB"),
        new("review", "要確認", "#C16A13"),
        new("done", "完了", "#07836E")
    ];
    private readonly Action<Uri> open;
    private string? warning;
    public static readonly DependencyProperty IsStaleProperty = DependencyProperty.Register(
        nameof(IsStale), typeof(bool), typeof(MainWindow));
    public bool IsStale
    {
        get => (bool)GetValue(IsStaleProperty);
        private set => SetValue(IsStaleProperty, value);
    }
    private string lastSuccess = "未取得";
    private IssueCard? selected;
    private IReadOnlyList<IssueCard> allCards = [];
    private bool loadingFilters;

    public MainWindow() : this((LiveBoard?)null) { }

    internal MainWindow(LiveBoard? board) : this(uri =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }), board) { }

    internal MainWindow(Action<Uri> open, LiveBoard? board = null)
    {
        InitializeComponent();
        this.open = open;
        this.board = board;
        if (board == null) demo = Demo.Load();
        RepositoryName.Text = Repository;
        OrderMode.Checked += (_, _) => ChangeView(true);
        KanbanMode.Checked += (_, _) => ChangeView(false);
        Graph.Selected += SelectCard;
        foreach (var lane in lanes)
        {
            Columns.Children.Add(lane);
            lane.Cards.SelectionChanged += CardSelected;
        }
        if (board == null)
        {
            Scenario.SelectedIndex = 0;
            lanes[0].Cards.SelectedIndex = 0;
            return;
        }
        Scenario.Visibility = Visibility.Collapsed;
        IssueLink.Visibility = RequestLink.Visibility = Visibility.Visible;
        Hint.Text = "Actions の書き込み権限は送信時に確認されます。最終判定はワーカーが行います。";
        Connection.Text = "認証確認中";
        board.Changed += RenderLive;
        Closing += (_, e) => { if (board.Editing != null) e.Cancel = true; };
        Loaded += async (_, _) => await board.RefreshAsync(lifetime.Token);
        timer.Tick += async (_, _) => await board.RefreshAsync(lifetime.Token);
        Closed += (_, _) =>
        {
            timer.Stop();
            board.Changed -= RenderLive;
            lifetime.Cancel();
        };
    }

    private void ScenarioChanged(object sender, SelectionChangedEventArgs e) => LoadPreview();
    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (board == null) LoadPreview();
        else if (!board.Busy) await board.RefreshAsync(lifetime.Token);
    }

    private async void RequestClicked(object sender, RoutedEventArgs e)
    {
        if (board != null && Request.IsEnabled && selected is { CanRequest: true } card)
            await board.RequestAsync(card.Number, lifetime.Token);
    }

    private async void EditLabelsClicked(object sender, RoutedEventArgs e)
    {
        if (board == null || sender is not Button { IsEnabled: true } || selected is not { } card) return;
        var manage = sender == ManageLabels;
        await board.EditLabelsAsync(card.Number, async (editor, number, login) =>
        {
            var session = await editor.OpenAsync(number, login, lifetime.Token);
            var dialog = new LabelDialog(session, manage) { Owner = this };
            if (dialog.ShowDialog() != true) return null;
            var change = dialog.Confirmed!;
            var result = await change.ApplyAsync(editor, session, lifetime.Token);
            if (!result.Success)
            {
                var actual = "未確認。再送せず、GitHub で照合してください。";
                try
                {
                    var fresh = await editor.OpenAsync(number, login, lifetime.Token);
                    if (fresh.RepositoryId == session.RepositoryId && fresh.IssueId == session.IssueId)
                        actual = change.DescribeActual(fresh);
                }
                catch (Exception) { /* 読み取りも失敗した場合、反映を断定しない。 */ }
                LabelDialog.ShowFailure(this, session, change, result.Message, actual);
            }
            return result;
        }, lifetime.Token);
    }

    private void RenderLive()
    {
        if (board == null) return;
        timer.Stop();
        Refresh.IsEnabled = !board.Busy;
        warning = board.Editing is int target ? $"#{target} のラベルを確認・編集中です。" :
            board.Sending is int n ? $"#{n} の条件を確認・送信中です。" :
            board.Busy ? "更新中です。" : board.Error;
        IsStale = warning != null;
        Connection.Text = board.Error != null ? "要確認" : board.Login ?? "認証確認中";
        if (!board.Busy)
        {
            ShowCards(board.Cards);
            timer.Start();
        }
        else
        {
            ShowDetails(selected);
            RefreshGraph();
        }
        var count = board.CheckedAt == null ? "一覧未取得" : $"全 {board.Cards.Count} 件";
        Summary.Text = $"{count}　·　最終取得　{lastSuccess}　{warning ?? board.Notice}";
    }

    private void LoadPreview()
    {
        if (demo == null) return;
        var scenario = ((ComboBoxItem)Scenario.SelectedItem).Tag as string;
        warning = scenario switch
        {
            "loading" => "読み込み中です。",
            "error" => "取得に失敗しました。再読み込みしてください。",
            _ => null
        };
        IsStale = warning != null;
        if (warning != null)
        {
            Summary.Text = $"{warning}　最終取得　{lastSuccess}";
            ShowDetails(selected);
            RefreshGraph();
            return;
        }

        IssueCard[] cards = scenario switch
        {
            "empty" => [],
            "many" => demo.Many(),
            "graph" => Demo.Branching(),
            "sending" => [demo.Cards.First(c => c.CanRequest && c.Column == "unstarted") with
                { Column = "queued", Detail = "sending", Run = "sending", CanRequest = false, Reason = "active" }],
            _ => demo.Cards
        };
        ShowCards(cards);
    }

    internal void ShowCards(IReadOnlyList<IssueCard> cards)
    {
        lastSuccess = (board == null ? DateTimeOffset.Now : board.CheckedAt?.ToLocalTime())
            ?.ToString("yyyy/MM/dd HH:mm:ss") ?? "未取得";
        var count = cards.Count == 0 ? "Issue はありません" : $"全 {cards.Count} 件";
        Summary.Text = $"{count}　·　最終取得　{lastSuccess}";
        allCards = cards;
        var id = LabelFilter.SelectedValue;
        loadingFilters = true;
        LabelFilter.ItemsSource = cards.SelectMany(c => c.Labels).DistinctBy(l => l.Id)
            .OrderBy(l => l.Name).Prepend(new BoardLabel(0, "すべてのラベル", "")).ToArray();
        LabelFilter.SelectedValue = id;
        if (LabelFilter.SelectedIndex == -1) LabelFilter.SelectedIndex = 0;
        loadingFilters = false;
        FilterCards();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loadingFilters) FilterCards();
    }

    private void ClearFilter(object sender, RoutedEventArgs e) => LabelFilter.SelectedIndex = 0;

    private void FilterCards()
    {
        var filter = LabelFilter.SelectedValue is long id ? id : 0;
        var cards = filter == 0 ? allCards : allCards.Where(c => c.Labels.Any(l => l.Id == filter)).ToArray();
        FilterCount.Text = filter == 0 ? "" : $"{cards.Count} 件";
        var current = cards.FirstOrDefault(c => c.Number == selected?.Number);
        foreach (var lane in lanes)
        {
            // Replace even value-equal records with the latest snapshot.
            lane.Cards.SelectedIndex = -1;
            lane.Cards.ItemsSource = cards.Where(c => c.Column == lane.Column).ToArray();
        }

        if (current == null || (OrderMode.IsChecked == true && current.Issue != "open"))
            ShowDetails(null);
        else SelectCard(current);
        RefreshGraph();
    }

    private void ChangeView(bool graph)
    {
        if (graph) LabelFilter.SelectedIndex = 0;
        FilterBar.Visibility = graph ? Visibility.Collapsed : Visibility.Visible;
        KanbanView.Visibility = graph ? Visibility.Collapsed : Visibility.Visible;
        Graph.Visibility = graph ? Visibility.Visible : Visibility.Collapsed;
        if (graph && selected is { Issue: not "open" } card)
            lanes.Single(l => l.Column == card.Column).Cards.SelectedIndex = -1;
        RefreshGraph();
        if (!graph && selected != null) SelectCard(selected);
    }

    private void RefreshGraph()
    {
        if (OrderMode.IsChecked == true)
            Graph.Render(allCards, selected?.Number, IsStale);
    }

    private void SelectCard(IssueCard current)
    {
        var list = lanes.Single(l => l.Column == current.Column).Cards;
        list.SelectedItem = current;
        if (KanbanMode.IsChecked == true) list.ScrollIntoView(current);
    }

    private void CardSelected(object sender, SelectionChangedEventArgs e)
    {
        if (((ListBox)sender).SelectedItem is not IssueCard card)
        {
            if (lanes.All(l => l.Cards.SelectedItem == null))
                ShowDetails(null);
            return;
        }
        foreach (var lane in lanes)
            if (lane.Cards != sender)
                lane.Cards.SelectedIndex = -1;
        if (selected?.Number != card.Number)
            DetailScroll.ScrollToTop();
        ShowDetails(card);
    }

    private void ShowDetails(IssueCard? card)
    {
        selected = card;
        EditLabels.IsEnabled = ManageLabels.IsEnabled = board is { Busy: false, Error: null }
            && card is { Connected: true, Issue: "open" or "closed" };
        Request.IsEnabled = board is { Busy: false, Error: null } && card is { CanRequest: true };
        Details.DataContext = card;
        Details.Visibility = card == null ? Visibility.Collapsed : Visibility.Visible;
        Placeholder.Visibility = card == null ? Visibility.Visible : Visibility.Collapsed;
        if (card == null) return;
        DetailNumber.Text = $"Issue #{card.Number}";
        Eligibility.Text = warning ?? card.Eligibility;
        Automatic.Text = warning == null ? card.AutomaticSelection : "未確認";
        Explanation.Text = warning == null ? card.Explanation : "依頼不可。最後に取得できた情報を表示しています。";
        LinkError.Text = "";
        foreach (Button button in Links.Children)
        {
            var kind = (string)button.Tag;
            var label = kind switch { "run" => "実行ログ", "question" => "質問", "result" => "結果",
                "issue" => "Issue", "request" => "指定実行", _ => "PR" };
            var destination = card.Destination(Repository, kind);
            button.IsEnabled = destination != null;
            var missing = !card.Complete || card.Links.ContainsKey(kind) ? "未確認" : "なし";
            button.Content = destination == null ? $"{label} {missing}" : $"{label} ↗";
            button.ToolTip = destination?.AbsoluteUri ?? "確認できたリンクがありません。";
        }
    }

    private void LinkClicked(object sender, RoutedEventArgs e)
    {
        if (selected?.Destination(Repository, (string)((Button)sender).Tag) is not { } uri) return;
        try
        {
            open(uri);
            LinkError.Text = "";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LinkError.Text = "ブラウザーを開けません。既定のアプリを確認してください。";
        }
    }
}
