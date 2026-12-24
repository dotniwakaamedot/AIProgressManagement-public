using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;

namespace Kanban.Dispatch.Tests;

[TestClass]
public sealed class DispatchTests
{
    private const string Repo = "demo/tasks";
    private const string Sensitive = "PrivateDiagnosticValue";
    private static readonly Guid Id = Guid.Parse("12345678-1234-4123-8123-123456789abc");
    private static readonly DispatchResponse Accepted = new(DispatchStatus.Accepted, 702, DecisionReason.Accepted);
    private string directory = null!;

    [TestInitialize]
    public void Setup() => directory = Directory.CreateTempSubdirectory("kanban-test-").FullName;

    [TestCleanup]
    public void Cleanup()
    {
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        Assert.AreEqual(temp, Path.GetDirectoryName(directory), true);
        StringAssert.StartsWith(Path.GetFileName(directory), "kanban-test-");
        Directory.Delete(directory, recursive: true);
    }

    private static JsonElement Row(long id, int attempt = 1, string? title = null, string? conclusion = null,
        string path = ".github/workflows/codex-issues.yml") =>
        JsonSerializer.SerializeToElement(new
        {
            id, path, @event = "workflow_dispatch",
            repository = new { full_name = Repo }, head_branch = "main",
            display_title = title ?? $"codex-targeted 42 {Id:D}", run_attempt = attempt,
            status = conclusion == null ? "queued" : "completed", conclusion
        });

    private static JsonElement Page(int count, params JsonElement[] rows) =>
        JsonSerializer.SerializeToElement(new { total_count = count, workflow_runs = rows });

    private static JsonElement ToApi(JsonElement c)
    {
        string? Field(string key, string? fallback = null) =>
            c.TryGetProperty(key, out var field) ? field.GetString() : fallback;
        return JsonSerializer.SerializeToElement(new
        {
            id = c.GetProperty("run_id"), run_attempt = c.GetProperty("attempt"),
            display_title = Field("title"), status = Field("status"), conclusion = Field("conclusion"),
            path = ".github/workflows/" + Field("workflow", "codex-issues.yml"),
            @event = Field("event", "workflow_dispatch"), head_branch = Field("ref", "main"),
            repository = new { full_name = Field("repository", Repo) }
        });
    }

    [TestMethod]
    public async Task SharedCasesVerifyPostCountAndRestart()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cases.json")));
        var cases = fixture.RootElement.GetProperty("dispatch");
        Assert.IsTrue(cases.GetArrayLength() >= 14);
        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("id").GetString()!;
            var input = item.GetProperty("input");
            var expected = item.GetProperty("expected");
            int issue = int.Parse(input.GetProperty("issue_number").GetString()!);
            var id = input.GetProperty("request_id").GetGuid();
            string path = Path.Combine(directory, name);
            int posts = 0;
            string? response = input.GetProperty("response").GetString();
            var candidates = input.GetProperty("candidates").EnumerateArray().Select(ToApi).ToArray();

            Task<DispatchResponse> Post(ScheduleDefinition _, CancellationToken token)
            {
                posts++;
                return Task.FromResult(response switch
                {
                    "accepted" => new DispatchResponse(DispatchStatus.Accepted, input.GetProperty("run_id").GetInt64()),
                    "rejected" => new DispatchResponse(DispatchStatus.Rejected, Reason: DecisionReason.PermissionDenied),
                    "missing_id" => new DispatchResponse(DispatchStatus.Unknown, Reason: DecisionReason.MissingRunId),
                    "lost" => throw new IOException(Sensitive),
                    _ => throw new InvalidOperationException()
                });
            }

            Task<RunLookup.Response> Get(string url, CancellationToken token)
            {
                if (input.TryGetProperty("complete", out var complete) && !complete.GetBoolean())
                    return Task.FromResult(new RunLookup.Response(Page(candidates.Length + 1, candidates)));
                return Task.FromResult(new RunLookup.Response(url.Contains("/actions/runs/")
                    ? candidates.Single(c => url.EndsWith("/" + c.GetProperty("id").GetInt64()))
                    : Page(candidates.Length, candidates)));
            }

            TargetedDispatcher Start() => new(Repo, "main", path, Post, Get, () => id);
            DispatchRequest result;
            if (response == "saved_only")
            {
                var journal = new RequestJournal(path);
                await journal.EditAsync(rows =>
                {
                    rows.Add(new(Repo, issue, "codex-issues.yml", "main", id, DateTimeOffset.UtcNow,
                        null, RequestState.Unknown, DecisionReason.Interrupted, null, [], null));
                    journal.Save(rows);
                    return Task.FromResult(true);
                }, default);
                result = (await Start().RecoverAsync()).Single();
            }
            else
            {
                if (response == "save_failed") File.WriteAllText(path, "occupied");
                result = await Start().RequestAsync(issue);
                if (input.TryGetProperty("clicks", out var clicks))
                    for (int n = 1; n < clicks.GetInt32(); n++)
                        Assert.AreEqual(id, (await Start().RequestAsync(issue)).RequestId, name);
                if (result.Pending) result = (await Start().RecoverAsync()).Single();
            }
            Assert.AreEqual(expected.GetProperty("posts").GetInt32(), posts, name);
            var state = Enum.Parse<RequestState>(expected.GetProperty("state").GetString()!.Replace("_", ""), true);
            Assert.AreEqual(state, result.State, name);
            Assert.AreEqual(expected.GetProperty("run_id").Deserialize<long?>(), result.RunId, name);
            Assert.AreEqual(expected.GetProperty("attempt").Deserialize<int?>(), result.Attempt, name);
            if (name == "refusal") Assert.AreEqual(DecisionReason.PermissionDenied, result.Reason);
            if (name == "lost") StringAssert.Contains(result.Guidance, "再送せず");
        }
    }

    [TestMethod]
    public async Task PersistsBeforePostAndSerializesTwoClients()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = new List<ScheduleDefinition>();
        async Task<DispatchResponse> Post(ScheduleDefinition schedule, CancellationToken token)
        {
            posts.Add(schedule);
            sent.TrySetResult();
            await release.Task;
            return Accepted;
        }

        TargetedDispatcher Start(string name) => new(name, "main", directory, Post,
            (_, _) => Task.FromResult(new RunLookup.Response(Row(702))), Guid.NewGuid);
        var first = Start(Repo).RequestAsync(42);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = Start("Demo/Tasks").RequestAsync(42);
        var stored = JsonSerializer.Deserialize<DispatchRequest[]>(
            File.ReadAllText(Path.Combine(directory, "requests.json")), SchedulerJson.Options)!.Single();
        release.SetResult();
        var results = await Task.WhenAll(first, next);
        Assert.AreEqual(Repo, stored.Repository);
        Assert.AreEqual(42, stored.IssueNumber);
        Assert.AreEqual(RequestState.Unknown, stored.State);
        Assert.IsNull(stored.LastCheckedUtc);
        Assert.IsTrue(results.All(r => r.RequestId == stored.RequestId && r.State == RequestState.Accepted &&
            r.RunId == 702 && r.Attempt == null));
        var payload = posts.Single();
        Assert.IsFalse(payload.Enabled);
        Assert.AreEqual(new WorkflowTarget(new("github.com", Repo), "codex-issues.yml", "main"), payload.Target);
        Assert.AreEqual(3, payload.Inputs.Count);
        Assert.AreEqual("targeted", payload.Inputs["mode"].GetString());
        Assert.AreEqual("42", payload.Inputs["issue_number"].GetString());
        Assert.AreEqual(stored.RequestId.ToString("D"), payload.Inputs["request_id"].GetString());
    }

    [TestMethod]
    public async Task FailedSecondSaveAndRawDiagnosticsCannotCauseResendOrLeak()
    {
        int posts = 0;
        var file = Path.Combine(directory, "requests.json");
        FileStream? held = null;
        Task<DispatchResponse> Post(ScheduleDefinition schedule, CancellationToken token)
        {
            posts++;
            held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Task.FromResult(Accepted);
        }
        TargetedDispatcher Start() => new(Repo, "main", directory, Post, (_, _) => throw new IOException(Sensitive),
            Guid.NewGuid);
        DispatchRequest sent;
        try { sent = await Start().RequestAsync(42); }
        finally { held?.Dispose(); }
        if (OperatingSystem.IsWindows()) Assert.AreEqual(RequestState.Unknown, sent.State);
        var recovered = (await Start().RecoverAsync()).Single();
        Assert.AreEqual(RequestState.Unknown, recovered.State);
        Assert.AreEqual(sent.RequestId, (await Start().RequestAsync(42)).RequestId);
        Assert.AreEqual(1, posts);
        Assert.IsFalse(File.ReadAllText(file).Contains(Sensitive));
        Assert.IsFalse(recovered.ToString().Contains(Sensitive));
        File.WriteAllText(file, Sensitive);
        Assert.AreEqual(RequestState.NotSent, (await Start().RequestAsync(42)).State);
        Assert.AreEqual(1, posts);
        var error = await Assert.ThrowsExceptionAsync<IOException>(() => Start().RecoverAsync());
        Assert.IsFalse(error.ToString().Contains(Sensitive));
    }

    [TestMethod]
    [DataRow("one-page", RequestState.Accepted)]
    [DataRow("two-pages", RequestState.Accepted)]
    [DataRow("extra-next", RequestState.Unknown)]
    [DataRow("missing-next", RequestState.Unknown)]
    public async Task GhHeadersMustAgreeWithPageCounts(string scenario, RequestState expected)
    {
        string repo = "demo/" + scenario;
        var cli = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "Kanban.Dispatch.FakeGh.exe" : "Kanban.Dispatch.FakeGh");
        var sender = new TargetedDispatcher(repo, "main", directory,
            (_, _) => Task.FromResult(new DispatchResponse(DispatchStatus.Unknown)),
            (_, _) => throw new InvalidOperationException(), () => Id);
        await sender.RequestAsync(42);
        var restarted = new TargetedDispatcher(repo, "main", cli, directory);
        var result = (await restarted.RecoverAsync()).Single();
        Assert.AreEqual(expected, result.State);
        Assert.AreEqual(expected == RequestState.Accepted ? 1L : (long?)null, result.RunId);
        Assert.AreEqual(Id, (await restarted.RequestAsync(42)).RequestId);
    }

    [TestMethod]
    public async Task UnknownIdRequiresCompleteUniquePagesAndExactEvent()
    {
        int posts = 0;
        var firstPage = Enumerable.Range(1, 100).Select(i => Row(i, title: "other")).ToArray();
        var last = Row(702);
        var calls = new List<string>();
        Task<RunLookup.Response> Get(string path, CancellationToken token)
        {
            calls.Add(path);
            bool first = path.EndsWith("page=1");
            return Task.FromResult(new RunLookup.Response(first ? Page(101, firstPage) : Page(101, last), first));
        }
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) => { posts++; throw new OperationCanceledException(Sensitive); }, Get, () => Id);
        var result = await client.RequestAsync(42);
        Assert.AreEqual(RequestState.Unknown, result.State);
        Assert.IsFalse(result.ToString().Contains(Sensitive));
        firstPage[0] = Row(1);
        Assert.AreEqual(RequestState.Unknown, (await client.ReconcileAsync(Id)).State);
        firstPage[0] = JsonElement.Parse(Row(1).GetRawText().Replace("workflow_dispatch", "schedule"));
        Assert.AreEqual(702L, (await client.ReconcileAsync(Id)).RunId);
        Assert.AreEqual(4, calls.Count);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WorkflowPathAllowsOnlyTheStoredBranchSuffix(bool known)
    {
        const string file = ".github/workflows/codex-issues.yml";
        string path = file;
        int posts = 0;
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) =>
            {
                posts++;
                return Task.FromResult(known ? Accepted : new DispatchResponse(DispatchStatus.Unknown));
            },
            (_, _) =>
            {
                var row = Row(702, path: path);
                return Task.FromResult(new RunLookup.Response(known ? row : Page(1, row)));
            }, () => Id);
        await client.RequestAsync(42);
        foreach (var invalid in new[] { file + "@other", file + "@main-old", file + "@main@main",
            file + ".bak@main", ".github/workflows/other.yml@main" })
        {
            path = invalid;
            var result = await client.ReconcileAsync(Id);
            Assert.AreEqual(RequestState.Unknown, result.State, path);
            Assert.AreEqual(known ? 702L : (long?)null, result.RunId, path);
        }
        path = file + "@main";
        var match = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Accepted, match.State);
        Assert.AreEqual(702L, match.RunId);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    public async Task KnownIdNeverReplacedAndPriorAttemptSurvivesRerun()
    {
        var current = Row(703);
        int posts = 0;
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) => { posts++; return Task.FromResult(Accepted); },
            (_, _) => Task.FromResult(new RunLookup.Response(current)), () => Id);
        await client.RequestAsync(42);
        var mismatch = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Unknown, mismatch.State);
        Assert.AreEqual(702L, mismatch.RunId);
        current = Row(702, conclusion: "cancelled");
        var cancelled = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Cancelled, cancelled.State);
        current = Row(702, 2);
        var rerun = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Rerun, rerun.State);
        Assert.IsFalse(await client.ConfirmReviewedAsync(Id, rerun.LastCheckedUtc));
        Assert.AreEqual(2, rerun.Attempts.Length);
        Assert.IsTrue(rerun.Attempts[0].Cancelled);
        Assert.IsFalse(rerun.Attempts[1].Cancelled);
        current = Row(702, 1);
        var stale = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Unknown, stale.State);
        Assert.IsFalse(await client.ConfirmReviewedAsync(Id, stale.LastCheckedUtc));
        Assert.AreEqual(2, stale.Attempt);
        Assert.AreEqual(Id, (await client.RequestAsync(42)).RequestId);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    public async Task FailedAttemptSurvivesConflictingConclusionAndLaterRerun()
    {
        var current = Row(702, conclusion: "failure");
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) => Task.FromResult(Accepted), (_, _) => Task.FromResult(new RunLookup.Response(current)), () => Id);
        await client.RequestAsync(42);
        var failed = await client.ReconcileAsync(Id);
        Assert.AreEqual(RunConclusion.Failure, failed.Attempts.Single().Conclusion);
        foreach (var conflict in new[] { "success", Sensitive })
        {
            current = Row(702, conclusion: conflict);
            var result = await client.ReconcileAsync(Id);
            Assert.AreEqual(RequestState.Unknown, result.State);
            Assert.AreEqual(RunConclusion.Failure, result.Attempts.Single().Conclusion);
            Assert.IsFalse(await client.ConfirmReviewedAsync(Id, result.LastCheckedUtc));
        }
        current = Row(702, attempt: 2, conclusion: "timed_out");
        var rerun = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Rerun, rerun.State);
        var history = (await client.HistoryAsync()).Single();
        Assert.AreEqual(RunConclusion.Failure, history.Attempts[0].Conclusion);
        Assert.AreEqual(RunConclusion.TimedOut, history.Attempts[1].Conclusion);
        Assert.IsFalse(File.ReadAllText(Path.Combine(directory, "requests.json")).Contains(Sensitive));
    }

    [TestMethod]
    public async Task FailedInitialLookupCannotReleaseKnownRun()
    {
        int posts = 0;
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) => { posts++; return Task.FromResult(Accepted); },
            (_, _) => throw new IOException(), Guid.NewGuid);
        var accepted = await client.RequestAsync(42);
        var pending = await client.ReconcileAsync(accepted.RequestId);
        Assert.AreEqual(RequestState.Unknown, pending.State);
        Assert.AreEqual(702L, pending.RunId);
        Assert.IsNull(pending.Attempt);
        Assert.IsFalse(await client.ConfirmReviewedAsync(pending.RequestId, pending.LastCheckedUtc));
        Assert.AreEqual(pending.RequestId, (await client.RequestAsync(42)).RequestId);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    public async Task ReviewedCompletionRequiresNewExplicitClickAndNewId()
    {
        int posts = 0;
        var current = Row(702);
        var client = new TargetedDispatcher(Repo, "main", directory,
            (_, _) => { posts++; return Task.FromResult(Accepted); },
            (_, _) => Task.FromResult(new RunLookup.Response(current)), () => posts == 0 ? Id : Guid.NewGuid());
        var accepted = await client.RequestAsync(42);
        Assert.IsFalse(await client.ConfirmReviewedAsync(Id, accepted.LastCheckedUtc));
        current = Row(702, conclusion: "success");
        var completed = await client.ReconcileAsync(Id);
        Assert.AreEqual(RequestState.Accepted, completed.State);
        Assert.IsTrue(await client.ConfirmReviewedAsync(Id, completed.LastCheckedUtc));
        Assert.AreEqual(0, (await client.RecoverAsync()).Length);
        Assert.AreEqual(1, posts);
        Assert.AreNotEqual(Id, (await client.RequestAsync(42)).RequestId);
        Assert.AreEqual(2, posts);
    }
}
