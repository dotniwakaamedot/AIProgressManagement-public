using System.Globalization;
using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.GitHub;

public sealed partial class GitHubCliClient
{
    public Task<ApiRead<RepositoryActivity>> GetActivityAsync(RepositoryKey repository,
        CancellationToken cancellationToken) => ReadAsync(repository, async token =>
    {
        var runs = new Dictionary<long, WorkflowRun>();
        foreach (var status in new[] { "requested", "waiting", "pending", "queued", "in_progress" })
        {
            var path = $"repos/{repository.Repository}/actions/runs?status={status}";
            foreach (var row in await PagesAsync(path, "workflow_runs", token))
            {
                var run = ParseRun(row);
                // 検索中に別の状態へ移った同一 Run は最後の観測を使用する。
                runs[run.Id] = run;
            }
        }
        var result = new List<WorkflowRun>();
        foreach (var run in runs.Values)
            result.Add(await WithJobsAsync(repository, run, token));
        return new RepositoryActivity(repository, result);
    }, cancellationToken);

    public Task<ApiRead<WorkflowRun>> GetRunAsync(RepositoryKey repository, long runId,
        CancellationToken cancellationToken) => ReadAsync(repository, async token =>
    {
        if (runId <= 0)
            throw new ApiFailure(ReadStatus.ApiError);
        var run = ParseRun(await RequestAsync($"repos/{repository.Repository}/actions/runs/{runId}", token));
        if (run.Id != runId)
            throw new ApiFailure(ReadStatus.Incomplete);
        return await WithJobsAsync(repository, run, token);
    }, cancellationToken);

    public Task<ApiRead<IReadOnlyList<WorkflowRun>>> FindRunCandidatesAsync(WorkflowTarget target,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<WorkflowRun>>(target.Repository, async token =>
    {
        if (fromUtc >= toUtc)
            throw new ApiFailure(ReadStatus.ApiError);

        static string Stamp(DateTimeOffset value) =>
            value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        // API の検索は秒単位・両端を含む。応答を元の半開区間に絞り込む。
        var range = Uri.EscapeDataString($"{Stamp(fromUtc)}..{Stamp(toUtc)}");
        var path = $"{WorkflowEndpoint(target)}/runs?event=workflow_dispatch&created={range}";
        var candidates = new List<WorkflowRun>();
        foreach (var row in await PagesAsync(path, "workflow_runs", token))
        {
            var run = ParseRun(row);
            if (string.IsNullOrEmpty(run.Ref))
                throw new ApiFailure(ReadStatus.Incomplete);
            if (Required(row, "event") == "workflow_dispatch" && run.Workflow == target.Workflow &&
                run.Ref == target.Ref && run.CreatedAtUtc >= fromUtc && run.CreatedAtUtc < toUtc)
                candidates.Add(await WithJobsAsync(target.Repository, run, token));
        }
        return candidates;
    }, cancellationToken);

    public Task<ApiRead<RunnerSummary>> GetRunnersAsync(RepositoryKey repository,
        CancellationToken cancellationToken) => ReadAsync(repository, async token =>
    {
        var rows = await PagesAsync($"repos/{repository.Repository}/actions/runners", "runners", token);
        int online = 0, busy = 0;
        foreach (var row in rows)
        {
            switch (Required(row, "status"))
            {
                case "offline": break;
                case "online":
                    online++;
                    if (row.GetProperty("busy").GetBoolean())
                        busy++;
                    break;
                default: throw new ApiFailure(ReadStatus.Incomplete);
            }
        }
        return new RunnerSummary(online, busy);
    }, cancellationToken);

    private async Task<WorkflowRun> WithJobsAsync(RepositoryKey repository, WorkflowRun run, CancellationToken token)
    {
        var path = $"repos/{repository.Repository}/actions/runs/{run.Id}/jobs?filter=latest";
        var jobs = new List<WorkflowJob>();
        foreach (var row in await PagesAsync(path, "jobs", token))
        {
            if (row.GetProperty("run_id").GetInt64() != run.Id)
                throw new ApiFailure(ReadStatus.Incomplete);
            jobs.Add(new WorkflowJob(Id(row), Status(row), Conclusion(row)));
        }
        return run with { Jobs = jobs };
    }

    private async Task<IReadOnlyCollection<JsonElement>> PagesAsync(string path, string field, CancellationToken token,
        bool lookup = false)
    {
        var rows = new Dictionary<long, JsonElement>();
        int? expected = null;
        var separator = path.Contains('?') ? '&' : '?';
        for (int page = 1; ; page++)
        {
            JsonElement data;
            try
            {
                var url = $"{path}{separator}per_page=100&page={page}";
                data = lookup ? await LookupRequestAsync(url, token) : await RequestAsync(url, token);
            }
            catch (ApiFailure error) when (page > 1 && error.Status is ReadStatus.ApiError or ReadStatus.NotFound)
            {
                throw new ApiFailure(ReadStatus.Incomplete);
            }

            var total = data.GetProperty("total_count").GetInt32();
            expected ??= total;
            if (total < 0 || total != expected || field == "workflow_runs" && total >= 1000)
                throw new ApiFailure(ReadStatus.Incomplete);

            var items = data.GetProperty(field);
            foreach (var item in items.EnumerateArray())
            {
                var id = Id(item);
                if (!rows.TryAdd(id, item) && !JsonElement.DeepEquals(rows[id], item))
                    throw new ApiFailure(ReadStatus.Incomplete);
            }

            // 件数変動・ページの重複で欠けた可能性があれば完全扱いしない。
            if (rows.Count == total)
                return rows.Values;
            if (items.GetArrayLength() != 100 || (long)page * 100 >= total)
                throw new ApiFailure(ReadStatus.Incomplete);
        }
    }

    private static WorkflowRun ParseRun(JsonElement row)
    {
        var path = Required(row, "path");
        var workflow = path.StartsWith(".github/workflows/", StringComparison.Ordinal)
            ? path[".github/workflows/".Length..] : path;
        var branch = row.GetProperty("head_branch").GetString() ?? "";
        return new(Id(row), workflow, branch, row.GetProperty("created_at").GetDateTimeOffset().ToUniversalTime(),
            Status(row), [], Conclusion(row));
    }

    private static long Id(JsonElement row) =>
        row.GetProperty("id").GetInt64() is > 0 and var id ? id : throw new ApiFailure(ReadStatus.Incomplete);

    private static string Required(JsonElement row, string property) =>
        row.GetProperty(property).GetString() is { Length: > 0 } s ? s : throw new ApiFailure(ReadStatus.Incomplete);

    private static string? Conclusion(JsonElement row) =>
        row.TryGetProperty("conclusion", out var value) ? value.GetString() : null;

    private static ActionStatus Status(JsonElement row) => Required(row, "status") switch
    {
        "requested" => ActionStatus.Requested,
        "queued" => ActionStatus.Queued,
        "waiting" => ActionStatus.Waiting,
        "pending" => ActionStatus.Pending,
        "in_progress" => ActionStatus.InProgress,
        "completed" => ActionStatus.Completed,
        _ => throw new ApiFailure(ReadStatus.Incomplete)
    };
}
