using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Kanban.Dispatch;

// Scheduler の WorkflowRun には display_title と run_attempt がないので照合専用に取得する。
internal sealed class RunLookup(Func<string, CancellationToken, Task<RunLookup.Response>> get)
{
    internal readonly record struct Response(JsonElement Data, bool HasNext = false);

    public async Task<DispatchRequest> ObserveAsync(DispatchRequest request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var (id, observation) = await FindAsync(request, timeout.Token);
            var prior = request.Attempts.LastOrDefault();
            if (observation.Attempt < prior?.Attempt || prior is { Status: ActionStatus.Completed } &&
                prior.Attempt == observation.Attempt && prior != observation)
                throw new InvalidDataException();

            return request with
            {
                RunId = id,
                Attempts = [.. request.Attempts.Where(a => a.Attempt != observation.Attempt), observation],
                State = observation.Attempt > 1 ? RequestState.Rerun :
                    observation.Cancelled ? RequestState.Cancelled : RequestState.Accepted,
                Reason = DecisionReason.Accepted,
                LastCheckedUtc = DateTimeOffset.UtcNow
            };
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return request with { State = RequestState.Unknown, Reason = DecisionReason.IncompleteData,
                LastCheckedUtc = DateTimeOffset.UtcNow };
        }
    }

    private async Task<(long, RunObservation)> FindAsync(DispatchRequest request, CancellationToken token)
    {
        var root = $"repos/{request.Repository}/actions";
        if (request.RunId is long known)
        {
            var (run, hasNext) = await get($"{root}/runs/{known}", token);
            if (hasNext || run.GetProperty("id").GetInt64() != known || !Matches(run, request))
                throw new InvalidDataException();
            return (known, Parse(run));
        }

        // 時刻検索や最初の1ページでは重複を見落とす。全ページの件数と ID の重複も検査する。
        int? expected = null;
        var seen = new HashSet<long>();
        (long, RunObservation)? candidate = null;
        for (var page = 1; ; page++)
        {
            var (data, hasNext) = await get($"{root}/workflows/{request.Workflow}/runs?per_page=100&page={page}", token);
            var total = data.GetProperty("total_count").GetInt32();
            expected ??= total;
            if (total < 0 || total != expected) throw new InvalidDataException();
            var runs = data.GetProperty("workflow_runs");
            if (runs.GetArrayLength() != Math.Min(100, total - seen.Count)) throw new InvalidDataException();
            foreach (var run in runs.EnumerateArray())
            {
                var id = run.GetProperty("id").GetInt64();
                if (id <= 0 || !seen.Add(id)) throw new InvalidDataException();
                if (!Matches(run, request)) continue;
                if (candidate.HasValue) throw new InvalidDataException();
                candidate = (id, Parse(run));
            }
            if (hasNext != (seen.Count < total)) throw new InvalidDataException();
            if (!hasNext) return candidate ?? throw new InvalidDataException();
        }
    }

    private static bool Matches(JsonElement row, DispatchRequest request) =>
        row.GetProperty("display_title").GetString() == request.RunTitle &&
        row.GetProperty("event").GetString() == "workflow_dispatch" &&
        MatchesPath(row.GetProperty("path").GetString(), request) &&
        row.GetProperty("head_branch").GetString() == request.Branch &&
        request.Repository.Equals(row.GetProperty("repository").GetProperty("full_name").GetString(),
            StringComparison.OrdinalIgnoreCase);

    private static bool MatchesPath(string? path, DispatchRequest request)
    {
        // REST の path はブランチ名を伴う場合がある。接尾辞を無条件に切り捨てない。
        var expected = $".github/workflows/{request.Workflow}";
        return path == expected || path == $"{expected}@{request.Branch}";
    }

    private static RunObservation Parse(JsonElement run)
    {
        int attempt = run.GetProperty("run_attempt").GetInt32();
        var state = run.GetProperty("status").GetString() switch
        {
            "requested" => ActionStatus.Requested,
            "waiting" => ActionStatus.Waiting,
            "queued" => ActionStatus.Queued,
            "pending" => ActionStatus.Pending,
            "in_progress" => ActionStatus.InProgress,
            "completed" => ActionStatus.Completed,
            _ => throw new InvalidDataException()
        };
        RunConclusion? conclusion = run.GetProperty("conclusion").GetString() switch
        {
            null => null,
            "success" => RunConclusion.Success,
            "failure" => RunConclusion.Failure,
            "neutral" => RunConclusion.Neutral,
            "cancelled" => RunConclusion.Cancelled,
            "skipped" => RunConclusion.Skipped,
            "timed_out" => RunConclusion.TimedOut,
            "action_required" => RunConclusion.ActionRequired,
            "stale" => RunConclusion.Stale,
            "startup_failure" => RunConclusion.StartupFailure,
            _ => throw new InvalidDataException()
        };
        if (attempt <= 0 || (state == ActionStatus.Completed) != conclusion.HasValue)
            throw new InvalidDataException();
        return new(attempt, state, conclusion);
    }

    internal static async Task<Response> GetAsync(string ghPath, string path, CancellationToken token)
    {
        var start = new ProcessStartInfo(ghPath)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "api", "--hostname", "github.com", "--include", "--method", "GET",
                "--header", "X-GitHub-Api-Version: 2026-03-10", path }
        };
        start.Environment.Remove("GH_DEBUG");
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(output, drain, process.WaitForExitAsync(token));
            if (process.ExitCode != 0) throw new IOException();
            using var reader = new StringReader(await output);
            if (reader.ReadLine()?.Split(' ', 3) is not [var protocol, "200", ..] ||
                !protocol.StartsWith("HTTP/", StringComparison.Ordinal))
                throw new InvalidDataException();
            bool hasNext = false;
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) throw new InvalidDataException();
                if (line[..colon].Trim().Equals("Link", StringComparison.OrdinalIgnoreCase))
                    hasNext |= HasNextLink(line[(colon + 1)..]);
            }
            var data = JsonElement.Parse(reader.ReadToEnd(), new JsonDocumentOptions { AllowDuplicateProperties = false });
            return new(data, hasNext);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    // リンク先の URL は使わず、次ページの有無だけを件数と照合する。
    private static bool HasNextLink(string value)
    {
        bool next = false;
        foreach (var link in value.Split(',', StringSplitOptions.TrimEntries))
        {
            int end = link.IndexOf('>');
            if (!link.StartsWith('<') || end < 2 || !link[(end + 1)..].TrimStart().StartsWith(';'))
                throw new InvalidDataException();
            var attributes = link[(end + 1)..].Split(';', StringSplitOptions.TrimEntries).Skip(1);
            var relation = attributes.Select(NameValueHeaderValue.Parse)
                .Single(a => a.Name.Equals("rel", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(relation.Value)) throw new InvalidDataException();
            next |= relation.Value.Trim('"').Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase);
        }
        return next;
    }
}
