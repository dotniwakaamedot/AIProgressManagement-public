using System.Text.Json;
using System.Text.RegularExpressions;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.Read;

using static Fields;

internal static class Fields
{
    public static string Text(this JsonElement value, string key) =>
        value.GetProperty(key).GetString() ?? throw new JsonException();

    public static int Number(this JsonElement value, string key = "number") =>
        value.GetProperty(key).GetInt32() is > 0 and var n ? n : throw new JsonException();

    public static long Id(this JsonElement value, string key = "id") =>
        value.GetProperty(key).GetInt64() is > 0 and var id ? id : throw new JsonException();

    public static DateTimeOffset Created(this JsonElement value) => value.GetProperty("created_at").GetDateTimeOffset();

    public static bool Bot(this JsonElement user) => user.ValueKind == JsonValueKind.Object &&
        user.Text("type") == "Bot" && user.Text("login") == "github-actions[bot]";

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static int? CountOf(this JsonElement issue, string key, string field) =>
        issue.TryGetProperty(key, out var summary) && summary.ValueKind == JsonValueKind.Object &&
        summary.TryGetProperty(field, out var total) && total.ValueKind == JsonValueKind.Number &&
        total.TryGetInt32(out var count) && count >= 0 ? count : null;
}

/// <summary>1 インスタンスにつき設定済みの単一リポジトリ。ラベル変更・実行依頼は行わない。</summary>
public sealed partial class BoardReader
{
    private readonly RepositoryKey _repository;
    private readonly string _base;
    private readonly string _web;
    private readonly GitHubCliClient _client;
    private readonly object _gate = new();
    private long _generation;
    private BoardSnapshot? _last;

    public BoardReader(GitHubCliClient client, RepositoryKey repository)
    {
        if (!Same(repository.Host, "github.com") || !Regex.IsMatch(repository.Repository,
                @"\A[a-zA-Z0-9-]+/[a-zA-Z0-9._-]+\z") || repository.Repository.Contains("..") ||
            repository.Repository.EndsWith("/.", StringComparison.Ordinal))
            throw new ArgumentException("Invalid GitHub repository", nameof(repository));
        _repository = repository;
        _base = $"repos/{repository.Repository}";
        _web = $"https://github.com/{repository.Repository}";
        _client = client;
    }

    private sealed class Failed(ApiRead<KanbanResponse> read) : Exception
    {
        public ApiRead<KanbanResponse> Read => read;
    }

    private static JsonElement Require(ApiRead<KanbanResponse> read)
    {
        if (read.Status != ReadStatus.Complete) throw new Failed(read);
        return read.Data?.Root ?? throw new JsonException();
    }

    internal async Task<JsonElement> Get(string path, CancellationToken ct) =>
        Require(await _client.ReadKanbanAsync(_repository, path, ct));

    // 次ページの URL は外部から受け取らず再構築する。移動中の重複・総数変化は成功にしない。
    internal async Task<List<JsonElement>> Pages(string resource, CancellationToken ct, string? collection = null)
    {
        var items = new List<JsonElement>();
        var seen = new HashSet<string>();
        var separator = resource.Contains('?') ? '&' : '?';
        int? count = null;
        bool promised = false;
        for (var page = 1; ; page++)
        {
            var path = $"{_base}/{resource}{separator}per_page=100&page={page}";
            var read = await _client.ReadKanbanAsync(_repository, path, ct);
            var response = Require(read);
            var link = read.Data!.Link;
            if (collection != null)
            {
                count ??= response.GetProperty("total_count").GetInt32();
                if (count != response.GetProperty("total_count").GetInt32()) throw new JsonException();
                response = response.GetProperty(collection);
            }
            foreach (var item in response.EnumerateArray())
            {
                if (!seen.Add(resource == "branches" ? item.Text("name") : item.Id().ToString()))
                    throw new JsonException();
                items.Add(item);
            }
            var length = response.GetArrayLength();
            if (length > 100 || (length == 0 && promised)) throw new JsonException();
            promised = false;
            if (link != null)
            {
                foreach (var part in link.Split(','))
                {
                    var match = Regex.Match(part, """^\s*<([^>]+)>\s*;\s*rel="?(next|last|prev|first)"?\s*$""");
                    if (!match.Success) throw new JsonException();
                    if (match.Groups[2].Value != "next") continue;
                    var next = Regex.Match(match.Groups[1].Value, @"[?&]page=([0-9]+)(?:&|$)");
                    if (promised || !next.Success || next.Groups[1].Value != (page + 1).ToString() ||
                        length == 0 || items.Count >= count) throw new JsonException();
                    promised = true;
                }
                if (!promised) break;
            }
            else if (length < 100 || items.Count == count) break;
        }
        if (count.HasValue && count != items.Count) throw new JsonException();
        return items;
    }

    /// <summary>失敗時の Data は前回の表示用。時刻を維持し、すべてのカードの依頼を無効にする。</summary>
    public async Task<ApiRead<BoardSnapshot>> RefreshAsync(CancellationToken token = default)
    {
        long generation;
        lock (_gate) generation = ++_generation;
        ApiRead<BoardSnapshot> result;
        try
        {
            result = new(ReadStatus.Complete, await Load(token));
        }
        catch (Failed error)
        {
            var read = error.Read;
            result = new(read.Status, RetryAfterUtc: read.RetryAfterUtc)
                { HttpStatus = read.HttpStatus, Problem = read.Problem };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or
            InvalidOperationException or OverflowException or RegexMatchTimeoutException)
        {
            result = new(ReadStatus.Incomplete);
        }
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (generation != _generation) return new(ReadStatus.Incomplete);
            if (result.Status == ReadStatus.Complete) _last = result.Data;
            else if (_last != null)
                result = result with
                {
                    Data = _last with
                    {
                        Cards = _last.Cards.Select(card => card with
                            { Facts = card.Facts with { Complete = false } }).ToArray()
                    }
                };
            return result;
        }
    }

    private const string Workflow = "codex-issues.yml";
    private const string WorkflowPath = ".github/workflows/" + Workflow;

    private async Task<BoardSnapshot> Load(CancellationToken ct)
    {
        var user = await Get("user", ct);
        var login = user.Text("login");
        var repo = await Get(_base, ct);
        if (!Same(repo.Text("full_name"), _repository.Repository) ||
            !Regex.IsMatch(login, @"\A[A-Za-z0-9-]+\z")) throw new JsonException();
        var branch = repo.Text("default_branch");
        if (string.IsNullOrWhiteSpace(branch)) throw new JsonException();
        var permission = await Get($"{_base}/collaborators/{login}/permission", ct);
        var workflow = await Get($"{_base}/actions/workflows/{Workflow}", ct);
        if (workflow.Text("path") != WorkflowPath || !Same(permission.GetProperty("user").Text("login"), login))
            throw new JsonException();
        var workflowActive = workflow.Text("state") == "active";
        var authorized = user.Text("type") == "User" && workflowActive &&
            permission.Text("permission") is "write" or "maintain" or "admin";

        var issues = (await Pages("issues?state=all&sort=created&direction=asc", ct))
            .Where(issue => !issue.TryGetProperty("pull_request", out _)).ToArray();
        if (issues.Select(i => i.Number()).Distinct().Count() != issues.Length) throw new JsonException();
        var pulls = await Pages("pulls?state=all", ct);
        var branches = (await Pages("branches", ct)).Select(b => b.Text("name")).ToHashSet();
        var runs = await Pages($"actions/workflows/{Workflow}/runs", ct, "workflow_runs");
        var activity = ParseRuns(runs, workflow.Id(), branch);
        var comments = (await Pages("issues/comments?sort=created&direction=asc", ct))
            .ToLookup(c => c.Text("issue_url"), StringComparer.OrdinalIgnoreCase);
        var events = (await Pages("issues/events", ct)).ToLookup(e => e.GetProperty("issue").Number());

        var parents = new Dictionary<int, int>();
        var children = new Dictionary<int, int[]>();
        foreach (var issue in issues)
        {
            var number = issue.Number();
            if (!Same(issue.Text("repository_url"), "https://api.github.com/" + _base)) throw new JsonException();
            if (issue.CountOf("sub_issues_summary", "total") is > 0 and var total)
            {
                var sub = (await Relations($"issues/{number}/sub_issues", ct)).Select(i => i.Number()).ToArray();
                if (sub.Length != total || sub.Any(n => !parents.TryAdd(n, number))) throw new JsonException();
                children[number] = sub;
            }
        }

        var cards = new List<IssueCard>();
        foreach (var issue in issues)
        {
            var number = issue.Number();
            var issueLabels = issue.GetProperty("labels").EnumerateArray()
                .Select(l => new BoardLabel(l.Id(), l.Text("name"), l.Text("color"))).ToArray();
            var labels = issueLabels.Select(l => l.Name).ToHashSet();
            var priority = labels.Contains("priority:high") ? "high" :
                !labels.Contains("priority:medium") && labels.Contains("priority:low") ? "low" : "medium";
            var count = issue.CountOf("issue_dependencies_summary", "blocked_by");
            var total = issue.CountOf("issue_dependencies_summary", "total_blocked_by");
            List<JsonElement> dependencies = total > 0 || count > 0
                ? await Relations($"issues/{number}/dependencies/blocked_by", ct) : [];
            var blockers = dependencies.Where(i => i.Text("state") == "open").Select(i => i.Number()).ToArray();
            var closed = dependencies.Where(i => i.Text("state") == "closed").Select(i => i.Number()).ToArray();
            var complete = issue.CountOf("sub_issues_summary", "total") != null &&
                count == blockers.Length && total == dependencies.Count && total == blockers.Length + closed.Length;
            var workBranch = $"codex/issue-{number}";
            var linked = Pulls(pulls, workBranch);
            var entries = comments[$"https://api.github.com/{_base}/issues/{number}"].OrderBy(c => c.Id()).ToArray();
            if (entries.Length != issue.GetProperty("comments").GetInt32()) throw new JsonException();
            var history = events[number].OrderBy(e => e.Created()).ThenBy(e => e.Id()).ToArray();
            var reopened = history.LastOrDefault(e => e.Text("event") == "reopened");
            DateTimeOffset? since = reopened.ValueKind == JsonValueKind.Object ? reopened.Created() : null;
            var records = Records(entries);
            var last = records.LastOrDefault();
            if (last != null && (since == null || entries.Single(c => c.Id() == last.Comment).Created() > since) &&
                (!activity.TryGetValue(last.Run, out var origin) || origin.Attempt < last.Attempt ||
                 (origin.Target != null && origin.Target != number))) complete = false;
            var evidence = await Evidence(number, records, entries, activity, since, ct);
            var current = evidence.FirstOrDefault(r => r.Current);
            var held = labels.Contains("ai-needs-review");
            var body = issue.GetProperty("body").GetString() ?? "";
            var oversized = Oversized(entries);
            complete &= ValidClaims(number, entries, activity);
            var recheck = complete && !oversized && held && current is { Result: "question", State: "success" } &&
                await Answered(number, body, entries, history, records, current, activity, ct);
            var facts = new CardFacts(issue.Text("state"), current?.State ?? "none", current?.Result ?? "none",
                linked.FirstOrDefault()?.State ?? "none", labels.Contains("ai-ready"), complete, authorized,
                children.ContainsKey(number), blockers.Length > 0, held, recheck, branches.Contains(workBranch),
                since != null, oversized);
            cards.Add(new(number, issue.Text("title"), body, priority,
                parents.TryGetValue(number, out var parent) ? parent : null, children.GetValueOrDefault(number) ?? [],
                blockers, closed, facts, evidence, linked) { Labels = issueLabels, WorkflowActive = workflowActive });
        }
        return new(_repository, branch, login, DateTimeOffset.UtcNow, cards);
    }

    private async Task<List<JsonElement>> Relations(string resource, CancellationToken ct)
    {
        var items = await Pages(resource, ct);
        if (items.Any(i => !Same(i.Text("repository_url"), "https://api.github.com/" + _base)))
            throw new JsonException();
        return items;
    }

    private Pull[] Pulls(List<JsonElement> pulls, string branch)
    {
        var related = new List<Pull>();
        foreach (var pr in pulls)
        {
            var head = pr.GetProperty("head");
            if (head.Text("ref") != branch ||
                !Same(head.GetProperty("repo").Text("full_name"), _repository.Repository)) continue;
            var state = pr.Text("state") switch
            {
                "open" => pr.GetProperty("draft").GetBoolean() ? "draft" : "open",
                "closed" => pr.GetProperty("merged_at").ValueKind == JsonValueKind.Null ? "closed" : "merged",
                _ => throw new JsonException()
            };
            related.Add(new(pr.Number(), state, new($"{_web}/pull/{pr.Number()}")));
        }
        return related.OrderByDescending(p => p.State is "open" or "draft").ThenByDescending(p => p.Number).ToArray();
    }
}
