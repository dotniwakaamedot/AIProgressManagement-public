using System.Globalization;
using System.Text.Json;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.Dispatch;

/// <summary>単一の検査済みリポジトリ用。明示的な RequestAsync だけが送信する。</summary>
public sealed class TargetedDispatcher
{
    internal const string Workflow = "codex-issues.yml";
    private readonly string repository;
    private readonly string branch;
    private readonly RequestJournal journal;
    private readonly Func<ScheduleDefinition, CancellationToken, Task<DispatchResponse>> post;
    private readonly RunLookup lookup;
    private readonly Func<Guid> newId;

    private static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kanban.Dispatch");

    // 認証切れで既定ブランチを取得できない起動時も、保存済みの確認先を表示できる。
    public static Task<DispatchRequest[]> PendingAsync(string repository, CancellationToken token,
        string? directory = null) =>
        new RequestJournal(directory ?? DefaultDirectory).EditAsync(rows => Task.FromResult(rows.Where(r =>
            r.Pending && repository.Equals(r.Repository, StringComparison.OrdinalIgnoreCase)).ToArray()), token);

    public TargetedDispatcher(string repository, string defaultBranch, string ghPath, string? directory = null)
        : this(repository, defaultBranch, directory ?? DefaultDirectory,
            new GitHubCliClient(ghPath, "github.com").DispatchAsync,
            (path, token) => RunLookup.GetAsync(ghPath, path, token), Guid.NewGuid) { }

    internal TargetedDispatcher(string repository, string defaultBranch, string directory,
        Func<ScheduleDefinition, CancellationToken, Task<DispatchResponse>> post,
        Func<string, CancellationToken, Task<RunLookup.Response>> get, Func<Guid> newId)
    {
        if (!ValidTarget(repository, defaultBranch) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("対象または保存先が不正です。");
        this.repository = repository;
        branch = defaultBranch;
        journal = new(Path.GetFullPath(directory));
        this.post = post;
        lookup = new(get);
        this.newId = newId;
    }

    internal static bool ValidTarget(string repository, string branch) =>
        repository.Split('/') is [var owner, var name] && Segment(owner) && Segment(name) &&
        branch.Length > 0 && !branch.StartsWith("refs/", StringComparison.Ordinal) &&
        !branch.Contains("..") && !branch.Contains("@{") && !branch.EndsWith('.') &&
        !branch.Any(c => char.IsControl(c) || " ~^:?*[\\".Contains(c)) &&
        branch.Split('/').All(s => s.Length > 0 && !s.StartsWith('.') && !s.EndsWith(".lock", StringComparison.Ordinal));

    private static bool Segment(string s) => s is not ("" or "." or "..") &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private bool Mine(DispatchRequest r) => repository.Equals(r.Repository, StringComparison.OrdinalIgnoreCase);

    public Task<DispatchRequest[]> HistoryAsync(CancellationToken token = default) =>
        journal.EditAsync(rows => Task.FromResult(rows.Where(Mine).ToArray()), token);

    public async Task<DispatchRequest> RequestAsync(int issueNumber, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(issueNumber);
        var clicked = DateTimeOffset.UtcNow;
        var reservation = new DispatchRequest(repository, issueNumber, Workflow, branch, newId(), clicked,
            null, RequestState.Unknown, DecisionReason.Interrupted, null, [], null);
        bool saved = false;
        try
        {
            return await journal.EditAsync(async rows =>
            {
                var prior = rows.LastOrDefault(r => Mine(r) && r.IssueNumber == issueNumber);
                if (prior != null && (prior.Pending || (prior.ResolvedUtc ?? prior.LastCheckedUtc) >= clicked))
                    return prior;
                if (rows.Any(r => r.RequestId == reservation.RequestId)) throw new InvalidDataException();

                // POST の直前・直後で中断しても同じ「結果不明」の予約を残す。
                rows.Add(reservation);
                journal.Save(rows);
                saved = true;
                if (token.IsCancellationRequested) return reservation;

                DispatchResponse response;
                try { response = await post(Payload(issueNumber, reservation.RequestId), token); }
                catch (Exception) { response = new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost); }
                var state = response switch
                {
                    { Status: DispatchStatus.Accepted, RunId: > 0 } => RequestState.Accepted,
                    { Status: DispatchStatus.Rejected } => RequestState.Rejected,
                    _ => RequestState.Unknown
                };
                rows[^1] = reservation with
                {
                    State = state,
                    Reason = response.Reason ?? (state == RequestState.Accepted ? DecisionReason.Accepted :
                        state == RequestState.Rejected ? DecisionReason.Rejected : DecisionReason.ResponseLost),
                    RunId = state == RequestState.Accepted ? response.RunId : null,
                    LastCheckedUtc = DateTimeOffset.UtcNow
                };
                journal.Save(rows);
                return rows[^1];
            }, token);
        }
        catch (IOException)
        {
            return saved ? reservation : reservation with { State = RequestState.NotSent };
        }
    }

    // 定期設定は作成・登録しない。GitHubCliClient が参照する target, inputs のみを送信する。
    public Task<ApiRead<ConnectionReport>> DiagnoseAsync(GitHubCliClient client, int issueNumber, CancellationToken token) =>
        client.DiagnoseAsync(Payload(issueNumber, Guid.Empty), token);

    private ScheduleDefinition Payload(int number, Guid id) =>
        new(id.ToString("D"), "Kanban", false, new(new("github.com", repository), Workflow, branch),
            new IntervalSchedule(1), false, new Dictionary<string, JsonElement>
            {
                ["mode"] = JsonSerializer.SerializeToElement("targeted"),
                ["issue_number"] = JsonSerializer.SerializeToElement(number.ToString(CultureInfo.InvariantCulture)),
                ["request_id"] = JsonSerializer.SerializeToElement(id.ToString("D"))
            });

    public Task<DispatchRequest> ReconcileAsync(Guid requestId, CancellationToken token = default) =>
        journal.EditAsync(async rows =>
        {
            var index = Find(rows, requestId);
            var prior = rows[index];
            if (!prior.Pending) return prior;
            var updated = await lookup.ObserveAsync(prior, token);
            rows[index] = updated;
            journal.Save(rows);
            return updated;
        }, token);

    public async Task<DispatchRequest[]> RecoverAsync(CancellationToken token = default)
    {
        var pending = new List<DispatchRequest>();
        foreach (var row in await HistoryAsync(token))
            if (row.Pending) pending.Add(await ReconcileAsync(row.RequestId, token));
        return pending.ToArray();
    }

    // 利用者が実行、Issue、PR、ブランチの照合と保全を終えた時だけ呼び出す。
    public Task<bool> ConfirmReviewedAsync(Guid requestId, DateTimeOffset? lastCheckedUtc,
        CancellationToken token = default) => journal.EditAsync(rows =>
    {
        var index = Find(rows, requestId);
        var row = rows[index];
        if (!row.Pending || row.LastCheckedUtc != lastCheckedUtc ||
            row.RunId.HasValue && (row.State == RequestState.Unknown ||
                row.Attempts.LastOrDefault()?.Status != ActionStatus.Completed))
            return Task.FromResult(false);
        rows[index] = row with { ResolvedUtc = DateTimeOffset.UtcNow };
        journal.Save(rows);
        return Task.FromResult(true);
    }, token);

    private int Find(List<DispatchRequest> rows, Guid id)
    {
        int index = rows.FindIndex(r => Mine(r) && r.RequestId == id);
        return index < 0 ? throw new InvalidOperationException("対象の依頼がありません。") : index;
    }
}
