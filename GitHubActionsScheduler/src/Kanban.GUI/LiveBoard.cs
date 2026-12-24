using System.IO;
using Kanban.Dispatch;
using DispatchRequest = Kanban.Dispatch.DispatchRequest;
using Kanban.Read;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.GUI;

// UI スレッドから呼ぶ。更新は最新世代のみ表示し、明示送信の再検査中は更新を割り込ませない。
internal sealed class LiveBoard
{
    private readonly GitHubCliClient client;
    private readonly BoardReader reader;
    private readonly Func<string, TargetedDispatcher> dispatcher;
    private readonly string? directory;
    private BoardSnapshot? snapshot;
    private DispatchRequest[] pending = [];
    private long generation;

    internal string Repository { get; }
    internal string? Login => snapshot?.Login;
    internal DateTimeOffset? CheckedAt => snapshot?.CheckedAt;
    internal IReadOnlyList<IssueCard> Cards { get; private set; } = [];
    internal string? Error { get; private set; }
    internal string? Notice { get; private set; }
    internal bool Busy { get; private set; }
    internal int? Editing { get; private set; }
    internal int? Sending { get; private set; }
    internal event Action? Changed;

    internal LiveBoard(string repository, string ghPath)
        : this(repository, new GitHubCliClient(ghPath, "github.com"),
            branch => new TargetedDispatcher(repository, branch, ghPath), null) { }

    internal LiveBoard(string repository, GitHubCliClient client, Func<string, TargetedDispatcher> dispatcher,
        string? directory)
    {
        Repository = repository;
        this.client = client;
        reader = new(client, new("github.com", repository));
        this.dispatcher = dispatcher;
        this.directory = directory;
    }

    internal Task RefreshAsync(CancellationToken token = default) =>
        Sending != null || Editing != null ? Task.CompletedTask : UpdateAsync(null, token);

    // 編集画面を開く前に対象を固定し、確認・書き込み・再取得が終わるまで割り込みを止める。
    internal async Task EditLabelsAsync(int number,
        Func<LabelEditor, int, string, Task<LabelResult?>> edit, CancellationToken token = default)
    {
        if (Busy || Error != null || Login is not string login ||
            snapshot?.Cards.Any(c => c.Number == number) != true) return;
        Editing = number;
        Busy = true;
        Notice = null;
        Changed?.Invoke();
        try
        {
            var editor = new LabelEditor(client, new("github.com", Repository));
            var result = await edit(editor, number, login);
            if (result != null)
            {
                await UpdateAsync(null, token);
                Notice = $"#{number} · {result.Message}";
            }
        }
        catch (Exception)
        {
            Error = $"#{number} のラベルを確認できません。再送せず、再読み込みして GitHub と照合してください。";
        }
        finally
        {
            Busy = false;
            Editing = null;
            Changed?.Invoke();
        }
    }

    internal Task RequestAsync(int number, CancellationToken token = default) =>
        Busy || Error != null || !Cards.Any(c => c.Number == number && c.CanRequest)
            ? Task.CompletedTask : UpdateAsync(number, token);

    private async Task UpdateAsync(int? target, CancellationToken token)
    {
        var version = ++generation;
        var previous = snapshot;
        Sending = target;
        Busy = true;
        Notice = null;
        Changed?.Invoke();
        try
        {
            var saved = await TargetedDispatcher.PendingAsync(Repository, token, directory);
            if (version != generation) return;
            pending = saved;
            var read = await reader.RefreshAsync(token);
            if (version != generation) return;
            if (read is not { Status: ReadStatus.Complete, Data: { } board } ||
                board.Repository != new RepositoryKey("github.com", Repository))
            {
                Error = Explain(read);
                return;
            }

            var sender = dispatcher(board.DefaultBranch);
            var recovered = await sender.RecoverAsync(token);
            if (version != generation) return;
            pending = recovered;
            if (target != null && (previous == null || previous.Login != board.Login ||
                previous.DefaultBranch != board.DefaultBranch))
            {
                Error = $"#{target} は送信していません。利用者または既定ブランチが変わりました。再読み込みしてください。";
                return;
            }

            // 読み取り権限だけで Actions 書き込みを断定しない。定義と入力の互換性も確認する。
            var cards = Project(board, recovered, false);
            if (cards.FirstOrDefault(c => c.CanRequest) is { } candidate)
            {
                var check = await sender.DiagnoseAsync(client, target ?? candidate.Number, token);
                if (version != generation) return;
                if (check.Status != ReadStatus.Complete)
                {
                    snapshot ??= board;
                    Error = Explain(check);
                    return;
                }
                if (check.Data is not { WorkflowEnabled: CheckStatus.Passed, RefExists: CheckStatus.Passed,
                        InputsValid: CheckStatus.Passed } report ||
                    report.User != board.Login || report.DefaultBranch != board.DefaultBranch)
                {
                    snapshot ??= board;
                    Error = "利用者、既定ブランチまたは指定実行の入力を確認できません。Actions と認証設定を確認してください。";
                    return;
                }
            }

            snapshot = board;
            Error = null;
            if (target is not int number) return;
            if (!cards.Any(c => c.Number == number && c.CanRequest))
            {
                Notice = $"#{target} は送信していません。最新の実行条件を確認してください。";
                return;
            }
            token.ThrowIfCancellationRequested();
            var response = await sender.RequestAsync(number, token);
            if (response.Pending)
            {
                pending = [.. pending.Where(p => p.IssueNumber != number), response];
                Notice = $"#{number} · {response.Guidance}";
            }
            else Error = $"#{number} · {response.Guidance}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (version == generation) Error = "確認を中断しました。再送せず Actions を確認してください。";
        }
        catch (IOException)
        {
            if (version == generation) Error = "依頼履歴を確認できません。再送せず、保存先と Actions の履歴を確認してください。";
        }
        catch (Exception)
        {
            if (version == generation) Error = "状態を確認できません。再送せず GitHub CLI と Actions の履歴を確認してください。";
        }
        finally
        {
            if (version == generation)
            {
                Busy = Editing != null;
                Sending = null;
                Cards = Project(snapshot, pending, Error != null);
                Changed?.Invoke();
            }
        }
    }

    private IReadOnlyList<IssueCard> Project(BoardSnapshot? board, DispatchRequest[] requests, bool stale)
    {
        var remaining = requests.ToDictionary(p => p.IssueNumber);
        var cards = new List<IssueCard>();
        foreach (var issue in board?.Cards ?? [])
        {
            remaining.Remove(issue.Number, out var request);
            var card = LiveCard.Map(Repository, issue, request);
            cards.Add(stale ? card with { CanRequest = false, Reason = "incomplete" } : card);
        }
        // 一覧をまだ取得できない起動時や、一覧から対象が消えた場合にも復旧先を残す。
        cards.AddRange(remaining.Values.Select(p => LiveCard.Map(Repository, null, p)));
        return cards;
    }

    private static string Explain<T>(ApiRead<T> read) where T : class => read.Status switch
    {
        ReadStatus.AuthError => "認証切れです。gh auth status で github.com の利用者を確認してください。",
        ReadStatus.PermissionDenied => "権限不足です。リポジトリと Actions の権限を確認してください。",
        ReadStatus.RateLimited => "API の利用制限中です。時間をおいて Actions を確認してください。",
        ReadStatus.NotFound => "リポジトリまたはワークフローを取得できません。対象と権限を確認してください。",
        _ when read.Problem == ReadProblem.CliUnavailable => "GitHub CLI を起動できません。インストール先を確認してください。",
        _ when read.Problem != ReadProblem.None => "通信に失敗しました。接続と Actions の履歴を確認してください。",
        _ => "取得が不完全です。再送せず Actions と Issue の記録を確認してください。"
    };
}
