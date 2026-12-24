using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kanban.Read;

public sealed partial class LabelEditor
{
    private const int MaxBytes = 65536;
    private sealed class InvalidSkill : Exception;

    // ブランチは毎回取得する。同じ編集画面で SHA が変わらない Git オブジェクトだけ再利用する。
    private readonly ConcurrentDictionary<string, JsonElement> objects = new();

    private static bool ValidSha(string sha) => sha.Length == 40 && sha.All(char.IsAsciiHexDigitLower);

    private async Task<JsonElement> GitObject(string type, string sha, CancellationToken ct)
    {
        if (!ValidSha(sha)) throw new JsonException();
        var key = $"{type}/{sha}";
        if (objects.TryGetValue(key, out var known)) return known;
        var obj = await reader.Get($"{root}/git/{key}", ct);
        if (obj.Text("sha") != sha) throw new JsonException();
        return objects.GetOrAdd(key, obj);
    }

    private async Task<Dictionary<string, JsonElement>> Tree(string sha, CancellationToken ct)
    {
        var tree = await GitObject("trees", sha, ct);
        if (tree.GetProperty("truncated").GetBoolean()) throw new JsonException();
        var entries = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in tree.GetProperty("tree").EnumerateArray())
            if (!ValidSha(item.Text("sha")) || !entries.TryAdd(item.Text("path"), item)) throw new JsonException();
        return entries;
    }

    private static bool DirectoryEntry(JsonElement item) =>
        item.Text("type") == "tree" && item.Text("mode") == "040000";

    private async Task<Dictionary<string, JsonElement>> Subtree(
        Dictionary<string, JsonElement> parent, string name, CancellationToken ct)
    {
        if (!parent.TryGetValue(name, out var entry)) return [];
        if (!DirectoryEntry(entry)) throw new InvalidSkill();
        return await Tree(entry.Text("sha"), ct);
    }

    private async Task<byte[]> Blob(JsonElement entry, int remaining, CancellationToken ct)
    {
        if (entry.Text("type") != "blob" || entry.Text("mode") is not ("100644" or "100755"))
            throw new InvalidSkill();
        var size = entry.GetProperty("size").GetInt32();
        if (size < 0 || size > remaining) throw new InvalidSkill();
        var blob = await GitObject("blobs", entry.Text("sha"), ct);
        if (blob.Text("encoding") != "base64" || blob.GetProperty("size").GetInt32() != size)
            throw new JsonException();
        var bytes = Convert.FromBase64String(blob.Text("content"));
        if (bytes.Length != size) throw new JsonException();
        return bytes;
    }

    // Keep the name/check pairs in sync with the worker's allowedCheck.
    private static bool AllowedCheck(string name, string check) =>
        name is "ai-workflow" or "issue-goal" or "verification-review"
            ? check == name
            : check == "docs-update";

    private static HashSet<string> Allowed(byte[] bytes)
    {
        try
        {
            var config = JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (config.EnumerateObject().Count() != 2 || config.GetProperty("version").GetRawText() != "1")
                throw new InvalidSkill();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var skill in config.GetProperty("skills").EnumerateArray())
            {
                var name = skill.Text("name");
                if (skill.EnumerateObject().Count() != 2 || !AllowedCheck(name, skill.Text("check")) ||
                    name.Length > 44 || !Regex.IsMatch(name, @"\A[a-z0-9]+(-[a-z0-9]+)*\z") ||
                    !names.Add(name)) throw new InvalidSkill();
            }
            return names;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidSkill();
        }
    }

    private async Task<bool> ValidDefinition(Dictionary<string, JsonElement> skills, string name, CancellationToken ct)
    {
        int count = 0, remaining = MaxBytes;
        var utf8 = new UTF8Encoding(false, true);
        async Task Validate(Dictionary<string, JsonElement> directory, int depth)
        {
            if (directory.Count is 0 or > 32) throw new InvalidSkill();
            foreach (var (path, item) in directory)
            {
                if (!Regex.IsMatch(path, @"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]*\z") ||
                    path.EndsWith('.') || path.Contains("..")) throw new InvalidSkill();
                if (DirectoryEntry(item))
                {
                    if (depth == 8) throw new InvalidSkill();
                    await Validate(await Tree(item.Text("sha"), ct), depth + 1);
                    continue;
                }
                if (++count > 32) throw new InvalidSkill();
                var bytes = await Blob(item, remaining, ct);
                remaining -= bytes.Length;
                var text = utf8.GetString(bytes);
                // ワーカーの JavaScript trim は BOM も空白として扱う。
                if (text.Contains('\0') || depth == 1 && path == "SKILL.md" &&
                    text.All(c => c == '\uFEFF' || c != '\u0085' && char.IsWhiteSpace(c)))
                    throw new InvalidSkill();
            }
        }

        try
        {
            var directory = await Subtree(skills, name, ct);
            if (!directory.TryGetValue("SKILL.md", out var definition) || DirectoryEntry(definition)) return false;
            await Validate(directory, 1);
            return true;
        }
        catch (Exception e) when (e is InvalidSkill or DecoderFallbackException) { return false; }
    }

    private async Task<(BoardLabel[] Skills, string? Error)> LoadSkills(JsonElement repo,
        BoardLabel[] catalog, CancellationToken ct)
    {
        if (!catalog.Any(l => l.IsSkill)) return ([], null);
        try
        {
            var branch = repo.Text("default_branch");
            if (string.IsNullOrWhiteSpace(branch)) throw new JsonException();
            var head = (await reader.Pages("branches", ct)).Single(b => b.Text("name") == branch);
            var commit = await GitObject("commits", head.GetProperty("commit").Text("sha"), ct);
            var top = await Tree(commit.GetProperty("tree").Text("sha"), ct);
            var github = await Subtree(top, ".github", ct);
            if (!github.TryGetValue("codex-issue-skills.json", out var config)) return ([], null);
            var allowed = Allowed(await Blob(config, MaxBytes, ct));
            var candidates = catalog.Where(l => l.Name.StartsWith("skill:", StringComparison.Ordinal) &&
                allowed.Contains(l.Name[6..])).ToArray();
            if (candidates.Length == 0) return ([], null);
            var skills = await Subtree(await Subtree(top, ".agents", ct), "skills", ct);
            var available = new List<BoardLabel>();
            foreach (var label in candidates)
                if (await ValidDefinition(skills, label.Name[6..], ct)) available.Add(label);
            return (available.ToArray(), null);
        }
        catch (InvalidSkill) { return ([], "スキルの許可設定または保存先が不正です。"); }
        catch (Exception e) when (ReadFailure(e)) { return ([], "既定ブランチからスキル候補を取得できません。"); }
    }
}
