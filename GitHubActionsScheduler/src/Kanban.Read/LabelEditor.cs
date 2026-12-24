using System.Text.Json;
using System.Text.RegularExpressions;
using Scheduler.Core.Contracts;
using Scheduler.Core.GitHub;

namespace Kanban.Read;

public sealed record BoardLabel(long Id, string Name, string Color)
{
    public static bool IsSkillName(string name) => name.StartsWith("skill:", StringComparison.OrdinalIgnoreCase);
    public bool IsSkill => IsSkillName(Name);
}
public sealed record LabelSession(string Repository, long RepositoryId, int Number, long IssueId,
    string Login, long UserId, string Permission, IReadOnlyList<BoardLabel> Catalog,
    IReadOnlyList<BoardLabel> Current, long? HoldId, string? HoldReason)
{
    public IReadOnlyList<BoardLabel> Skills { get; init; } = [];
    public string? SkillError { get; init; }
    public bool CanWrite => Permission is "write" or "maintain" or "admin";
}
public sealed record LabelResult(bool Success, string Message);

public sealed partial class LabelEditor(GitHubCliClient client, RepositoryKey repository)
{
    private const string Ready = "ai-ready", Hold = "ai-needs-review";
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
        { Ready, Hold, "priority:high", "priority:medium", "priority:low" };
    private readonly BoardReader reader = new(client, repository);
    private readonly string root = $"repos/{repository.Repository}";
    private int saving;

    private const string Conflict = "編集開始後の変更を検出しました。再取得して差分を確認してください。";
    private const string Denied = "利用者または権限を確認できません。権限と認証設定を確認してください。";
    private const string Uncertain = "一部または全部が反映された可能性があります。再送せず再取得してください。";

    private sealed class Stop(string message) : Exception(message);

    public async Task<LabelSession> OpenAsync(int number, string login, CancellationToken token = default)
    {
        try { return await Snapshot(number, login, token, loadSkills: true); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is Stop || ReadFailure(e))
        {
            throw new InvalidOperationException(e is Stop ? e.Message : "編集に必要な情報を取得できません。");
        }
    }

    private static bool ReadFailure(Exception e) => e is JsonException or KeyNotFoundException or
        FormatException or InvalidOperationException or OverflowException or RegexMatchTimeoutException or
        IOException or UnauthorizedAccessException || BoardReader.IsReadFailure(e);

    private static bool ValidColor(string color) => color.Length == 6 && color.All(char.IsAsciiHexDigit);

    private static BoardLabel[] Labels(IEnumerable<JsonElement> items)
    {
        var labels = items.Select(l => new BoardLabel(l.Id(), l.Text("name"), l.Text("color").ToLowerInvariant()))
            .OrderBy(l => l.Id).ToArray();
        if (labels.Any(l => string.IsNullOrWhiteSpace(l.Name) || !ValidColor(l.Color)) ||
            labels.DistinctBy(l => l.Id).Count() != labels.Length ||
            labels.DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Count() != labels.Length)
            throw new JsonException();
        return labels;
    }

    private async Task<LabelSession> Snapshot(int number, string login, CancellationToken ct, bool loadSkills = false)
    {
        if (number <= 0 || !Regex.IsMatch(login, @"\A[a-zA-Z0-9-]+\z")) throw new Stop(Denied);
        var repo = await reader.Get(root, ct);
        var catalog = Labels(await reader.Pages("labels", ct));
        var (skills, error) = loadSkills ? await LoadSkills(repo, catalog, ct) : (Array.Empty<BoardLabel>(), null);
        var issue = await reader.Get($"{root}/issues/{number}", ct);
        if (!Fields.Same(repo.Text("full_name"), repository.Repository) ||
            !Fields.Same(issue.Text("repository_url"), "https://api.github.com/" + root) ||
            issue.Number() != number || issue.TryGetProperty("pull_request", out _)) throw new Stop(Conflict);
        var labels = Labels(issue.GetProperty("labels").EnumerateArray());
        if (labels.Except(catalog).Any()) throw new Stop(Conflict);
        var hold = labels.Any(l => l.Name == Hold) ? await reader.LabelHold(issue, ct) : default;

        var access = await reader.Get($"{root}/collaborators/{login}/permission", ct);
        var user = await reader.Get("user", ct);
        var account = access.GetProperty("user");
        if (!Fields.Same(user.Text("login"), login) || user.Text("type") != "User" ||
            !Fields.Same(account.Text("login"), login) || account.Id() != user.Id()) throw new Stop(Denied);
        var permission = access.Text("permission");
        // GitHub の permission は標準の Triage ロールでも read を返す。
        if (permission == "read" && access.TryGetProperty("role_name", out var role) && role.GetString() == "triage")
            permission = "triage";
        return new(repository.Repository, repo.Id(), number, issue.Id(), login, user.Id(), permission,
            Array.AsReadOnly(catalog), Array.AsReadOnly(labels), hold.Id, hold.Reason)
            { Skills = Array.AsReadOnly(skills), SkillError = error };
    }

    private static void Verify(LabelSession expected, LabelSession actual, bool control)
    {
        if (actual.UserId != expected.UserId || actual.Login != expected.Login ||
            expected.Permission != actual.Permission ||
            !actual.CanWrite && (control || actual.Permission != "triage"))
            throw new Stop(Denied);
        if (actual.Repository != expected.Repository || actual.RepositoryId != expected.RepositoryId ||
            actual.IssueId != expected.IssueId || actual.Number != expected.Number ||
            actual.HoldId != expected.HoldId || actual.HoldReason != expected.HoldReason ||
            !actual.Current.SequenceEqual(expected.Current) || !actual.Catalog.SequenceEqual(expected.Catalog))
            throw new Stop(Conflict);
    }

    private async Task<LabelResult> SaveOnce(Func<Task> change)
    {
        if (Interlocked.Exchange(ref saving, 1) != 0) return new(false, "保存中です。");
        try
        {
            await change();
            return new(true, "GitHub への反映を確認しました。");
        }
        catch (Stop stop) { return new(false, stop.Message + " 変更済みの項目は自動で戻しません。"); }
        catch (Exception e) when (e is OperationCanceledException || ReadFailure(e)) { return new(false, Uncertain); }
        finally { Volatile.Write(ref saving, 0); }
    }

    public Task<LabelResult> SaveAsync(LabelSession session, IReadOnlyCollection<long> selected,
        CancellationToken token = default) => SaveOnce(async () =>
    {
        var ids = selected.ToHashSet();
        var desired = session.Catalog.Where(l => ids.Contains(l.Id)).ToArray();
        if (desired.Length != ids.Count) throw new Stop(Conflict);
        var remove = session.Current.Except(desired).ToArray();
        var add = desired.Except(session.Current).ToArray();
        var release = remove.Any(l => l.Name == Hold);
        var skillChange = add.Concat(remove).Any(l => l.IsSkill);
        var control = skillChange || release || add.Any(l => l.Name == Ready);
        var skills = desired.Where(l => l.IsSkill).ToArray();
        if (skillChange && (skills.Length > 1 || skills.Except(session.Skills).Any()))
            throw new Stop("許可済みのスキルを1つだけ指定するか、指定を解除してください。");
        // 予約名の表記揺れで実行制御の確認を迂回させない。
        if (remove.Concat(add).Any(l => Protected.Contains(l.Name) && l.Name != l.Name.ToLowerInvariant()))
            throw new Stop("制御ラベルの表記を確認してください。");

        async Task<LabelSession> Refresh()
        {
            var next = await Snapshot(session.Number, session.Login, token, skillChange && skills.Length > 0);
            if (skillChange && skills.Except(next.Skills).Any())
                throw new Stop(next.SkillError ?? "指定したスキルが無効になりました。再取得してください。");
            return next;
        }
        var actual = await Refresh();
        Verify(session, actual, control);
        var expected = session.Current.ToList();
        async Task VerifyRelease()
        {
            if (!await reader.CanRelease(actual, token))
                throw new Stop("保留は解除できません。理由・実行履歴・PR・作業ブランチを確認してください。");
            Verify(actual, await Refresh(), true);
        }

        async Task CheckWrite(ApiRead<KanbanResponse> write)
        {
            if (write.Status != ReadStatus.Complete) throw new Stop(Uncertain);
            var next = await Refresh();
            var hold = expected.Any(l => l.Name == Hold);
            var created = hold && !actual.Current.Any(l => l.Name == Hold);
            if (created && next.HoldId == null) throw new Stop(Uncertain);
            Verify(session with
            {
                Current = expected.OrderBy(l => l.Id).ToArray(),
                HoldId = created ? next.HoldId : hold ? actual.HoldId : null,
                HoldReason = created ? next.HoldReason : hold ? actual.HoldReason : null
            }, next, control);
            actual = next;
        }

        async Task Remove(BoardLabel label)
        {
            expected.Remove(label);
            await CheckWrite(await client.RemoveIssueLabelAsync(repository, session.Number, label.Name, token));
        }

        async Task Add(BoardLabel[] labels)
        {
            if (labels.Length == 0) return;
            expected.AddRange(labels);
            await CheckWrite(await client.AddIssueLabelsAsync(repository, session.Number,
                labels.Select(l => l.Name).ToArray(), token));
        }

        // 保留を外せないことが既に分かる場合、他の変更も先に送らない。
        if (release && (remove.Length > 1 || add.Any(l => l.Name != Ready))) await VerifyRelease();
        // 直前の読み戻しが次の変更の前提。許可を閉じてから通常の変更、実行可能になる操作は最後。
        foreach (var label in remove.Where(l => l.Name == Ready)) await Remove(label);
        await Add(add.Where(l => l.Name != Ready).ToArray());
        foreach (var label in remove.Where(l => l.Name != Ready && l.Name != Hold)) await Remove(label);
        if (release)
        {
            await VerifyRelease();
            await Remove(remove.Single(l => l.Name == Hold));
        }
        await Add(add.Where(l => l.Name == Ready).ToArray());
    });

    public Task<LabelResult> ManageAsync(LabelSession session, long? originalId, string name, string color,
        CancellationToken token = default) => SaveOnce(async () =>
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim() != name || name.Any(char.IsControl) || !ValidColor(color))
            throw new Stop("ラベル名と6桁の色を確認してください。");
        var original = session.Catalog.SingleOrDefault(l => l.Id == originalId);
        if (originalId != null && original == null) throw new Stop(Conflict);
        if (original != null && original.Name != name && (original.IsSkill || BoardLabel.IsSkillName(name) ||
            Protected.Contains(original.Name) || Protected.Contains(name)))
            throw new Stop("自動実行・優先度・スキルに使う名前からの改名と、その名前への改名はできません。");
        if (session.Catalog.Any(l => l.Id != originalId && Fields.Same(l.Name, name)))
            throw new Stop("同名のラベルがあります。");
        Verify(session, await Snapshot(session.Number, session.Login, token), true);
        var response = await client.SaveRepositoryLabelAsync(repository, original?.Name, name, color, token);
        if (response.Status != ReadStatus.Complete || response.Data == null) throw new Stop(Uncertain);
        var id = response.Data.Root.Id();
        if (originalId != null && id != originalId || originalId == null && session.Catalog.Any(l => l.Id == id))
            throw new Stop(Uncertain);
        var changed = new BoardLabel(id, name, color.ToLowerInvariant());
        Verify(session with
        {
            Catalog = session.Catalog.Where(l => l.Id != id).Append(changed).OrderBy(l => l.Id).ToArray(),
            Current = session.Current.Select(l => l.Id == id ? changed : l).ToArray()
        }, await Snapshot(session.Number, session.Login, token), true);
    });
}
