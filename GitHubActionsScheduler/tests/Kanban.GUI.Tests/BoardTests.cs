using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kanban.GUI.Tests;

[STATestClass, DoNotParallelize]
public class BoardTests
{
    private readonly List<Uri> opened = [];
    private MainWindow window = null!;

    [TestInitialize]
    public void Open()
    {
        window = new MainWindow(opened.Add)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000
        };
        window.Show();
        Layout();
    }

    [TestCleanup]
    public void Close() => window.Close();

    private void Layout()
    {
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private Lane[] Lanes => window.Columns.Children.Cast<Lane>().ToArray();
    private ListBox List(string id) => Lanes.Single(c => c.Column == id).Cards;
    private IssueCard Current => (IssueCard)window.Details.DataContext;

    private void Scenario(string name)
    {
        window.Scenario.SelectedItem = window.Scenario.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == name);
        Layout();
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T item) yield return item;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    [TestMethod]
    public void OrderGraphShowsUnresolvedEdgesAndSupportsZoomOnNarrowScreens()
    {
        window.Width = 860;
        window.Height = 560;
        window.OrderMode.IsChecked = true;
        var cards = Demo.Branching();
        window.ShowCards([
            .. cards, cards[1] with { Number = 26, BlockedBy = [21, 24] },
            cards[1] with { Number = 27, BlockedBy = [27] }
        ]);
        Layout();
        var graph = window.Graph;
        Assert.IsTrue(Descendants<TextBlock>(graph).Any(t => t.Text.StartsWith("順序未定")));
        Assert.AreEqual(7, graph.Surface.Children.OfType<System.Windows.Shapes.Path>().Count());
        var width = graph.Viewport.ExtentWidth;
        Assert.IsTrue(width > graph.Viewport.ViewportWidth);
        Descendants<Button>(graph).Single(b => b.Content as string == "−")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        Assert.IsTrue(graph.Viewport.ExtentWidth < width);
        graph.Zoom.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        Assert.AreEqual(width, graph.Viewport.ExtentWidth);
        window.ShowCards([cards[1]]);
        Layout();
        var unresolved = graph.Surface.Children.OfType<RadioButton>().Single();
        Assert.IsTrue(Canvas.GetLeft(unresolved) + unresolved.ActualWidth <= graph.Surface.Width);
        Scenario("many");
        Assert.IsTrue(graph.Viewport.ScrollableHeight > 0);
        graph.Surface.Children.OfType<RadioButton>().Last().IsChecked = true;
        Assert.IsNotNull(Current);
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void GraphSelectionAndRefreshFollowTheSameIssueWithoutSending()
    {
        Scenario("graph");
        window.OrderMode.IsChecked = true;
        Layout();
        var graph = window.Graph;
        RadioButton[] Nodes() => graph.Surface.Children.OfType<RadioButton>().ToArray();
        var arrows = graph.Surface.Children.OfType<System.Windows.Shapes.Path>().ToArray();
        Assert.AreEqual(5, Nodes().Length);
        Assert.AreEqual(4, arrows.Length);
        Nodes().Single(b => ((PlanNode)b.DataContext).Card.Number == 21).IsChecked = true;
        Layout();
        Assert.AreEqual(21, Current.Number);
        Assert.AreEqual(2, arrows.Count(a => a.StrokeThickness == 3));
        Assert.IsFalse(window.Request.IsEnabled);
        var before = Current;
        window.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        Assert.AreNotSame(before, Current);
        Assert.AreSame(Current, ((PlanNode)Nodes().Single(b => b.IsChecked == true).DataContext).Card);
        Scenario("error");
        Assert.AreEqual(0, Nodes().Length);
        StringAssert.Contains(graph.Message.Text, "最新");
        Scenario("graph");
        window.KanbanMode.IsChecked = true;
        Layout();
        Assert.AreEqual(21, Current.Number);
        Assert.AreSame(Current, List("unstarted").SelectedItem);
        Scenario("default");
        List("done").SelectedIndex = 0;
        window.OrderMode.IsChecked = true;
        Assert.IsNull(window.Details.DataContext);
        Assert.IsTrue(Nodes().All(b => ((PlanNode)b.DataContext).Card.Issue == "open"));
        Scenario("empty");
        Assert.AreEqual(0, Nodes().Length);
        StringAssert.Contains(graph.Message.Text, "ありません");
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void SharedExamplesShowFiveLanesAndDetailsWithoutEnablingRequests()
    {
        Assert.AreEqual("demo/tasks", window.RepositoryName.Text);
        CollectionAssert.AreEqual(new[] { "未着手", "実行待ち", "作業中", "要確認", "完了" },
            Lanes.Select(l => l.Heading.Text).ToArray());
        Assert.AreEqual(Demo.Load().Cards.Length, Lanes.Sum(l => l.Cards.Items.Count));
        foreach (var lane in Lanes)
        {
            foreach (IssueCard card in lane.Cards.Items)
            {
                lane.Cards.SelectedItem = card;
                lane.Cards.ScrollIntoView(card);
                Layout();
                Assert.AreEqual(card.Column, lane.Column);
                Assert.AreEqual(1, Lanes.Count(l => l.Cards.SelectedItem != null));
                Assert.AreSame(card, Current);
                Assert.IsFalse(window.Request.IsEnabled);
                Assert.AreEqual(card.Eligibility, window.Eligibility.Text);
                Assert.AreEqual(card.Explanation, window.Explanation.Text);
                Assert.AreNotEqual("状態不明", card.StatusLabel);
                Assert.AreNotEqual("条件を確認できません。", card.Explanation);
                var text = Descendants<TextBlock>(window.Details).Select(t => t.Text).ToArray();
                foreach (var label in new[] { card.Title, card.Body, card.Dependencies, card.IssueLabel,
                    card.RunLabel, card.ResultLabel, card.PrLabel })
                    CollectionAssert.Contains(text, label);
                var tile = lane.Cards.ItemContainerGenerator.ContainerFromItem(card);
                Assert.IsNotNull(tile);
                var labels = Descendants<TextBlock>(tile).Select(t => t.Text).ToArray();
                foreach (var label in new[] { card.NumberLabel, card.Title, card.PriorityLabel, card.StatusLabel })
                    CollectionAssert.Contains(labels, label);
            }
        }
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    [DataRow("unstarted", "parent", "parent", "親 Issue", "子 Issue")]
    [DataRow("unstarted", "permission", "permission", "実行条件を要確認", "書き込み権限")]
    [DataRow("review", "answered", "permission", "回答済み", "書き込み権限")]
    [DataRow("review", "branch_exists", "branch_exists", "作業ブランチあり", "codex/issue-41")]
    [DataRow("review", "oversized", "oversized", "コメント量超過", "処理上限")]
    [DataRow("review", "closed_pr", "pr_exists", "PR 未統合でクローズ", "未マージ")]
    [DataRow("review", "rerun", "rerun", "再実行を要確認", "試行ごとの結果")]
    [DataRow("review", "unrecognized", "unrecognized", "状態不明", "条件を確認できません")]
    public void ReaderStatusShowsWhyRequestsAreUnavailable(
        string column, string detail, string reason, string label, string explanation)
    {
        var card = Current with
        {
            Column = column, Detail = detail, Reason = reason, CanRequest = false,
            Pr = detail == "closed_pr" ? "closed" : "none",
            Run = detail == "rerun" ? "rerun" : "none"
        };
        window.ShowCards([card]);
        Layout();
        Assert.AreSame(card, Current);
        var tile = List(column).ItemContainerGenerator.ContainerFromItem(card);
        Assert.IsNotNull(tile);
        CollectionAssert.Contains(Descendants<TextBlock>(tile).Select(t => t.Text).ToArray(), label);
        Assert.AreEqual("依頼不可", window.Eligibility.Text);
        StringAssert.Contains(window.Explanation.Text, explanation);
        if (reason == "permission")
        {
            StringAssert.Contains(window.Explanation.Text, "アカウントの種類");
            StringAssert.Contains(window.Explanation.Text, "ワークフロー");
        }
        Assert.IsFalse(window.Request.IsEnabled);
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void SelectionFollowsTheIssueAcrossLanesAndClearsWhenMissing()
    {
        Assert.IsTrue(Current.CanRequest);
        Assert.IsFalse(window.Request.IsEnabled);
        var number = Current.Number;
        Scenario("sending");
        Assert.AreEqual(number, Current.Number);
        Assert.AreEqual("queued", Current.Column);
        StringAssert.Contains(window.Explanation.Text, "送信中");
        Assert.IsFalse(window.Request.IsEnabled);
        Scenario("default");
        var review = List("review");
        review.SelectedItem = review.Items.Cast<IssueCard>().First(c => c.Detail == "unknown");
        StringAssert.Contains(window.Explanation.Text, "再送せず");
        Assert.IsFalse(window.Request.IsEnabled);
        Scenario("empty");
        Assert.AreEqual(0, Lanes.Sum(l => l.Cards.Items.Count));
        Assert.IsNull(window.Details.DataContext);
        StringAssert.Contains(window.Summary.Text, "Issue はありません");
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void ClearingTheSelectionRemovesDetailsAndLinkTargets()
    {
        var lane = List("working");
        lane.SelectedIndex = 0;
        Assert.IsTrue(Current.Links.Count > 0);
        lane.SelectedIndex = -1;
        Assert.IsNull(window.Details.DataContext);
        Assert.AreEqual(Visibility.Collapsed, window.Details.Visibility);
        foreach (Button button in window.Links.Children)
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void LoadingAndFailurePreserveSnapshotTimeAndSelection()
    {
        Assert.IsTrue(Current.CanRequest);
        var selected = Current;
        var snapshot = window.Summary.Text.Split("最終取得").Last();
        var count = Lanes.Sum(l => l.Cards.Items.Count);
        foreach (var state in new[] { "loading", "error" })
        {
            Scenario(state);
            StringAssert.Contains(window.Summary.Text, state == "loading" ? "読み込み中" : "取得に失敗");
            StringAssert.Contains(window.Summary.Text, snapshot);
            Assert.AreEqual(count, Lanes.Sum(l => l.Cards.Items.Count));
            Assert.AreSame(selected, Current);
            StringAssert.Contains(window.Explanation.Text, "依頼不可");
            Assert.IsFalse(Descendants<TextBlock>(window).Any(t => t.Text == "依頼可能"));
            Assert.IsFalse(window.Request.IsEnabled);
        }
        Scenario("default");
        Assert.AreEqual(selected.Number, Current.Number);
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void LinksAreSeparateAndOpenOnlyOnClick()
    {
        foreach (var detail in new[] { "question", "draft", "blocked", "incomplete" })
        {
            var lane = List(detail == "blocked" ? "unstarted" : "review");
            lane.SelectedItem = lane.Items.Cast<IssueCard>().Single(c => c.Detail == detail && c.Number < 66);
            if (detail == "blocked") Assert.AreEqual("#21", Current.Dependencies);
            if (detail == "incomplete") Assert.AreEqual("取得できません", Current.Dependencies);
            foreach (Button button in window.Links.Children)
            {
                var hasUrl = Current.Links.TryGetValue((string)button.Tag, out var url);
                Assert.AreEqual(hasUrl, button.IsEnabled);
                if (!hasUrl) StringAssert.Contains((string)button.Content, Current.Complete ? "なし" : "未確認");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (hasUrl) Assert.AreEqual(url, opened.Single().AbsoluteUri);
                else Assert.AreEqual(0, opened.Count);
                opened.Clear();
            }
        }
    }

    [TestMethod]
    public void UnverifiedOrMismatchedLinksCannotLaunch()
    {
        foreach (var url in new[]
        {
            "file:///C:/demo/tasks/issues/41#issuecomment-1",
            "http://github.com/demo/tasks/issues/41#issuecomment-1",
            "https://github.com@other.example/demo/tasks/issues/41#issuecomment-1",
            "https://github.com/demo/tasks2/issues/41#issuecomment-1",
            "https://github.com/demo/tasks/issues/42#issuecomment-1",
            "https://github.com/demo/tasks/issues/41#issuecomment-1?x",
            "https://github.com/demo/tasks/../tasks/issues/41#issuecomment-1"
        })
        {
            var card = Current with { Links = new Dictionary<string, string> { ["question"] = url } };
            Assert.IsNull(card.Destination(window.RepositoryName.Text, "question"));
        }
    }

    [TestMethod]
    public void LabelFilterUsesIdentityAndResetDoesNotTouchGitHub()
    {
        var initial = Lanes.Sum(l => l.Cards.Items.Count);
        Assert.IsFalse(window.EditLabels.IsEnabled || window.ManageLabels.IsEnabled);
        window.EditLabels.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.LabelFilter.SelectedValue = 3L;
        Layout();
        var filtered = Lanes.SelectMany(l => l.Cards.Items.Cast<IssueCard>()).ToArray();
        Assert.IsTrue(filtered.Length > 0 && filtered.Length < initial);
        Assert.IsTrue(filtered.All(c => c.Labels.Any(l => l.Name == "priority:high")));
        CollectionAssert.Contains(Descendants<TextBlock>(window.Details).Select(t => t.Text).ToArray(), "priority:high");
        var tile = List("unstarted").ItemContainerGenerator.ContainerFromItem(Current);
        CollectionAssert.Contains(Descendants<TextBlock>(tile).Select(t => t.Text).ToArray(), "priority:high");
        window.LabelFilter.SelectedValue = 4L;
        Layout();
        Assert.IsNull(window.Details.DataContext);
        Descendants<Button>(window).Single(b => b.Content as string == "解除")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.AreEqual(initial, Lanes.Sum(l => l.Cards.Items.Count));
        window.LabelFilter.SelectedValue = 3L;
        window.OrderMode.IsChecked = true;
        Layout();
        Assert.AreEqual(Visibility.Collapsed, window.FilterBar.Visibility);
        Assert.AreEqual(initial, Lanes.Sum(l => l.Cards.Items.Count));
        window.KanbanMode.IsChecked = true;
        Assert.AreEqual(0L, window.LabelFilter.SelectedValue);
        Assert.AreEqual(0, opened.Count);
    }

    [TestMethod]
    public void LongTitlesAndManyCardsRenderAtNarrowWidth()
    {
        window.Width = 900;
        window.Height = 580;
        Scenario("many");
        var list = List("unstarted");
        Assert.IsTrue(list.Items.Count >= 500);
        list.SelectedIndex = list.Items.Count - 1;
        list.ScrollIntoView(list.SelectedItem);
        Layout();
        Assert.IsTrue(Current.Title.Length > 60);
        var before = Current;
        var refresh = Descendants<Button>(window).Single(button => button.Content as string == "再読み込み");
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        Assert.AreEqual(before.Number, Current.Number);
        Assert.AreNotSame(before, Current);
        Assert.AreSame(list.Items[list.Items.Count - 1], Current);
        Assert.AreSame(Current, list.SelectedItem);
        Assert.IsTrue(Descendants<TextBlock>(window.Details).Any(t => t.Text == Current.Title));
        Assert.IsTrue(Descendants<ListBoxItem>(list).Count() < 100);
        var visual = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        Assert.IsTrue(window.Details.ActualWidth > 200 && window.Request.ActualHeight > 20);
        Assert.AreEqual(0, opened.Count);
    }
}
