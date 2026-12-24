using System.Text.Json;

namespace Kanban.GUI;

public sealed record Demo(string Repository, IssueCard[] Cards)
{
    public static Demo Load()
    {
        using var stream = typeof(Demo).Assembly.GetManifestResourceStream("DemoCases")!;
        using var data = JsonDocument.Parse(stream);
        var root = data.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            throw new NotSupportedException();
        return new(root.GetProperty("repository").GetString()!,
            root.GetProperty("cards").EnumerateArray().Select(ReadExample).ToArray());
    }

    // Only the offline preview reads expected values. It never evaluates a real Issue.
    private static IssueCard ReadExample(JsonElement row)
    {
        var input = row.GetProperty("input");
        var expected = row.GetProperty("expected");
        string Read(string field) => input.GetProperty(field).GetString()!;
        var labels = new List<Read.BoardLabel>();
        if (!input.TryGetProperty("ready", out var ready) || ready.GetBoolean())
            labels.Add(new(1, "ai-ready", "008672"));
        if (input.TryGetProperty("held", out var held) && held.GetBoolean())
            labels.Add(new(2, "ai-needs-review", "D93F0B"));
        if (Read("priority") == "high") labels.Add(new(3, "priority:high", "B60205"));
        if (Read("priority") == "low") labels.Add(new(4, "priority:low", "87CEEB"));
        return new(input.GetProperty("number").GetInt32(), Read("title"), Read("body"),
            Read("priority"), Read("issue"), Read("run"), Read("result"), Read("pr"),
            expected.GetProperty("column").GetString()!, expected.GetProperty("detail").GetString()!,
            expected.GetProperty("can_request").GetBoolean(), expected.GetProperty("reason").GetString()!,
            input.TryGetProperty("blocked_by", out var blocked) ? blocked.Deserialize<int[]>()! : [],
            input.TryGetProperty("links", out var links) ? links.Deserialize<Dictionary<string, string>>()! : new Dictionary<string, string>(),
            !input.TryGetProperty("complete", out var complete) || complete.GetBoolean()) { Labels = labels };
    }

    public static IssueCard[] Branching()
    {
        static IssueCard Example(int number, string title, string priority, params int[] blockers) =>
            new(number, title, "分岐と合流を確認するための架空の Issue です。", priority,
                "open", "none", "none", "none", "unstarted",
                blockers.Length == 0 ? "ready" : "blocked", blockers.Length == 0,
                blockers.Length == 0 ? "eligible" : "blocked", blockers, new Dictionary<string, string>());

        return [
            Example(21, "日時の形式を決める", "high"),
            Example(22, "入力画面に日時欄を追加する", "medium", 21),
            Example(23, "帳票に日時を表示する", "high", 21),
            Example(24, "入力から帳票まで通して確認する", "high", 22, 23),
            Example(25, "操作ガイドの構成を見直す", "low")
        ];
    }

    public IssueCard[] Many()
    {
        var example = Cards.First(c => c.CanRequest && c.Column == "unstarted");
        return [.. Cards, .. Enumerable.Range(1000, 500).Select(n => example with
        {
            Number = n,
            Title = $"日本語と英字が混在する非常に長いタイトルの折り返し確認 #{n} — GitHub Actions のワークフローを再利用して設定を保存し、次回起動時に復元する"
        })];
    }
}
