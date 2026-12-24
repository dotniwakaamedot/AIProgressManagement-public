using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.GitHub;

namespace Kanban.Read.Tests;

[TestClass]
public partial class LabelEditorTests
{
    private const string Ready = "ai-ready", Hold = "ai-needs-review";
    private const string Repo = "demo/tasks", Root = "repos/" + Repo;
    private const string Workflow = ".github/workflows/codex-issues.yml";

    // Simulate gh at the process boundary, including failure after GitHub has applied a write.
    private sealed partial class Server
    {
        public readonly Dictionary<long, string> Names = new()
        {
            [1] = Ready, [2] = Hold, [3] = "bug", [4] = "priority:high", [5] = "priority:low",
            [6] = "名前 #1", [7] = "priority:medium"
        };
        public readonly HashSet<long> Applied = [];
        public readonly List<string> Writes = [];
        public readonly List<bool> Eligible = [];
        public readonly Dictionary<long, string> Colors = [];
        public int LoseResponse, Attempt = 1, HoldId = 600, UserId = 11, IssueId = 50;
        public string Role = "write", Login = "tester", Status = "completed", Result = "個別テスト失敗";
        public bool NoStart, Branch, Pr, Deny, Manual, ReplaceHold;
        public Action? BeforeWrite;

        public LabelEditor Editor() => new(Client(), new("github.com", Repo));
        public GitHubCliClient Client() => new(Path.GetFullPath("mock-gh.exe"), "github.com",
            (cmd, bytes, token) =>
            {
                var path = cmd.ArgumentList[cmd.ArgumentList.IndexOf("--header") + 4];
                var method = cmd.ArgumentList[cmd.ArgumentList.IndexOf("--method") + 1];
                return Task.FromResult(method == "GET" ? Ok(Read(path.Split('?')[0])) :
                    Write(method, path, bytes == null ? default : JsonElement.Parse(bytes)));
            });

        private static (int, string) Ok(object body, int code = 200) =>
            (0, $"HTTP/2.0 {code} OK\r\n\r\n" + JsonSerializer.Serialize(body));

        private object Label(long id) => new { id, name = Names[id], color = Colors.GetValueOrDefault(id, "ff1122") };
        private const string Time = "2026-01-01T00:00:00Z";
        private static readonly object Bot = new { login = "github-actions[bot]", type = "Bot" };
        private object[] Comments()
        {
            if (NoStart) return [];
            const string link = "https://github.com/" + Repo + "/actions/runs/13/attempts/1";
            object Comment(int id, string body) => new
            {
                id, user = Bot, created_at = Time, updated_at = Time, issue_url = "https://api.github.com/" + Root + "/issues/8", body
            };
            var comments = new List<object> {
                Comment(81, "Codex execution started; this issue is on hold pending its result. Run: " + link),
                Comment(82, $"### Codex の実行結果：{Result}\n\n[Actions 実行]({link})")
            };
            if (Restart) comments.Add(Comment(83, "Codex execution started; this issue is on hold pending its result. Run: " +
                link.Replace("/13/", "/14/")));
            return comments.ToArray();
        }

        private object Read(string path)
        {
            var user = new { id = UserId, login = Login, type = "User" };
            return path switch
            {
                "user" => user,
                Root => new { id = 77, full_name = Repo, default_branch = "main" },
                Root + "/collaborators/tester/permission" => new
                    { user, permission = Role == "triage" ? "read" : Role, role_name = Role },
                Root + "/labels" => Names.Keys.Select(Label),
                Root + "/issues" => new[] { Read(Root + "/issues/8") },
                Root + "/issues/events" => Array.Empty<object>(),
                Root + "/issues/8" => new
                {
                    number = 8, id = IssueId, repository_url = "https://api.github.com/" + Root,
                    title = "文書", body = "", state = "open", sub_issues_summary = new { total = 0 },
                    issue_dependencies_summary = new { blocked_by = 0, total_blocked_by = 0 },
                    labels = Applied.Select(Label), comments = Comments().Length
                },
                Root + "/issues/8/events" => new[] { new { id = HoldId, @event = "labeled",
                    created_at = Time, label = Label(2), actor = Manual ? user : Bot } },
                Root + "/issues/8/comments" or Root + "/issues/comments" => Comments(),
                Root + "/branches" => Branches(),
                _ when path.StartsWith(Root + "/git/") => Git[path],
                Root + "/pulls" => Pr ? new[] { new { id = 45, number = 45, state = "closed", merged_at = (string?)null,
                    head = new { @ref = "codex/issue-8", repo = new { full_name = Repo } } } } : Array.Empty<object>(),
                Root + "/actions/workflows/codex-issues.yml" => new { id = 9, path = Workflow, state = "active" },
                Root + "/actions/workflows/codex-issues.yml/runs" => Runs(),
                Root + "/actions/runs/14/attempts/1/jobs" => new { total_count = 0, jobs = Array.Empty<object>() },
                _ => throw new AssertFailedException("Unexpected read " + path)
            };
        }

        private object Runs()
        {
            if (ReplaceHold) HoldId++;
            object Run(int id, string status) => new
            {
                id, repository = new { full_name = Repo }, workflow_id = 9, path = Workflow,
                @event = "schedule", head_branch = "main", display_title = "Codex issue worker",
                run_attempt = Attempt, created_at = Time, status, conclusion = status == "completed" ? "success" : null
            };
            object[] workflow_runs = Restart ? [Run(14, "in_progress"), Run(13, Status)] : [Run(13, Status)];
            return new { total_count = workflow_runs.Length, workflow_runs };
        }

        private (int, string) Write(string method, string path, JsonElement input)
        {
            Writes.Add($"{method} {path}");
            if (Deny) return (1, "HTTP/2.0 403 denied\r\n\r\n{}");
            BeforeWrite?.Invoke();
            long Id(string name) => Names.Single(x => x.Value == name).Key;
            (int, string) response;
            if (method == "POST" && path == Root + "/issues/8/labels")
            {
                Applied.UnionWith(input.GetProperty("labels").EnumerateArray().Select(x => Id(x.GetString()!)));
                response = Ok(Applied.Select(Label));
            }
            else if (method == "DELETE" && path.StartsWith(Root + "/issues/8/labels/"))
            {
                Assert.IsTrue(Applied.Remove(Id(Uri.UnescapeDataString(path.Split('/').Last()))));
                response = Ok(Applied.Select(Label));
            }
            else if (method == "POST" && path == Root + "/labels")
            {
                Names.Add(100, input.Text("name"));
                Colors[100] = input.Text("color");
                response = Ok(Label(100), 201);
            }
            else if (method == "PATCH" && path.StartsWith(Root + "/labels/"))
            {
                long id = Id(Uri.UnescapeDataString(path.Split('/').Last()));
                Names[id] = input.Text("new_name");
                Colors[id] = input.Text("color");
                response = Ok(Label(id));
            }
            else throw new AssertFailedException("Unexpected write " + method + " " + path);
            Eligible.Add(Applied.Contains(1) && !Applied.Contains(2));
            return Writes.Count == LoseResponse ? (1, "") : response;
        }
    }

    [TestMethod]
    public async Task MultipleLabelsAndPriorityPreserveOtherLabelsAndEnableLast()
    {
        var s = new Server();
        s.Applied.UnionWith([3, 4, 6, 7]);
        var editor = s.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.AreEqual(0, s.Writes.Count);
        Assert.IsTrue((await editor.SaveAsync(session, [1, 3, 5])).Success);
        Assert.IsTrue(s.Applied.SetEquals([1, 3, 5]));
        Assert.IsTrue(s.Writes.Contains($"DELETE {Root}/issues/8/labels/%E5%90%8D%E5%89%8D%20%231"));
        CollectionAssert.AreEqual(new[] { false, false, false, false, true }, s.Eligible);
        Assert.IsFalse((await editor.SaveAsync(session, [1, 3, 5])).Success);
        Assert.AreEqual(5, s.Writes.Count);
    }

    [TestMethod]
    public async Task RemovePermissionFirstEvenOnLostResponse()
    {
        foreach (int lost in new[] { 0, 1, 2 })
        {
            var s = new Server { LoseResponse = lost };
            s.Applied.UnionWith([1, 2]);
            var editor = s.Editor();
            var result = await editor.SaveAsync(await editor.OpenAsync(8, "tester"), []);
            Assert.AreEqual(lost == 0, result.Success, result.Message);
            Assert.AreEqual($"DELETE {Root}/issues/8/labels/{Ready}", s.Writes.First());
            Assert.AreEqual(lost == 1 ? 1 : 2, s.Writes.Count);
            Assert.IsTrue(s.Eligible.All(x => !x));
            Assert.AreEqual(lost == 1, s.Applied.Contains(2));
        }
    }

    [TestMethod]
    public async Task HoldReleaseRequiresIntactHistoryAndNoActiveWork()
    {
        foreach (var change in new Action<Server>[] {
            s => s.Status = "in_progress", s => s.Status = "queued", s => s.Attempt = 2, s => s.NoStart = true,
            s => s.Result = "要件確認待ち", s => s.Result = "未知", s => s.Branch = true, s => s.Pr = true,
            s => s.Manual = true, s => s.ReplaceHold = true })
        {
            var s = new Server();
            s.Applied.UnionWith([1, 2]);
            change(s);
            var editor = s.Editor();
            Assert.IsFalse((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [1])).Success);
            Assert.IsFalse((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [])).Success);
            Assert.AreEqual(0, s.Writes.Count);
        }
    }

    [TestMethod]
    public async Task RecheckIdentityPermissionsAndVersionBeforeWrite()
    {
        foreach (var change in new Action<Server>[] {
            s => s.Role = "unknown", s => s.Role = "triage", s => s.Login = "different",
            s => s.UserId++, s => s.IssueId++, s => s.HoldId++, s => s.Names[3] = "fixed",
            s => s.Applied.Add(6), s => s.Result = "変更なし" })
        {
            var s = new Server();
            s.Applied.UnionWith([1, 2]);
            var editor = s.Editor();
            var session = await editor.OpenAsync(8, "tester");
            change(s);
            Assert.IsFalse((await editor.SaveAsync(session, [1])).Success);
            Assert.AreEqual(0, s.Writes.Count);
        }
    }

    [TestMethod]
    public async Task ConcurrentHoldSurvivesAndStopsRemainingWrites()
    {
        var s = new Server();
        s.Applied.UnionWith([3, 4]);
        s.BeforeWrite = () => s.Applied.Add(2);
        var editor = s.Editor();
        Assert.IsFalse((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [1, 5])).Success);
        Assert.IsTrue(s.Applied.Contains(2));
        Assert.IsFalse(s.Applied.Contains(1));
        Assert.AreEqual(1, s.Writes.Count);
    }

    [TestMethod]
    public async Task TriageCanOnlyPerformOrdinaryChangesAndDeniedWritesStop()
    {
        var s = new Server { Role = "triage" };
        var editor = s.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [1])).Success);
        Assert.IsFalse((await editor.ManageAsync(session, 3, "fixed", "ff1234")).Success);
        Assert.AreEqual(0, s.Writes.Count);
        Assert.IsTrue((await editor.SaveAsync(session, [3])).Success);
        s.Applied.Add(2);
        session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [3])).Success);
        Assert.IsTrue((await editor.SaveAsync(session, [2])).Success);
        s.Role = "read";
        Assert.IsFalse((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [2, 3])).Success);
        Assert.AreEqual(2, s.Writes.Count);
        s.Role = "admin";
        s.Deny = true;
        Assert.IsFalse((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [2, 3, 1])).Success);
        Assert.AreEqual(3, s.Writes.Count);
    }

    [TestMethod]
    public async Task PartialAdditionNeverEnablesExecutionEarly()
    {
        var s = new Server { LoseResponse = 1 };
        var editor = s.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [1, 3, 5])).Success);
        Assert.IsTrue(s.Applied.SetEquals([3, 5]));
        Assert.AreEqual(1, s.Writes.Count);
        Assert.IsTrue((await editor.SaveAsync(await editor.OpenAsync(8, "tester"), [1, 3, 5])).Success);
        CollectionAssert.AreEqual(new[] { false, true }, s.Eligible);
    }

    [TestMethod]
    public async Task ReentrantSaveIsBlockedEvenWithAnotherOperation()
    {
        var s = new Server();
        var editor = s.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Task<LabelResult>? duplicate = null;
        s.BeforeWrite = () =>
        {
            s.BeforeWrite = null;
            duplicate = editor.ManageAsync(session, null, "second", "ff0000");
        };
        Assert.IsTrue((await editor.SaveAsync(session, [3])).Success);
        Assert.IsFalse((await duplicate!).Success);
        Assert.AreEqual(1, s.Writes.Count);
    }

    [TestMethod]
    public async Task ManagementSeparatesCreationAndColorFromProtectedRenames()
    {
        var s = new Server { Role = "maintain" };
        s.Applied.Add(3);
        var editor = s.Editor();
        var session = await editor.OpenAsync(8, "tester");
        foreach (long id in new long[] { 1, 2, 4, 5, 7 })
        {
            Assert.IsFalse((await editor.ManageAsync(session, id, "other", "ae0123")).Success);
            Assert.IsFalse((await editor.ManageAsync(session, id, s.Names[id].ToUpperInvariant(), "ae0123")).Success);
            string name = s.Names[id];
            s.Names.Remove(id);
            var absent = await editor.OpenAsync(8, "tester");
            Assert.IsFalse((await editor.ManageAsync(absent, 3, name, "ae0123")).Success);
            s.Names[id] = name;
        }
        Assert.AreEqual(0, s.Writes.Count);
        Assert.IsTrue((await editor.ManageAsync(session, null, "新規", "C0FFEE")).Success);
        Assert.IsTrue((await editor.ManageAsync(await editor.OpenAsync(8, "tester"), 3, "修正", "a10000")).Success);
        Assert.IsTrue((await editor.ManageAsync(await editor.OpenAsync(8, "tester"), 1, Ready, "aaffff")).Success);
        Assert.AreEqual("aaffff", s.Colors[1]);
        Assert.IsTrue(s.Applied.SetEquals([3]));
    }
}
