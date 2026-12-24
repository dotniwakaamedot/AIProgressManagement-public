using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.Read.Tests;

[TestClass]
public class BoardTests
{
    private const string Repo = "demo/tasks";
    private const string Root = "repos/" + Repo;
    private const string Api = "https://api.github.com/" + Root;
    private const string Url = "https://github.com/" + Repo;
    private const string Workflow = ".github/workflows/codex-issues.yml";
    private const string Id = "12345678-1234-4123-8123-123456789abc";
    private const string Time = "2026-01-01T00:00:00Z";
    private const string Later = "2026-01-02T00:00:00Z";
    private static readonly object Bot = new { type = "Bot", login = "github-actions[bot]" };

    [TestMethod]
    public void SharedCases()
    {
        var root = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cases.json")));
        var cards = root.GetProperty("cards");
        Assert.IsTrue(cards.GetArrayLength() >= 27);
        foreach (var card in cards.EnumerateArray())
        {
            var input = card.GetProperty("input");
            var expected = card.GetProperty("expected");
            bool Flag(string name, bool fallback = false) =>
                input.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;
            var facts = new CardFacts(input.Text("issue"), input.Text("run"), input.Text("result"), input.Text("pr"),
                Flag("ready", true), Flag("complete", true), true, false,
                input.TryGetProperty("blocked_by", out var blocked) && blocked.GetArrayLength() > 0,
                Flag("held"), Flag("recheck"), false, Flag("reopened"));
            Assert.AreEqual(new CardStatus(expected.Text("column"), expected.Text("detail"),
                expected.GetProperty("can_request").GetBoolean(), expected.Text("reason")), facts.Decide(), card.Text("id"));
        }
    }

    private static object Issue(int number = 1, int comments = 0, int? blocked = 0, int children = 0,
        bool held = false, int? total = null, string state = "open") =>
        new
        {
            id = number, number, comments, repository_url = Api, state, title = "長い日本語", body = "本文",
            labels = (held ? new[] { "ai-ready", "ai-needs-review" } : ["priority:low", "priority:high", "ai-ready"])
                .Select((name, i) => new { name, id = i + 1, color = "006b75" }),
            sub_issues_summary = new { total = children },
            issue_dependencies_summary = new { blocked_by = blocked, total_blocked_by = total ?? blocked }
        };

    private static object Run(int run = 10, int attempt = 1, string? conclusion = "success", bool manual = true,
        string workflow = Workflow) => new
    {
        id = run, run_attempt = attempt, workflow_id = 1, path = workflow, repository = new { full_name = Repo },
        head_branch = "main", @event = manual ? "workflow_dispatch" : "schedule", created_at = Time,
        display_title = manual ? "codex-targeted 1 " + Id : "Codex issue worker",
        status = conclusion == null ? "in_progress" : "completed", conclusion
    };

    private static object Job(string name, string step, string state = "in_progress", int run = 10) =>
        new { id = 7, run_id = run, run_attempt = 1, name, status = state,
            steps = new[] { new { name = step, status = state, conclusion = state == "completed" ? "success" : null } } };

    private static object Comment(int id, string body, int number = 1, bool edited = false, bool trusted = false,
        string created = Time) =>
        new { id, issue_url = $"{Api}/issues/{number}", user = trusted ? new { login = "human", type = "User" } : Bot,
            author_association = trusted ? "MEMBER" : "NONE", created_at = created, updated_at = edited ? Later : created, body };

    private static object Start(int number = 1, int run = 10) => Comment(11,
        $"Codex execution started; this issue is on hold pending its result. Run: {Url}/actions/runs/{run}/attempts/1",
        number);
    private static object Claim() => Comment(10, $"<!-- codex-request:v1:1:{Id}:10:1 -->");

    private static object Result(string kind, int number = 1, bool edited = false, string marker = "") => Comment(12,
        $"### Codex の実行結果：{kind}\n\n### Questions\n\n- 日時は?\n\n[Actions 実行]({Url}/actions/runs/10/attempts/1){marker}\n",
        number, edited);

    private sealed class Server
    {
        public object[] Issues = [Issue()], Extra = [], Comments = [], Runs = [], Jobs = [], Events = [], Pulls = [],
            Branches = [], Blockers = [], Children = [];
        public string Permission = "write";
        public string WorkflowState = "active";
        public string? Fail;
        public string? Link;
        public int Code = 403;
        public int Edits;
        public int JobCountDelta;

        public BoardReader Reader()
        {
            var client = new GitHubCliClient(Path.GetFullPath("mock-gh.exe"), "github.com", (cmd, input, ct) =>
            {
                var path = cmd.ArgumentList[cmd.ArgumentList.IndexOf("--header") + 4];
                var method = cmd.ArgumentList[cmd.ArgumentList.IndexOf("--method") + 1];
                if (path == "graphql")
                {
                    Assert.AreEqual("POST", method);
                    Assert.IsTrue(JsonElement.Parse(input!).Text("query").StartsWith("query(", StringComparison.Ordinal));
                    Edits++;
                    return Response(new { data = new { repository = new { issue = new { editor = new { __typename = "User" },
                        body = "本文", lastEditedAt = Later } } } });
                }
                Assert.AreEqual("GET", method);
                Assert.IsNull(input);
                if (Fail != null && path.Contains(Fail, StringComparison.Ordinal))
                    return Task.FromResult((1, $"HTTP/2.0 {Code} denied\r\n\r\n{{}}"));
                return Response(path.Split('?')[0] switch
                {
                    "user" => new { login = "test", type = "User" },
                    Root => new { full_name = Repo, default_branch = "main" },
                    Root + "/collaborators/test/permission" => new { permission = Permission, user = new { login = "test" } },
                    Root + "/actions/workflows/codex-issues.yml" => new { id = 1, path = Workflow, state = WorkflowState },
                    Root + "/issues" => path.EndsWith("page=1", StringComparison.Ordinal) ? Issues : Extra,
                    Root + "/issues/comments" => Comments,
                    Root + "/issues/events" => Events,
                    Root + "/pulls" => Pulls,
                    Root + "/branches" => Branches,
                    Root + "/actions/workflows/codex-issues.yml/runs" => new { total_count = Runs.Length, workflow_runs = Runs },
                    Root + "/actions/runs/10/attempts/1/jobs" => new { total_count = Jobs.Length + JobCountDelta, jobs = Jobs },
                    Root + "/actions/runs/11/attempts/1/jobs" => new { total_count = 0, jobs = Array.Empty<object>() },
                    Root + "/issues/1/dependencies/blocked_by" => Blockers,
                    Root + "/issues/2/sub_issues" => Children,
                    _ => throw new AssertFailedException("Unexpected API " + path)
                }, path.StartsWith(Root + "/issues?", StringComparison.Ordinal) &&
                    path.EndsWith("page=1", StringComparison.Ordinal) ? Link : null);
            });
            return new(client, new RepositoryKey("github.com", Repo));
        }

        private static Task<(int, string)> Response(object data, string? link = null) =>
            Task.FromResult((0, "HTTP/2.0 200 OK\r\n" + (link == null ? "" : $"Link: {link}\r\n") +
                "\r\n" + JsonSerializer.Serialize(data)));

        public async Task<IssueCard> Card()
        {
            var read = await Reader().RefreshAsync();
            Assert.AreEqual(ReadStatus.Complete, read.Status);
            return read.Data!.Cards.First();
        }
    }

    [TestMethod]
    public async Task LabelsAndAutomaticSelectionAreIndependentOfDispatchPermissionAndLastFailure()
    {
        var card = await new Server { Permission = "read" }.Card();
        Assert.AreEqual(new BoardLabel(1, "priority:low", "006b75"), card.Labels[0]);
        Assert.AreEqual("high", card.Priority);
        Assert.IsFalse(card.Status.CanRequest);
        StringAssert.StartsWith(card.AutomaticSelection, "候補");
        var failed = card with { Facts = card.Facts with { Authorized = true, Result = "test_failed" } };
        Assert.IsFalse(failed.Status.CanRequest);
        StringAssert.StartsWith(failed.AutomaticSelection, "候補");
        StringAssert.Contains((await new Server { WorkflowState = "disabled_manually" }.Card()).AutomaticSelection, "無効");
        StringAssert.StartsWith((card with { Facts = card.Facts with { Complete = false } }).AutomaticSelection, "未確認");
        StringAssert.Contains((await new Server { Issues = [Issue(held: true)] }.Card()).AutomaticSelection, "保留中");
    }

    [TestMethod]
    public async Task OnlyLabelEndpointsAcceptTheirOwnStatusAndEscapeTheName()
    {
        var calls = new List<(string Method, string Path, byte[]? Input)>();
        var client = new GitHubCliClient(Path.GetFullPath("mock-gh.exe"), "github.com", (cmd, input, _) =>
        {
            var args = cmd.ArgumentList;
            calls.Add((args[args.IndexOf("--method") + 1], args[args.IndexOf("--header") + 4], input));
            return Task.FromResult((0, $"HTTP/2.0 {(calls.Count <= 2 ? 201 : 200)} OK\r\n\r\n{{}}"));
        });
        var repo = new RepositoryKey("github.com", Repo);
        const string tricky = "開発 /?#%";
        Assert.AreEqual(ReadStatus.Complete,
            (await client.SaveRepositoryLabelAsync(repo, null, tricky, "bbbbbb", default)).Status);
        Assert.AreNotEqual(ReadStatus.Complete, (await client.ReadKanbanAsync(repo, Root, default)).Status);
        await client.SaveRepositoryLabelAsync(repo, tricky, "変更", "aaaaaa", default);
        await client.RemoveIssueLabelAsync(repo, 17, tricky, default);
        await client.AddIssueLabelsAsync(repo, 17, ["-x", "a,b"], default);
        Assert.AreEqual(Root + "/labels", calls[0].Path);
        Assert.AreEqual(tricky, JsonElement.Parse(calls[0].Input!).Text("name"));
        Assert.AreEqual("PATCH", calls[2].Method);
        Assert.AreEqual(Root + "/labels/" + Uri.EscapeDataString(tricky), calls[2].Path);
        Assert.AreEqual("変更", JsonElement.Parse(calls[2].Input!).Text("new_name"));
        Assert.AreEqual("DELETE", calls[3].Method);
        Assert.AreEqual(Root + "/issues/17/labels/" + Uri.EscapeDataString(tricky), calls[3].Path);
        Assert.IsNull(calls[3].Input);
        Assert.AreEqual("POST", calls[4].Method);
        Assert.AreEqual("a,b", JsonElement.Parse(calls[4].Input!).GetProperty("labels")[1].GetString());
        Assert.AreNotEqual(ReadStatus.Complete, (await client.RemoveIssueLabelAsync(repo, 17, "..", default)).Status);
        Assert.AreEqual(5, calls.Count);
    }

    [TestMethod]
    public async Task FullPagesAndStaleData()
    {
        var server = new Server
        {
            Issues = Enumerable.Range(1, 99).Select(i => Issue(i))
                .Append(new { id = 100, number = 100, pull_request = new { } }).ToArray(),
            Extra = [Issue(101)]
        };
        var reader = server.Reader();
        var ok = await reader.RefreshAsync();
        Assert.AreEqual(100, ok.Data!.Cards.Count);
        Assert.AreEqual(101, ok.Data.Cards.Last().Number);
        Assert.AreEqual("high", ok.Data.Cards.Last().Priority);
        Assert.AreEqual("本文", ok.Data.Cards.Last().Body);
        Assert.IsTrue(ok.Data.Cards.All(c => c.Status.CanRequest));
        server.Fail = "&page=2";
        server.Code = 429;
        var failed = await reader.RefreshAsync();
        Assert.AreEqual(ReadStatus.RateLimited, failed.Status);
        Assert.AreEqual(ok.Data.CheckedAt, failed.Data!.CheckedAt);
        Assert.AreEqual(100, failed.Data.Cards.Count);
        Assert.IsFalse(failed.Data.Cards.Any(c => c.Status.CanRequest));
        server.Code = 403;
        Assert.AreEqual(ReadStatus.PermissionDenied, (await server.Reader().RefreshAsync()).Status);
        Assert.IsNull((await server.Reader().RefreshAsync()).Data);
        server.Fail = null;
        server.Issues = [];
        Assert.AreEqual(0, (await reader.RefreshAsync()).Data!.Cards.Count);
    }

    [TestMethod]
    public async Task RelationshipsPermissionsAndBranch()
    {
        var server = new Server { Issues = [Issue(blocked: 1), Issue(2, children: 1)], Blockers = [Issue(2)], Children = [Issue()] };
        var read = await server.Reader().RefreshAsync();
        Assert.AreEqual("parent", read.Data!.Cards[1].Status.Reason);
        Assert.AreEqual(1, read.Data.Cards[1].Children.Single());
        Assert.AreEqual(2, read.Data.Cards[0].Parent);
        Assert.AreEqual(2, read.Data.Cards[0].BlockedBy.Single());
        Assert.AreEqual("blocked", read.Data.Cards[0].Status.Reason);
        server.Issues = [Issue(blocked: null)];
        Assert.AreEqual("incomplete", (await server.Card()).Status.Detail);
        server.Issues = [Issue()];
        server.Permission = "read";
        Assert.AreEqual("permission", (await server.Card()).Status.Reason);
        server.Permission = "write";
        server.Branches = [new { name = "codex/issue-1" }];
        Assert.AreEqual("branch_exists", (await server.Card()).Status.Reason);
    }

    [DataTestMethod]
    [DataRow("Classify issue without modifying files", "evaluating")]
    [DataRow("Run Codex with ChatGPT login", "implementing")]
    public async Task WorkingOnlyWithIssueAndStep(string step, string expected)
    {
        var server = new Server
        {
            Issues = [Issue(comments: 2, held: true)], Runs = [Run(conclusion: null)], Comments = [Claim(), Start()],
            Jobs = [Job("batch / Codex issue #1", step)]
        };
        var card = await server.Card();
        Assert.AreEqual(expected, card.Status.Detail);
        Assert.AreEqual(Id, card.Current!.RequestId);
        Assert.AreEqual($"{Url}/actions/runs/10/attempts/1", card.Current.Link.ToString());
        server.Jobs = [Job("batch / Codex issue #11", step)];
        Assert.AreEqual("checking", (await server.Card()).Status.Detail);
        server.Jobs = [Job("select", "", "queued")];
        Assert.AreEqual("queued", (await server.Card()).Status.Detail);
        server.JobCountDelta++;
        Assert.AreEqual(ReadStatus.Incomplete, (await server.Reader().RefreshAsync()).Status);
    }

    [TestMethod]
    public async Task BatchResultIsNotSharedOrCopiedToNextAttempt()
    {
        var server = new Server
        {
            Issues = [Issue(comments: 1), Issue(2, comments: 1)], Runs = [Run(manual: false)],
            Comments = [Start(), Result("個別テスト失敗", number: 2)]
        };
        Assert.AreEqual("unknown", (await server.Card()).Status.Detail);
        server.Issues = [Issue(comments: 2)];
        server.Comments = [Start(), Result("個別テスト失敗")];
        var failed = await server.Card();
        Assert.AreEqual("test_failed", failed.Status.Detail);
        Assert.AreEqual($"{Url}/issues/1#issuecomment-12", failed.Current!.ResultLink!.ToString());
        server.Runs = [Run(attempt: 2, manual: false)];
        var rerun = await server.Card();
        Assert.AreEqual(2, rerun.Current!.Attempt);
        Assert.AreEqual("rerun", rerun.Status.Detail);
        Assert.IsNull(rerun.Current.ResultLink);
        Assert.AreEqual("test_failed", rerun.Runs.Single(r => !r.Current && r.Attempt == 1).Result);
        server.Runs = [Run(manual: false)];
        server.Comments = [Start(), Result("変更なし", edited: true)];
        Assert.AreEqual("unknown", (await server.Card()).Status.Detail);
        server.Comments = [Start(), Result("変更なし")];
        Assert.AreEqual("no_changes", (await server.Card()).Status.Detail);
    }

    [TestMethod]
    public async Task RejectedTargetDoesNotOverrideScheduledWork()
    {
        var server = new Server { Runs = [Run()], Jobs = [Job("select", "Codex target rejected", "completed")] };
        Assert.AreEqual("ineligible", (await server.Card()).Status.Detail);
        server.Issues = [Issue(comments: 2)];
        server.Comments = [Start(run: 9), Comment(12, $"### Codex の実行結果：変更なし\n\n[Actions 実行]({Url}/actions/runs/9/attempts/1)")];
        server.Runs = [Run(), Run(run: 9, manual: false)];
        var card = await server.Card();
        Assert.AreEqual(9L, card.Current!.Id);
        Assert.AreEqual("no_changes", card.Status.Detail);
        Assert.AreEqual(2, card.Runs.Count);
    }

    [TestMethod]
    public async Task CancelledWrongWorkflowAndReopen()
    {
        var server = new Server { Runs = [Run(conclusion: "cancelled")] };
        Assert.AreEqual("cancelled", (await server.Card()).Status.Detail);
        server.Runs = [Run(workflow: Workflow + "@main", conclusion: "cancelled")];
        Assert.AreEqual("cancelled", (await server.Card()).Status.Detail);
        server.Runs = [Run(workflow: Workflow + "@main-old")];
        Assert.IsNull((await server.Card()).Current);
        server.Runs = [Run(workflow: "another.yml")];
        Assert.IsNull((await server.Card()).Current);
        server.Runs = [Run(conclusion: "cancelled")];
        server.Pulls = [new { id = 4, number = 4, state = "open", draft = true, head = new { @ref = "codex/issue-1", repo = new { full_name = Repo } } }];
        Assert.AreEqual("draft", (await server.Card()).Status.Detail);
        server.Pulls = [new { id = 4, number = 4, state = "closed", merged_at = Time, head = new { @ref = "codex/issue-1", repo = new { full_name = Repo } } }];
        server.Events = [new { id = 88, issue = new { number = 1 }, @event = "reopened", created_at = Later }];
        var card = await server.Card();
        Assert.AreEqual("reopened", card.Status.Detail);
        Assert.IsNull(card.Current);
        Assert.AreEqual($"{Url}/pull/4", card.Pulls.Single().Link.ToString());
    }

    [TestMethod]
    public async Task MissingEvidenceCannotEnableExecution()
    {
        var server = new Server { Issues = [Issue(comments: 1)], Comments = [Start()] };
        Assert.AreEqual("incomplete", (await server.Card()).Status.Detail);
        server.Runs = [Run(conclusion: null)];
        server.Jobs = [Job("Codex issue #1", "Run Codex with ChatGPT login")];
        Assert.AreEqual("unknown", (await server.Card()).Status.Detail);
        server.Issues = [Issue(comments: 0, held: true)];
        server.Comments = [];
        server.Runs = [];
        Assert.AreEqual("held", (await server.Card()).Status.Detail);
        server.Runs = [Run()];
        server.Jobs = [];
        Assert.AreEqual("unknown", (await server.Card()).Status.Detail);
        server.Issues = [Issue(comments: 1)];
        Assert.AreEqual(ReadStatus.Incomplete, (await server.Reader().RefreshAsync()).Status);
    }

    [TestMethod]
    public async Task ShortPageFollowsNextUsingLocalPath()
    {
        var server = new Server { Extra = [Issue(2)], Link = "<https://other.invalid/foo?page=2>; rel=\"next\"" };
        var full = await server.Reader().RefreshAsync();
        Assert.AreEqual(2, full.Data!.Cards.Count);
        server.Link = "<https://other.invalid/?page=4>; rel=\"next\"";
        Assert.AreEqual(ReadStatus.Incomplete, (await server.Reader().RefreshAsync()).Status);
        server.Link = "<https://other.invalid/?page=2>; rel=\"next\"";
        server.Extra = [];
        Assert.AreEqual(ReadStatus.Incomplete, (await server.Reader().RefreshAsync()).Status);
    }

    [TestMethod]
    public async Task DependenciesKeepClosedButOnlyOpenCanBlock()
    {
        var server = new Server { Issues = [Issue(blocked: 1, total: 2)], Blockers = [Issue(2), Issue(3, state: "closed")] };
        var card = await server.Card();
        Assert.AreEqual(2, card.BlockedBy.Single());
        Assert.AreEqual(3, card.ClosedDependencies.Single());
        Assert.AreEqual("blocked", card.Status.Detail);
        server.Issues = [Issue(total: 2)];
        Assert.AreEqual("incomplete", (await server.Card()).Status.Detail);
        server.Blockers = [Issue(2, state: "closed"), Issue(3, state: "closed")];
        var closed = await server.Card();
        Assert.AreEqual(2, closed.ClosedDependencies.Count);
        Assert.IsTrue(closed.Status.CanRequest);
    }

    [TestMethod]
    public async Task DiscussionLimitIsTheWorkerJsonUtf16Length()
    {
        const string skeleton = "{\"discussion\":[{\"author\":\"human\",\"answer\":\"\"}]}";
        var text = new string('答', 32000 - skeleton.Length - 4) + "\n\"";
        var server = new Server { Issues = [Issue(comments: 1)], Comments = [Comment(31, text, trusted: true)] };
        Assert.IsTrue((await server.Card()).Status.CanRequest);
        server.Comments = [Comment(31, text + "1", trusted: true)];
        Assert.AreEqual("oversized", (await server.Card()).Status.Reason);
        server.Comments = [Comment(31, new string('a', 32001))];
        Assert.IsTrue((await server.Card()).Status.CanRequest);
    }

    [TestMethod]
    public async Task ClaimWithoutMatchingRunCannotBecomeReadyOnAnotherDevice()
    {
        var server = new Server { Issues = [Issue(comments: 1)], Comments = [Claim()] };
        var missing = await server.Card();
        Assert.AreEqual("incomplete", missing.Status.Reason);
        Assert.IsFalse(missing.Status.CanRequest);
        server.Runs = [Run(11)];
        Assert.IsFalse((await server.Card()).Facts.Complete);
        server.Runs = [Run(manual: false)];
        Assert.IsFalse((await server.Card()).Facts.Complete);
        server.Runs = [Run()];
        server.Comments = [Comment(10, $"<!-- codex-request:v1:1:{Id[..^1]}d:10:1 -->")];
        Assert.IsFalse((await server.Card()).Facts.Complete);
        server.Comments = [Claim()];
        var resolved = await server.Card();
        Assert.IsTrue(resolved.Facts.Complete);
        Assert.AreEqual("unknown", resolved.Status.Reason);
        server.Issues = [Issue(comments: 3)];
        server.Comments = [Claim(), Start(), Result("変更なし")];
        Assert.AreEqual("no_changes", (await server.Card()).Status.Detail);
    }

    [TestMethod]
    public async Task InvalidClaimsCannotBeIgnored()
    {
        var server = new Server { Issues = [Issue(comments: 1)], Comments = [Comment(10, "<!-- codex-request:v1:broken -->")] };
        Assert.IsFalse((await server.Card()).Status.CanRequest);
        var marker = $"<!-- codex-request:v1:1:{Id}:11:1 -->";
        server.Comments = [Comment(10, marker, edited: true)];
        Assert.IsFalse((await server.Card()).Status.CanRequest);
        server.Issues = [Issue(comments: 2)];
        server.Comments = [Claim(), Comment(11, marker)];
        Assert.IsFalse((await server.Card()).Status.CanRequest);
    }

    [TestMethod]
    public async Task ReopenCannotHidePendingRequestsOrNewBatchStarts()
    {
        var server = new Server { Runs = [Run(conclusion: null)],
            Events = [new { id = 88, issue = new { number = 1 }, @event = "reopened", created_at = Later }],
            Jobs = [new { id = 7, run_id = 10, name = "select", status = "queued" }] };
        Assert.AreEqual("queued", (await server.Card()).Status.Detail);
        server.Issues = [Issue(comments: 1, held: true)];
        server.Runs = [Run(conclusion: null, manual: false)];
        server.Comments = [Comment(11, $"Codex execution started; this issue is on hold pending its result. Run: {Url}/actions/runs/10/attempts/1",
            created: "2026-01-03T00:00:00Z")];
        server.Jobs = [Job("Codex issue #1", "Run Codex with ChatGPT login")];
        Assert.AreEqual("implementing", (await server.Card()).Status.Detail);
    }

    [TestMethod]
    public async Task RecheckNeedsCompletedRunIntactHistoryAndNoPendingRequest()
    {
        var result = Result("要件確認待ち", marker: $"\n\n<!-- codex-clarify:v1:10:1:99:{new string('a', 64)} -->");
        var reply = Comment(15, "新しい回答", trusted: true);
        var server = new Server
        {
            Issues = [Issue(comments: 4, held: true)], Runs = [Run(manual: false)],
            Comments = [Start(), result, Comment(13, "Codex execution started; this issue is on hold", edited: true), reply],
            Events = [new { id = 99, issue = new { number = 1 }, @event = "labeled", created_at = Time,
                actor = Bot, label = new { name = "ai-needs-review" } }]
        };
        Assert.IsFalse((await server.Card()).Status.CanRequest);
        server.Issues = [Issue(comments: 5, held: true)];
        server.Comments = [Start(), result,
            Comment(13, $"Codex execution started; this issue is on hold pending its result. Run: {Url}/actions/runs/11/attempts/1"),
            Comment(14, $"### Codex の実行結果：回答の再評価待ち\n\n[Actions 実行]({Url}/actions/runs/11/attempts/1)\n\n<!-- codex-recheck:v1:11:12:- -->"),
            reply];
        server.Runs = [Run(manual: false), Run(11, manual: false, conclusion: null)];
        Assert.IsFalse((await server.Card()).Status.CanRequest);
        server.Runs = [Run(manual: false), Run(11, manual: false)];
        Assert.IsTrue((await server.Card()).Status.CanRequest);
        server.Issues = [Issue(comments: 3, held: true)];
        server.Comments = [Start(run: 11),
            Comment(12, $"### Codex の実行結果：要件確認待ち\n\n### Questions\n\n- 日時は?\n\n[Actions 実行]({Url}/actions/runs/11/attempts/1)\n\n<!-- codex-clarify:v1:11:1:99:{new string('b', 64)} -->"),
            reply];
        server.Runs = [Run(conclusion: null), Run(11, manual: false)];
        var pending = await server.Card();
        Assert.AreEqual(10L, pending.Current!.Id);
        Assert.IsFalse(pending.Status.CanRequest);
    }

    [TestMethod]
    public async Task FreshAnswersRequireVerifiedHoldAndQuestion()
    {
        var result = Result("要件確認待ち", marker: $"\n\n<!-- codex-clarify:v1:10:1:99:{new string('a', 64)} -->");
        var server = new Server
        {
            Issues = [Issue(comments: 4, held: true)], Runs = [Run()],
            Comments = [Claim(), Start(), result, Comment(13, "明日", trusted: true)]
        };
        Assert.AreEqual("question", (await server.Card()).Status.Detail);
        server.Events = [new { id = 99, issue = new { number = 1 }, @event = "labeled", created_at = Time,
            actor = Bot, label = new { name = "ai-needs-review" } }];
        var answered = await server.Card();
        Assert.AreEqual("answered", answered.Status.Detail);
        Assert.IsTrue(answered.Status.CanRequest);
        Assert.AreEqual(answered.Current!.ResultLink, answered.Current.QuestionLink);
        server.Issues = [Issue(comments: 3, held: true)];
        server.Comments = [Claim(), Start(), result];
        Assert.AreEqual("answered", (await server.Card()).Status.Detail);
        Assert.AreEqual(1, server.Edits);
    }
}
