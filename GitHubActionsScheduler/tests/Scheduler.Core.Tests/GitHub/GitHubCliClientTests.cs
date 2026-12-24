using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Scheduler.Core.Tests.GitHub;

[TestClass]
public sealed class GitHubCliClientTests
{
    private const string Host = "github.example.com";
    private const string Repo = "repos/Example/Project";
    private const string Workflow = Repo + "/actions/workflows/check.yml";
    private static readonly RepositoryKey Key = new(Host, "Example/Project");
    private static readonly WorkflowTarget Target = new(Key, "check.yml", "main");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T00:00:00Z");
    private static readonly string Gh = Path.GetFullPath("mock folder/gh.exe");

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ScheduleDefinition Schedule(string inputs = "{}", WorkflowTarget? target = null) =>
        new("a", "check", true, target ?? Target, new IntervalSchedule(15), false,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(inputs)!);

    private static (int, string) Http(int status, string body = "{}", string headers = "") =>
        (status >= 400 ? 1 : 0, $"HTTP/2.0 {status} Example\n{headers}\r\n{body}");

    private static (int, string) Ok(object body) => Http(200, JsonSerializer.Serialize(body));

    private static GitHubCliClient Client(Func<string, (int, string)> get) =>
        new(Gh, Host, (command, input, token) =>
        {
            Assert.IsNull(input);
            var args = command.ArgumentList;
            Assert.AreEqual("GET", args[args.IndexOf("--method") + 1]);
            Assert.AreEqual(Host, args[args.IndexOf("--hostname") + 1]);
            return Task.FromResult(get(args[^1]));
        }, new Clock());

    [TestMethod]
    public async Task OnlyTheFailedDefinitionGetIsRetriedAfterTemporaryServerError()
    {
        int metadata = 0, contents = 0;
        var client = Client(path =>
        {
            if (path == Repo)
            {
                metadata++;
                return Ok(new { full_name = "Example/Project", default_branch = "main" });
            }
            Assert.AreEqual(Repo + "/contents/.github/workflows/check.yml?ref=main", path);
            if (++contents == 1) return Http(502);
            return Ok(new { encoding = "base64", path = ".github/workflows/check.yml",
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes("on:\n  workflow_dispatch:\n  schedule: []")) });
        });
        var result = await client.GetDispatchFormAsync(Target, default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        Assert.IsTrue(result.Data!.CanDispatch && result.Data.Scheduled);
        Assert.AreEqual(0, result.Data.Inputs.Count);
        Assert.AreEqual(1, metadata);
        Assert.AreEqual(2, contents);
    }

    [DataTestMethod]
    [DataRow(503, 2)]
    [DataRow(401, 1)]
    [DataRow(403, 1)]
    [DataRow(404, 1)]
    [DataRow(429, 1)]
    public async Task LookupReportsHttpStatusWithoutRetryingAccessErrors(int status, int expectedCalls)
    {
        int calls = 0;
        var client = Client(_ => { calls++; return Http(status, "sensitive"); });
        var result = await client.GetDispatchFormAsync(Target, default);
        Assert.AreEqual(expectedCalls, calls);
        Assert.AreEqual(status, result.HttpStatus);
        Assert.IsNull(result.Data);
        Assert.IsFalse(result.ToString().Contains("sensitive"));
    }

    [TestMethod]
    public async Task CliErrorClassificationDrainsLongErrorsButNeverRetriesUnknownFailures()
    {
        using var network = new MemoryStream(Encoding.UTF8.GetBytes("TLS handshake timeout" + new string('x', 100000)));
        Assert.IsTrue(await GitHubCliClient.DrainErrorAsync(network, default));
        Assert.AreEqual(network.Length, network.Position);
        using var other = new MemoryStream(Encoding.UTF8.GetBytes("auth login"));
        Assert.IsFalse(await GitHubCliClient.DrainErrorAsync(other, default));
        int calls = 0;
        var client = Client(_ => { calls++; return (1, ""); });
        var result = await client.GetDispatchFormAsync(Target, default);
        Assert.AreEqual(ReadProblem.NoResponse, result.Problem);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task ScheduleLookupReadsActiveWorkflowsDefaultBranchAndPagedRefs()
    {
        var client = Client(path => path switch
        {
            Repo => Ok(new { full_name = "Example/Project", default_branch = "main" }),
            Repo + "/actions/workflows?per_page=100&page=1" => Ok(new { total_count = 3, workflows = new[]
            {
                new { id = 1, name = "Check", path = ".github/workflows/check.yml", state = "active" },
                new { id = 2, name = "Other", path = ".github/workflows/other.yml", state = "disabled_manually" },
                new { id = 3, name = "Dynamic", path = "dynamic/abc", state = "active" }
            }}),
            Repo + "/branches?per_page=100&page=1" => Ok(Enumerable.Range(1, 100).Select(i => new { name = $"b{i}" })),
            Repo + "/branches?per_page=100&page=2" => Ok(new[] { new { name = "main" } }),
            Repo + "/tags?per_page=100&page=1" => Ok(new[] { new { name = "v1" } }),
            _ => throw new AssertFailedException(path)
        });
        var result = await client.GetScheduleOptionsAsync(Key, default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        Assert.AreEqual("main", result.Data!.DefaultBranch);
        Assert.AreEqual(new WorkflowOption("check.yml", "Check"), result.Data.Workflows.Single());
        Assert.AreEqual(102, result.Data.References.Count);
        Assert.AreEqual(new RefOption("v1", true), result.Data.References.Last());
    }

    [TestMethod]
    public async Task InputsComeFromSelectedRefAndScheduleWarningFromDefaultBranch()
    {
        static (int, string) Yaml(string text) => Ok(new
        {
            path = ".github/workflows/check.yml", encoding = "base64",
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
        });
        var client = Client(path => path switch
        {
            Repo => Ok(new { full_name = "Example/Project", default_branch = "main" }),
            Repo + "/contents/.github/workflows/check.yml?ref=main" =>
                Yaml("on:\n  schedule:\n    - cron: '0 * * * *'\n  workflow_dispatch:"),
            Repo + "/contents/.github/workflows/check.yml?ref=release%2F1" =>
                Yaml("""
                    on:
                      workflow_dispatch:
                        inputs:
                          mode: {type: choice, options: [check, build], required: true}
                          flag: {type: boolean, default: false}
                          stage: {type: environment}
                    """),
            Repo + "/environments?per_page=100&page=1" =>
                Ok(new { total_count = 1, environments = new[] { new { id = 1, name = "test" } } }),
            _ => throw new AssertFailedException(path)
        });
        var result = await client.GetDispatchFormAsync(Target with { Ref = "release/1" }, default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        Assert.IsTrue(result.Data!.Scheduled && result.Data.CanDispatch);
        var fields = result.Data.Inputs;
        Assert.IsTrue(fields[0].Required && fields[1].HasDefault);
        CollectionAssert.AreEqual(new[] { "check", "build" }, fields[0].Options.ToArray());
        Assert.AreEqual("test", fields[2].Options.Single());
    }

    [TestMethod]
    public async Task ScheduleLookupStopsForUnapprovedHostOrFailedRead()
    {
        int calls = 0;
        var client = Client(path => { calls++; return Http(401); });
        Assert.AreEqual(ReadStatus.ApiError,
            (await client.GetScheduleOptionsAsync(Key with { Host = "other.com" }, default)).Status);
        Assert.AreEqual(ReadStatus.ApiError,
            (await client.GetDispatchFormAsync(Target with { Workflow = "../a.yml" }, default)).Status);
        Assert.AreEqual(ReadStatus.AuthError, (await client.GetScheduleOptionsAsync(Key, default)).Status);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task OwnRepositoriesIncludeAllPagesAndKeepOriginalNames()
    {
        var client = Client(path => path switch
        {
            "user" => Ok(new { login = "Example" }),
            "user/repos?affiliation=owner&sort=full_name&per_page=100&page=1" =>
                Ok(Enumerable.Range(1, 100).Select(i => new { full_name = $"Example/Repo{i}" })),
            "user/repos?affiliation=owner&sort=full_name&per_page=100&page=2" =>
                Ok(new[] { new { full_name = "Example/Zebra" } }),
            _ => throw new AssertFailedException(path)
        });
        var result = await client.ListRepositoriesAsync(Host.ToUpperInvariant(), "example", default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        Assert.AreEqual(101, result.Data!.Count);
        Assert.AreEqual("Zebra", result.Data.Last());
    }

    [DataTestMethod]
    [DataRow("Organization", "orgs/team/repos?type=all")]
    [DataRow("User", "users/team/repos?type=owner")]
    public async Task OwnerTypeSelectsRepositoryEndpoint(string type, string endpoint)
    {
        var client = Client(path => path switch
        {
            "user" => Ok(new { login = "me" }),
            "users/team" => Ok(new { type }),
            _ when path == endpoint + "&sort=full_name&per_page=100&page=1" =>
                Ok(new[] { new { full_name = "Team/Tools" }, new { full_name = "Team/app" } }),
            _ => throw new AssertFailedException(path)
        });
        var result = await client.ListRepositoriesAsync(Host, "team", default);
        CollectionAssert.AreEqual(new[] { "app", "Tools" }, result.Data!.ToArray());
    }

    [TestMethod]
    public async Task RepositoryLookupRejectsUnsafeInputAndStopsOnAuthFailure()
    {
        int calls = 0;
        var client = Client(path =>
        {
            calls++;
            Assert.AreEqual("user", path);
            return Http(401);
        });
        Assert.AreEqual(ReadStatus.ApiError, (await client.ListRepositoriesAsync("other.com", "me", default)).Status);
        Assert.AreEqual(ReadStatus.ApiError, (await client.ListRepositoriesAsync(Host, "../me", default)).Status);
        Assert.AreEqual(0, calls);
        Assert.AreEqual(ReadStatus.AuthError, (await client.ListRepositoriesAsync(Host, "me", default)).Status);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task RepositoryLookupNeverReturnsPartialOrWrongOwnerResults()
    {
        var client = Client(path => path == "user" ? Ok(new { login = "me" })
            : Ok(new[] { new { full_name = "me/good" }, new { full_name = "other/wrong" } }));
        var result = await client.ListRepositoriesAsync(Host, "me", default);
        Assert.AreEqual(ReadStatus.Incomplete, result.Status);
        Assert.IsNull(result.Data);
    }

    [TestMethod]
    public async Task PostOnlyPassesInputsThroughUtf8StdinAndReturnsLongRunId()
    {
        int calls = 0;
        const string sensitive = "疑似値-DO-NOT-LOG";
        var client = new GitHubCliClient(Gh, Host, (command, stdin, token) =>
        {
            calls++;
            Assert.IsFalse(command.UseShellExecute);
            Assert.IsTrue(command.RedirectStandardInput && command.RedirectStandardError);
            Assert.AreEqual(Gh, command.FileName);
            CollectionAssert.AreEqual(new[]
            {
                "api", "--hostname", Host, "--include", "--method", "POST",
                "--header", "Accept: application/vnd.github+json",
                "--header", "X-GitHub-Api-Version: 2026-03-10", Workflow + "/dispatches", "--input", "-"
            }, command.ArgumentList.ToArray());
            Assert.IsFalse(command.Environment.ContainsKey("GH_DEBUG"));
            var json = JsonElement.Parse(stdin!);
            Assert.AreEqual("main", json.GetProperty("ref").GetString());
            Assert.AreEqual(sensitive, json.GetProperty("inputs").GetProperty("mode").GetString());
            Assert.IsTrue(json.GetProperty("inputs").GetProperty("enabled").GetBoolean());
            return Task.FromResult(Ok(new { workflow_run_id = 5_000_000_001L }));
        });
        var result = await client.DispatchAsync(Schedule("""{"mode":"疑似値-DO-NOT-LOG","enabled":true}"""), default);
        Assert.AreEqual(new DispatchResponse(DispatchStatus.Accepted, 5_000_000_001L, DecisionReason.Accepted), result);
        Assert.AreEqual(1, calls);
    }

    [DataTestMethod]
    [DataRow(401, DispatchStatus.Rejected, DecisionReason.AuthenticationFailed)]
    [DataRow(403, DispatchStatus.Rejected, DecisionReason.PermissionDenied)]
    [DataRow(422, DispatchStatus.Rejected, DecisionReason.Rejected)]
    [DataRow(429, DispatchStatus.Rejected, DecisionReason.RateLimited)]
    [DataRow(200, DispatchStatus.Unknown, DecisionReason.MissingRunId)]
    [DataRow(204, DispatchStatus.Unknown, DecisionReason.MissingRunId)]
    [DataRow(500, DispatchStatus.Unknown, DecisionReason.ResponseLost)]
    [DataRow(0, DispatchStatus.Unknown, DecisionReason.ResponseLost)]
    [DataRow(-1, DispatchStatus.Unknown, DecisionReason.ResponseLost)]
    [DataRow(-2, DispatchStatus.Unknown, DecisionReason.ResponseLost)]
    public async Task MissingOrRejectedResponseNeverRetriesOrPublishesRawErrors(int status,
        DispatchStatus expected, DecisionReason reason)
    {
        int calls = 0;
        var client = new GitHubCliClient(Gh, Host, (command, stdin, token) =>
        {
            calls++;
            return status switch
            {
                0 => throw new IOException("sensitive"),
                -1 => throw new OperationCanceledException("sensitive"),
                -2 => Task.FromResult(Http(200, """{"workflow_run_id":1,"workflow_run_id":2}""")),
                _ => Task.FromResult(Http(status, """{"message":"sensitive"}"""))
            };
        }, new Clock());
        var result = await client.DispatchAsync(Schedule(), default);
        Assert.AreEqual(1, calls);
        Assert.AreEqual(new DispatchResponse(expected, Reason: reason,
            RetryAfterUtc: status == 429 ? Now.AddMinutes(1) : null), result);
    }

    [TestMethod]
    public async Task BadHostPathOrInputsCannotStartCli()
    {
        Assert.ThrowsException<ArgumentException>(() => new GitHubCliClient("gh", Host));
        var client = Client(_ => throw new AssertFailedException());
        foreach (var schedule in new[]
        {
            Schedule(target: Target with { Repository = Key with { Host = "other.example.com" } }),
            Schedule(target: Target with { Repository = Key with { Repository = "../other" } }),
            Schedule(target: Target with { Workflow = "../check.yml" }),
            Schedule(target: Target with { Ref = "test/../main" }),
            Schedule("""{"bad":["value"]}"""),
            Schedule(JsonSerializer.Serialize(Enumerable.Range(0, 26).ToDictionary(i => $"i{i}", i => i))),
            Schedule(JsonSerializer.Serialize(new { tooLong = new string('a', 65_536) }))
        })
        {
            Assert.AreEqual(DispatchStatus.Rejected, (await client.DispatchAsync(schedule, default)).Status);
        }
    }

    [TestMethod]
    public async Task ReadTimeoutFailsClosedAndCallerCancellationIsNotSuppressed()
    {
        var client = new GitHubCliClient(Gh, Host, async (command, input, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Ok(new { });
        }, timeout: TimeSpan.FromMilliseconds(100));
        var read = await client.GetActivityAsync(Key, default);
        Assert.AreEqual(ReadStatus.ApiError, read.Status);
        Assert.IsNull(read.Data);
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => client.GetActivityAsync(Key, new CancellationToken(true)));
    }

    [TestMethod]
    public async Task MissingCliIsAReadFailure()
    {
        var client = new GitHubCliClient(Path.Combine(AppContext.BaseDirectory,
            Guid.NewGuid().ToString("N"), "gh.exe"), Host);
        Assert.AreEqual(ReadStatus.ApiError, (await client.GetActivityAsync(Key, default)).Status);
    }

    [TestMethod]
    public async Task UnexpectedWorkflowContentsDoNotEscapeAsParserExceptions()
    {
        var malformed = await Diagnostics("on: [bad").DiagnoseAsync(Schedule(), default);
        Assert.AreEqual(ReadStatus.Incomplete, malformed.Status);
        Assert.IsNull(malformed.Data);
    }

    [DataTestMethod]
    [DataRow(401, ReadStatus.AuthError)]
    [DataRow(403, ReadStatus.PermissionDenied)]
    [DataRow(404, ReadStatus.NotFound)]
    [DataRow(503, ReadStatus.ApiError)]
    [DataRow(4, ReadStatus.AuthError)]
    public async Task GetFailuresAreClassified(int status, ReadStatus expected)
    {
        var client = Client(_ => status == 4 ? (4, "") : Http(status));
        var read = await client.GetActivityAsync(Key, default);
        Assert.AreEqual(expected, read.Status);
        Assert.IsNull(read.Data);
    }

    [TestMethod]
    public async Task PrimaryAndSecondaryRateLimitsSpecifyEarliestNextRead()
    {
        var reset = Now.AddHours(1).ToUnixTimeSeconds();
        foreach (var (code, headers, after) in new[]
        {
            (403, $"X-RateLimit-Remaining: 0\r\nX-RateLimit-Reset: {reset}\r\n", 3600),
            (429, "retry-after: 75\n", 75),
            (403, "", 60)
        })
        {
            var client = Client(_ => Http(code, """{"message":"secondary rate limit"}""", headers));
            var read = await client.GetActivityAsync(Key, default);
            Assert.AreEqual(ReadStatus.RateLimited, read.Status);
            Assert.AreEqual(Now.AddSeconds(after), read.RetryAfterUtc);
        }
    }

    private static object Run(long id, string status = "queued", string branch = "main",
        int minutes = 0, string eventName = "workflow_dispatch") =>
        new
        {
            id, status, path = ".github/workflows/check.yml", head_branch = branch,
            created_at = Now.AddMinutes(minutes), @event = eventName,
            conclusion = status == "completed" ? "success" : null
        };

    private static (int, string) Runs(params object[] runs) =>
        Ok(new { total_count = runs.Length, workflow_runs = runs });

    [TestMethod]
    public async Task AllStatusesAndPagesAreReadOncePerRunAndLatestJob()
    {
        var statuses = new HashSet<string>();
        int jobPages = 0;
        var client = Client(path =>
        {
            if (path.Contains("runs?status="))
            {
                var status = path.Split('=')[1].Split('&')[0];
                statuses.Add(status);
                return status switch
                {
                    "queued" => Ok(new { total_count = 101, workflow_runs = path.EndsWith("page=1")
                        ? Enumerable.Range(1, 100).Select(i => Run(i)).ToArray() : new[] { Run(101) } }),
                    "in_progress" => Runs(Run(1, "in_progress")),
                    _ => Runs()
                };
            }
            StringAssert.Contains(path, "/jobs?filter=latest&per_page=100&page=");
            jobPages++;
            if (path.Contains("runs/1/jobs"))
            {
                var ids = path.EndsWith("page=1") ? Enumerable.Range(1, 100) : [101];
                return Ok(new { total_count = 101, jobs = ids.Select(id => new { id, run_id = 1, status = "pending" }) });
            }
            return Ok(new { total_count = 0, jobs = Array.Empty<object>() });
        });

        var activity = await client.GetActivityAsync(Key, default);
        Assert.AreEqual(ReadStatus.Complete, activity.Status);
        var runs = activity.Data!.Runs;
        CollectionAssert.AreEquivalent(new[] { "requested", "waiting", "pending", "queued", "in_progress" },
            statuses.ToArray());
        Assert.AreEqual(101, runs.Count);
        Assert.AreEqual(102, jobPages);
        var first = runs.Single(r => r.Id == 1);
        Assert.AreEqual("check.yml", first.Workflow);
        Assert.AreEqual(ActionStatus.InProgress, first.Status);
        Assert.AreEqual(101, first.Jobs.Count);
        Assert.AreEqual(101, first.Jobs.Select(j => j.Id).Distinct().Count());
    }

    [DataTestMethod]
    [DataRow("limit")]
    [DataRow("second page")]
    [DataRow("short")]
    [DataRow("unknown run")]
    [DataRow("unknown job")]
    [DataRow("missing job")]
    [DataRow("malformed")]
    public async Task MissingOrUntrustedActivityNeverLooksEmpty(string fault)
    {
        var client = Client(path => fault switch
        {
            "limit" => Ok(new { total_count = 1000, workflow_runs = new[] { Run(1) } }),
            "second page" => path.EndsWith("page=1")
                ? Ok(new { total_count = 101, workflow_runs = Enumerable.Range(1, 100).Select(i => Run(i)) })
                : Http(503),
            "short" => Ok(new { total_count = 2, workflow_runs = new[] { Run(1) } }),
            "unknown run" => Runs(Run(1, "new")),
            "malformed" => Http(200, "{"),
            _ when path.Contains("/jobs") => Ok(new
            {
                total_count = fault == "missing job" ? 2 : 1,
                jobs = new[] { new { id = 1, run_id = 1, status = fault == "missing job" ? "queued" : "new" } }
            }),
            _ => Runs(Run(1))
        });
        var activity = await client.GetActivityAsync(Key, default);
        Assert.AreEqual(ReadStatus.Incomplete, activity.Status);
        Assert.IsNull(activity.Data);
    }

    [TestMethod]
    public async Task DuplicateJobsAreNotCountedTwiceAndRunIdIsVerified()
    {
        var job = new { run_id = 12, id = 88, status = "completed", conclusion = "success" };
        var client = Client(path => path.Contains("/jobs")
            ? Ok(new { total_count = 1, jobs = new[] { job, job } }) : Ok(Run(12, "completed")));
        var run = await client.GetRunAsync(Key, 12, default);
        Assert.AreEqual(ReadStatus.Complete, run.Status);
        Assert.AreEqual("success", run.Data!.Jobs.Single().Conclusion);
        Assert.AreEqual(ReadStatus.Incomplete, (await client.GetRunAsync(Key, 13, default)).Status);
    }

    [TestMethod]
    public async Task CandidateSearchIncludesFinishedDispatchesWithinHalfOpenWindowOnly()
    {
        var client = Client(path =>
        {
            if (path.Contains("/jobs"))
                return Ok(new { total_count = 0, jobs = Array.Empty<object>() });
            StringAssert.StartsWith(path, Workflow + "/runs?event=workflow_dispatch&created=");
            return Runs(Run(1, "completed"), Run(2, minutes: 1), Run(3, minutes: -1),
                Run(4, branch: "other"), Run(5, eventName: "push"));
        });
        var candidates = await client.FindRunCandidatesAsync(Target, Now, Now.AddMinutes(1), default);
        Assert.AreEqual(ReadStatus.Complete, candidates.Status);
        Assert.AreEqual(1L, candidates.Data!.Single().Id);
        Assert.AreEqual("success", candidates.Data!.Single().Conclusion);
    }

    [TestMethod]
    public async Task OptionalRunnerAccessIsIndependentOfActivity()
    {
        var client = Client(path => path.Contains("runners") ? Http(403) : Runs());
        Assert.AreEqual(ReadStatus.PermissionDenied, (await client.GetRunnersAsync(Key, default)).Status);
        Assert.AreEqual(ReadStatus.Complete, (await client.GetActivityAsync(Key, default)).Status);
        client = Client(_ => Ok(new
        {
            total_count = 3, runners = new[]
            {
                new { id = 1, status = "online", busy = true }, new { id = 2, status = "online", busy = false },
                new { id = 3, status = "offline", busy = false }
            }
        }));
        Assert.AreEqual(new RunnerSummary(2, 1), (await client.GetRunnersAsync(Key, default)).Data);
    }

    private const string Definition = """
        on:
          workflow_dispatch:
            inputs:
              mode:
                required: true
                type: choice
                options: [check, preview]
              count:
                type: number
                default: 1
                required: true
              enabled:
                type: boolean
        """;

    private static GitHubCliClient Diagnostics(string yaml = Definition, bool enabled = true, bool exists = true) =>
        Client(path => path switch
        {
            "user" => Ok(new { login = "tester" }),
            Repo => Ok(new { default_branch = "main", full_name = "example/project" }),
            Workflow => Ok(new { state = enabled ? "active" : "disabled_manually", path = ".github/workflows/check.yml" }),
            Repo + "/git/ref/heads/main" when exists => Ok(new { @ref = "refs/heads/main" }),
            Repo + "/git/ref/tags/test/1" when exists => Ok(new { @ref = "refs/tags/test/1" }),
            Repo + "/contents/.github/workflows/check.yml?ref=main" or
                Repo + "/contents/.github/workflows/check.yml?ref=test%2F1" => Ok(new
                {
                    path = ".github/workflows/check.yml", encoding = "base64",
                    content = Convert.ToBase64String(Encoding.UTF8.GetBytes(yaml))
                }),
            _ => Http(404)
        });

    [DataTestMethod]
    [DataRow("""{"mode":"preview","enabled":true}""", CheckStatus.Passed)]
    [DataRow("""{"mode":"preview","count":1}""", CheckStatus.Passed)]
    [DataRow("""{"mode":"other"}""", CheckStatus.Failed)]
    [DataRow("""{"mode":"check","enabled":"true"}""", CheckStatus.Failed)]
    [DataRow("""{"mode":"check","unknown":"x"}""", CheckStatus.Failed)]
    [DataRow("{}", CheckStatus.Failed)]
    public async Task ReadOnlyDiagnosisVerifiesInputsButNotDispatchPermission(string json, CheckStatus expected)
    {
        var result = await Diagnostics().DiagnoseAsync(Schedule(json), default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        Assert.AreEqual(new ConnectionReport(Host, "tester", "main", CheckStatus.Passed,
            CheckStatus.Passed, expected, CheckStatus.Unknown), result.Data);
    }

    [TestMethod]
    public async Task DiagnosisDistinguishesDisabledWorkflowMissingTriggerMissingRefAndTags()
    {
        foreach (var client in new[] { Diagnostics(enabled: false), Diagnostics("on: push") })
            Assert.AreEqual(CheckStatus.Failed, (await client.DiagnoseAsync(Schedule(), default)).Data!.WorkflowEnabled);
        var missing = await Diagnostics(exists: false).DiagnoseAsync(Schedule(), default);
        Assert.AreEqual(CheckStatus.Failed, missing.Data!.RefExists);
        var tag = await Diagnostics("on:\n  workflow_dispatch:\n").DiagnoseAsync(
            Schedule(target: Target with { Ref = "test/1" }), default);
        Assert.AreEqual(CheckStatus.Passed, tag.Data!.InputsValid);
    }
}
