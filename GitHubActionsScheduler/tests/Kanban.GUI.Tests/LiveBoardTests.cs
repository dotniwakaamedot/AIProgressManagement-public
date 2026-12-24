using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Kanban.Dispatch;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.GUI.Tests;

[STATestClass, DoNotParallelize]
public class LiveBoardTests
{
    private const string Repo = "demo/tasks";
    private const string Root = "repos/" + Repo;
    private const string Web = "https://github.com/" + Repo;
    private const string Workflow = ".github/workflows/codex-issues.yml";
    private const string Time = "2026-01-01T00:00:00Z";
    private static readonly Guid Id = Guid.Parse("12345678-1234-4123-8123-123456789abc");
    private readonly List<JsonElement> posts = [];
    private string directory = null!;
    private string login = "me", branch = "main", permission = "write", title = "対象";
    private bool ready = true, closed, lost, expired, invalidWorkflow;
    private TaskCompletionSource? delay;
    private object[] comments = [], jobs = [], pulls = [], extraLabels = [];
    private object? run, laterRun;

    [TestInitialize]
    public void Start() => directory = Directory.CreateTempSubdirectory("kanban-gui-").FullName;

    [TestCleanup]
    public void Cleanup()
    {
        Assert.AreEqual(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
            Path.GetDirectoryName(directory), true);
        StringAssert.StartsWith(Path.GetFileName(directory), "kanban-gui-");
        Directory.Delete(directory, recursive: true);
    }

    private LiveBoard Open()
    {
        var client = new GitHubCliClient(Path.GetFullPath("mock-gh.exe"), "github.com", async (cmd, input, _) =>
        {
            var path = cmd.ArgumentList[cmd.ArgumentList.IndexOf("--header") + 4].Split('?')[0];
            if (input != null)
            {
                Assert.AreEqual(Root + "/actions/workflows/codex-issues.yml/dispatches", path);
                posts.Add(JsonElement.Parse(input));
                if (lost) throw new IOException();
                return (0, "HTTP/2.0 200 OK\r\n\r\n{\"workflow_run_id\":71}");
            }
            var data = Api(path);
            if (path == Root + "/issues" && delay is { } gate)
            {
                delay = null;
                await gate.Task;
            }
            if (expired) return (1, "HTTP/2.0 401 Unauthorized\r\n\r\n{}");
            return (0, "HTTP/2.0 200 OK\r\n\r\n" + JsonSerializer.Serialize(data));
        });
        return new(Repo, client, b => new TargetedDispatcher(Repo, b, directory, client.DispatchAsync,
            (path, _) => Task.FromResult(new RunLookup.Response(JsonSerializer.SerializeToElement(
                Api(path.Split('?')[0])))), () => Id), directory);
    }

    private object Api(string path) => path switch
    {
        "user" => new { login, type = "User" },
        Root => new { full_name = Repo, default_branch = branch },
        _ when path == $"{Root}/collaborators/{login}/permission" => new { permission, user = new { login } },
        Root + "/actions/workflows/codex-issues.yml" => new { id = 9, path = Workflow, state = "active" },
        Root + "/contents/" + Workflow => new { encoding = "base64", path = Workflow,
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes(invalidWorkflow ? "on: push" :
                "on: {workflow_dispatch: {inputs: {mode: {}, issue_number: {}, request_id: {}}}}")) },
        _ when path == $"{Root}/git/ref/heads/{branch}" => new { @ref = $"refs/heads/{branch}" },
        Root + "/issues" => new[] { Issue(42), Issue(55) },
        Root + "/issues/comments" => comments,
        Root + "/issues/events" or Root + "/branches" => Array.Empty<object>(),
        Root + "/pulls" => pulls,
        Root + "/actions/workflows/codex-issues.yml/runs" => new
            { total_count = run == null ? 0 : 1, workflow_runs = run == null ? Array.Empty<object>() : [run] },
        Root + "/actions/runs/71" => laterRun ?? run!,
        Root + "/actions/runs/71/attempts/1/jobs" => new { total_count = jobs.Length, jobs },
        _ => throw new AssertFailedException(path)
    };

    private object Issue(int number) => new
    {
        id = number, number, title, body = "詳細", repository_url = "https://api.github.com/" + Root,
        state = closed && number == 42 ? "closed" : "open", comments = number == 42 ? comments.Length : 0,
        labels = new object[] { new { id = 1, color = "12ab78", name = ready || number == 55 ? "ai-ready" : "other" },
            new { id = 2, color = "ff0000", name = number == 55 ? "priority:high" : "priority:low" } }
            .Concat(number == 42 ? extraLabels : []),
        sub_issues_summary = new { total = 0 }, issue_dependencies_summary = new { blocked_by = 0, total_blocked_by = 0 }
    };

    private void Observe(string status, string? conclusion = null, int attempt = 1,
        string step = "Run Codex with ChatGPT login")
    {
        run = new { id = 71, run_attempt = attempt, workflow_id = 9, path = Workflow, repository = new { full_name = Repo },
            head_branch = "main", @event = "workflow_dispatch", created_at = Time,
            display_title = $"codex-targeted 42 {Id:D}", status, conclusion };
        jobs = [new { id = 7, run_id = 71, run_attempt = 1, name = "Codex issue #42", status,
            steps = new[] { new { name = step, status } } }];
    }

    private static object Comment(int id, string body) => new
    {
        id, body, issue_url = $"https://api.github.com/{Root}/issues/42", created_at = Time, updated_at = Time,
        user = new { login = "github-actions[bot]", type = "Bot" }
    };

    private static IssueCard Card(LiveBoard board)
    {
        Assert.IsNull(board.Error, board.Error);
        return board.Cards.Single(c => c.Number == 42);
    }

    private static MainWindow ShowBoard(LiveBoard board, Action<Uri> open)
    {
        var window = new MainWindow(open, board) { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        return window;
    }

    private static void CheckDetails(MainWindow window, string column, string status, string result)
    {
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var lane = window.Columns.Children.Cast<Lane>().Single(l => l.Column == column);
        var card = lane.Cards.Items.Cast<IssueCard>().Single(c => c.Number == 42);
        lane.Cards.SelectedItem = card;
        window.UpdateLayout();
        Assert.AreSame(card, window.Details.DataContext);
        Assert.IsFalse(window.Request.IsEnabled);
        Assert.AreEqual(status, card.StatusLabel);
        Assert.AreEqual(result, card.ResultLabel);
        string Displayed(string property) => BoardTests.Descendants<TextBlock>(window.Details)
            .Single(t => t.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == property).Text;
        Assert.AreEqual(status, Displayed(nameof(card.StatusLabel)));
        Assert.AreEqual(result, Displayed(nameof(card.ResultLabel)));
        Assert.AreEqual(card.RunLabel, Displayed(nameof(card.RunLabel)));
        Assert.AreEqual(card.Tracking, Displayed(nameof(card.Tracking)));
    }

    [TestMethod]
    public void GraphUsesLiveEligibilityAndClearsClosedSelectionWithoutDispatch()
    {
        var board = Open();
        var window = ShowBoard(board, _ => Assert.Fail("Unexpected navigation"));
        try
        {
            window.OrderMode.IsChecked = true;
            RadioButton[] Nodes() => window.Graph.Surface.Children.OfType<RadioButton>().ToArray();
            var nodes = Nodes();
            Assert.AreEqual(55, ((PlanNode)nodes.First().DataContext).Card.Number);
            nodes.Last().IsChecked = true;
            Assert.AreEqual(42, ((IssueCard)window.Details.DataContext).Number);
            Assert.IsTrue(window.Request.IsEnabled);
            ready = false;
            window.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsFalse(window.Request.IsEnabled);
            Assert.AreEqual("not_ready", ((IssueCard)window.Details.DataContext).Reason);
            closed = true;
            window.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNull(window.Details.DataContext);
            Assert.AreEqual(1, Nodes().Length);
            Assert.AreEqual(0, posts.Count);
        }
        finally { window.Close(); }
    }

    [TestMethod]
    public async Task LabelSaveLocksTheTargetBlocksDispatchAndRefreshesWithoutSending()
    {
        var board = Open();
        await board.RefreshAsync();
        var initial = Card(board);
        Assert.IsTrue(initial.CanRequest);
        Assert.AreEqual("12ab78", initial.Labels.First().Color);
        var gate = new TaskCompletionSource();
        var edits = new List<(int, string)>();
        async Task<Read.LabelResult?> Edit(Read.LabelEditor _, int number, string actor)
        {
            edits.Add((number, actor));
            await gate.Task;
            ready = false;
            return new(true, "読み戻し済み");
        }
        var first = board.EditLabelsAsync(42, Edit);
        Assert.IsTrue(board.Busy);
        Assert.AreEqual(42, board.Editing);
        await board.EditLabelsAsync(55, Edit);
        await board.RequestAsync(42);
        await board.RefreshAsync();
        Assert.AreSame(initial, Card(board));
        gate.SetResult();
        await first;
        Assert.AreEqual((42, login), edits.Single());
        Assert.IsFalse(board.Busy);
        Assert.IsFalse(Card(board).CanRequest);
        StringAssert.Contains(Card(board).AutomaticSelection, "対象外");
        Assert.AreEqual("other", Card(board).Labels.First().Name);
        Assert.AreEqual(0, posts.Count);
    }

    [TestMethod]
    public async Task FailedReplacementRefreshesActualSkillsHoldAndScheduledRunWithoutResending()
    {
        var board = Open();
        await board.RefreshAsync();
        Assert.IsTrue(Card(board).CanRequest);
        int edits = 0;
        await board.EditLabelsAsync(42, (_, _, _) =>
        {
            edits++;
            extraLabels = [new { id = 3, color = "bbbbbb", name = "skill:guide" },
                new { id = 4, color = "abcdef", name = "skill:docs-update" },
                new { id = 5, color = "ff0000", name = "ai-needs-review" }];
            run = new { id = 71, run_attempt = 1, workflow_id = 9, path = Workflow, repository = new { full_name = Repo },
                head_branch = "main", @event = "schedule", created_at = Time, display_title = "Codex issue worker",
                status = "in_progress", conclusion = (string?)null };
            comments = [Comment(1, "Codex execution started; this issue is on hold pending its result. Run: " +
                Web + "/actions/runs/71/attempts/1")];
            return Task.FromResult<Read.LabelResult?>(new(false, "反映結果が不明です。"));
        });
        var card = Card(board);
        Assert.AreEqual(2, card.Labels.Count(l => l.IsSkill));
        StringAssert.Contains(card.AutomaticSelection, "保留中");
        Assert.AreEqual("checking", card.Run);
        Assert.IsFalse(card.CanRequest);
        Assert.AreEqual(1, edits);
        Assert.AreEqual(0, posts.Count);
    }

    [TestMethod]
    public async Task CancellingTheEditorDoesNotPostOrChangeLabels()
    {
        var board = Open();
        await board.RefreshAsync();
        var before = Card(board);
        await board.EditLabelsAsync(42, (_, _, _) => Task.FromResult<Read.LabelResult?>(null));
        Assert.AreSame(before, Card(board));
        Assert.IsFalse(board.Busy);
        Assert.AreEqual(0, posts.Count);
    }

    [TestMethod]
    public async Task SuccessfulRunWithoutEvidenceDoesNotImplyImplementation()
    {
        var board = Open();
        await board.RefreshAsync();
        await board.RequestAsync(42);
        Observe("completed", "success");
        jobs = [];
        var window = ShowBoard(board, _ => Assert.Fail("Unexpected navigation"));
        try
        {
            CheckDetails(window, "review", "結果不明", "記録なし");
            Assert.AreEqual("実行成功", Card(board).RunLabel);
            Assert.IsTrue(window.RequestLink.IsEnabled);
            Assert.AreEqual(1, posts.Count);
        }
        finally { window.Close(); }
    }

    [TestMethod]
    [DataRow(null, "対象外")]
    [DataRow("要件確認待ち", "回答待ち")]
    [DataRow("変更なし", "変更なし")]
    [DataRow("個別テスト失敗", "テスト失敗")]
    [DataRow("失敗・確認待ち\n\nスキル（docs-update） 定義がないか同梱ファイルが不正です。SKILL.md と同梱内容を確認してください。", "実行失敗")]
    public void SuccessfulRunWithoutPullRequestShowsOutcomeOnScreen(string? heading, string expected)
    {
        var board = Open();
        var opened = new List<Uri>();
        var window = ShowBoard(board, opened.Add);
        try
        {
            var list = window.Columns.Children.Cast<Lane>().Single(l => l.Column == "unstarted").Cards;
            Assert.IsTrue(list.Items.Cast<IssueCard>().Single(c => c.Priority == "high").CanRequest);
            list.SelectedItem = list.Items.Cast<IssueCard>().Single(c => c.Priority == "low");
            Assert.IsTrue(window.Request.IsEnabled);
            window.Request.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckDetails(window, "queued", "受付済み", "記録なし");
            const string link = Web + "/actions/runs/71/attempts/1";
            Observe("completed", "success");
            if (heading == null)
                jobs = [new { id = 7, run_id = 71, run_attempt = 1, name = "Select", status = "completed",
                    steps = new[] { new { name = "Codex target rejected", conclusion = "success" } } }];
            else
                comments = [Comment(1, $"<!-- codex-request:v1:42:{Id:D}:71:1 -->"),
                    Comment(2, "Codex execution started; this issue is on hold pending its result. Run: " + link),
                    Comment(3, $"### Codex の実行結果：{heading}\n\n[Actions 実行]({link})")];
            window.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckDetails(window, "review", expected, expected);
            Assert.AreEqual("実行成功", Card(board).RunLabel);
            Button Link(string tag) => window.Links.Children.Cast<Button>().Single(b => (string)b.Tag == tag);
            Assert.IsFalse(Link("pr").IsEnabled);
            Assert.AreEqual(heading != null, Link("result").IsEnabled);
            Assert.AreEqual(heading == "要件確認待ち", Link("question").IsEnabled);
            Link("run").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(link, opened.Single().AbsoluteUri);
            Assert.AreEqual("42", posts.Single().GetProperty("inputs").GetProperty("issue_number").GetString());
        }
        finally { window.Close(); }
    }

    [TestMethod]
    public void ClickLocksIssueWhileSelectionChangesAndRefreshCannotResend()
    {
        var board = Open();
        var opened = new List<Uri>();
        var window = ShowBoard(board, opened.Add);
        try
        {
            void Layout() => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            ListBox List(string column) => window.Columns.Children.Cast<Lane>().Single(l => l.Column == column).Cards;
            List("unstarted").SelectedIndex = 0;
            Assert.IsTrue(window.Request.IsEnabled, board.Error);
            var gate = delay = new();
            void Click() => window.Request.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click();
            Assert.IsFalse(window.Request.IsEnabled);
            Click();
            List("unstarted").SelectedIndex = 1;
            Click();
            Assert.IsTrue(board.RefreshAsync().IsCompletedSuccessfully);
            Assert.AreEqual(0, posts.Count);
            gate.SetResult();
            Layout();
            Assert.AreEqual(55, ((IssueCard)window.Details.DataContext).Number);
            Assert.AreEqual("accepted", Card(board).Detail);
            Assert.AreEqual("main", posts.Single().GetProperty("ref").GetString());
            var inputs = posts.Single().GetProperty("inputs");
            Assert.AreEqual("42", inputs.GetProperty("issue_number").GetString());
            Assert.AreEqual("targeted", inputs.GetProperty("mode").GetString());
            Assert.AreEqual(Id, inputs.GetProperty("request_id").GetGuid());
            List("queued").SelectedIndex = 0;
            Assert.IsFalse(window.Request.IsEnabled);
            window.RequestLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(Web + "/actions/runs/71", opened.Single().AbsoluteUri);
        }
        finally { window.Close(); }
    }

    [TestMethod]
    [DataRow("login")]
    [DataRow("branch")]
    [DataRow("permission")]
    [DataRow("ready")]
    [DataRow("workflow")]
    [DataRow("auth")]
    public async Task ClickRevalidatesTheOriginalTarget(string change)
    {
        var board = Open();
        await board.RefreshAsync();
        Assert.IsTrue(Card(board).CanRequest);
        var time = board.CheckedAt;
        switch (change)
        {
            case "login": login = "other"; break;
            case "branch": branch = "changed"; break;
            case "permission": permission = "read"; break;
            case "ready": ready = false; break;
            case "workflow": invalidWorkflow = true; break;
            case "auth": expired = true; break;
        }
        await board.RequestAsync(42);
        Assert.AreEqual(0, posts.Count);
        Assert.IsNotNull(board.Notice ?? board.Error);
        Assert.IsFalse(board.Cards.First().CanRequest);
        if (change is "login" or "branch") Assert.IsTrue(board.Cards.All(c => !c.CanRequest));
        if (expired)
        {
            Assert.AreEqual(time, board.CheckedAt);
            StringAssert.Contains(board.Error, "認証");
        }
    }

    [TestMethod]
    public async Task IncompatibleWorkflowOnStartupKeepsReadOnlyCards()
    {
        invalidWorkflow = true;
        var board = Open();
        await board.RefreshAsync();
        StringAssert.Contains(board.Error, "入力");
        Assert.AreEqual(2, board.Cards.Count);
        Assert.IsTrue(board.Cards.All(c => !c.CanRequest));
        await board.RequestAsync(42);
        Assert.AreEqual(0, posts.Count);
    }

    [TestMethod]
    public async Task LaterRefreshWinsEvenWhenTheOlderResponseArrivesLast()
    {
        var board = Open();
        var gate = delay = new();
        var old = board.RefreshAsync();
        Assert.IsFalse(old.IsCompleted);
        title = "最新";
        ready = false;
        await board.RefreshAsync();
        gate.SetResult();
        await old;
        Assert.AreEqual("最新", Card(board).Title);
        Assert.IsFalse(Card(board).CanRequest);
        await board.RequestAsync(42);
        Assert.AreEqual(0, posts.Count);
    }

    [TestMethod]
    public async Task LostReplySurvivesOfflineRestartAndWaitingCancellation()
    {
        var board = Open();
        await board.RefreshAsync();
        lost = true;
        await board.RequestAsync(42);
        Assert.AreEqual("unknown", Card(board).Detail);
        expired = true;
        board = Open();
        var opened = new List<Uri>();
        var window = ShowBoard(board, opened.Add);
        try
        {
            StringAssert.Contains(board.Error, "認証");
            var saved = board.Cards.Single();
            StringAssert.Contains(saved.Tracking, Id.ToString());
            StringAssert.Contains(saved.Tracking, "最終照合");
            CheckDetails(window, "review", "取得不足", "記録なし");
            window.RequestLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(Web + "/actions/workflows/codex-issues.yml", opened.Single().AbsoluteUri);
            expired = false;
            await board.RefreshAsync();
            CheckDetails(window, "review", "結果不明", "記録なし");
            StringAssert.Contains(window.Explanation.Text, "再送せず");
            Observe("queued");
            await board.RefreshAsync();
            CheckDetails(window, "queued", "Runner 待ち", "記録なし");
            Observe("completed", "cancelled");
            await board.RefreshAsync();
            CheckDetails(window, "review", "取り消し", "記録なし");
            await board.RequestAsync(42);
            Assert.AreEqual(1, posts.Count);
        }
        finally { window.Close(); }
    }

    [TestMethod]
    [DataRow(1, "unknown")]
    [DataRow(2, "rerun")]
    public async Task ReconciliationSupersedesStaleBoardProgress(int attempt, string expected)
    {
        var board = Open();
        await board.RefreshAsync();
        await board.RequestAsync(42);
        Observe("completed", "success", attempt);
        laterRun = run;
        Observe("queued");
        await board.RefreshAsync();
        Assert.AreEqual(expected, Card(board).Detail);
        Assert.AreEqual("review", Card(board).Column);
        Assert.IsFalse(Card(board).CanRequest);
        if (attempt == 2)
        {
            const string link = Web + "/actions/runs/71/attempts/1";
            comments = [Comment(1, $"<!-- codex-request:v1:42:{Id:D}:71:1 -->"),
                Comment(2, "Codex execution started; this issue is on hold pending its result. Run: " + link),
                Comment(3, $"### Codex の実行結果：変更なし\n\n[Actions 実行]({link})")];
            Observe("completed", "success");
            await board.RefreshAsync();
            Assert.AreEqual("rerun", Card(board).Detail);
            Assert.IsNull(Card(board).Destination(Repo, "run"));
            Assert.IsNull(Card(board).Destination(Repo, "result"));
            Assert.AreEqual("none", Card(board).Result);
            StringAssert.Contains(Card(board).Tracking, "試行 2");
        }
        Assert.AreEqual(1, posts.Count);
    }

    [TestMethod]
    public async Task RequestLinkUsesTheConfiguredRepositorySpelling()
    {
        var board = Open();
        await board.RefreshAsync();
        await board.RequestAsync(42);
        var saved = (await TargetedDispatcher.PendingAsync("Demo/Tasks", default, directory)).Single();
        var card = LiveCard.Map("Demo/Tasks", null, saved);
        Assert.AreEqual("https://github.com/Demo/Tasks/actions/runs/71",
            card.Destination("Demo/Tasks", "request")?.AbsoluteUri);
    }

    [TestMethod]
    public async Task SeparateScheduledWorkKeepsItsOwnAttemptAndQuestionLinks()
    {
        var board = Open();
        await board.RefreshAsync();
        await board.RequestAsync(42);
        Observe("completed", "cancelled");
        laterRun = run;
        const string link = Web + "/actions/runs/72/attempts/1";
        run = new { id = 72, run_attempt = 1, workflow_id = 9, path = Workflow, repository = new { full_name = Repo },
            head_branch = "main", @event = "schedule", created_at = Time, display_title = "Codex issue worker",
            status = "completed", conclusion = "success" };
        comments = [Comment(2, "Codex execution started; this issue is on hold pending its result. Run: " + link),
            Comment(3, $"### Codex の実行結果：要件確認待ち\n\n### Questions\n\n- 日時は?\n\n[Actions 実行]({link})")];
        await board.RefreshAsync();
        Assert.AreEqual("question", Card(board).Detail);
        Assert.AreEqual(Web + "/issues/42#issuecomment-3", Card(board).Destination(Repo, "question")?.AbsoluteUri);
        Assert.AreEqual(link, Card(board).Destination(Repo, "run")?.AbsoluteUri);
        Assert.AreEqual(Web + "/actions/runs/71", Card(board).Destination(Repo, "request")?.AbsoluteUri);
        StringAssert.Contains(Card(board).Tracking, "取り消し");
        Assert.AreEqual(1, posts.Count);
    }

    [TestMethod]
    public async Task StartedIssueMovesToReviewThenDoneOnlyAfterClosure()
    {
        var board = Open();
        await board.RefreshAsync();
        await board.RequestAsync(42);
        const string link = Web + "/actions/runs/71/attempts/1";
        comments = [Comment(1, $"<!-- codex-request:v1:42:{Id:D}:71:1 -->"),
            Comment(2, "Codex execution started; this issue is on hold pending its result. Run: " + link)];
        object Pull(bool merged) => new { id = 80, number = 80, state = merged ? "closed" : "open",
            draft = !merged, merged_at = merged ? Time : null,
            head = new { @ref = "codex/issue-42", repo = new { full_name = Repo } } };
        Observe("in_progress", step: "Classify issue without modifying files");
        var opened = new List<Uri>();
        var window = ShowBoard(board, opened.Add);
        try
        {
            CheckDetails(window, "working", "要件判定中", "記録なし");
            Observe("in_progress");
            await board.RefreshAsync();
            CheckDetails(window, "working", "実装中", "記録なし");
            Assert.AreEqual(link, Card(board).Destination(Repo, "run")?.AbsoluteUri);
            Observe("completed", "success");
            comments = [.. comments, Comment(3, $"### Codex の実行結果：ドラフト PR を作成\n\n[Actions 実行]({link})")];
            pulls = [Pull(false)];
            await board.RefreshAsync();
            CheckDetails(window, "review", "レビュー待ち", "PR 作成済み");
            foreach (string tag in new[] { "result", "pr" })
            {
                var button = window.Links.Children.Cast<Button>().Single(b => (string)b.Tag == tag);
                Assert.IsTrue(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            CollectionAssert.AreEqual(new[] { Web + "/issues/42#issuecomment-3", Web + "/pull/80" },
                opened.Select(u => u.AbsoluteUri).ToArray());
            pulls = [Pull(true)];
            await board.RefreshAsync();
            CheckDetails(window, "review", "統合後も未完了", "PR 作成済み");
            closed = true;
            await board.RefreshAsync();
            CheckDetails(window, "done", "クローズ", "PR 作成済み");
            Assert.AreEqual("マージ済み", Card(board).PrLabel);
            Assert.AreEqual(1, posts.Count);
        }
        finally { window.Close(); }
    }
}
