using Kanban.Read;

namespace Kanban.GUI;

// 確認時に確定した値をそのまま保存する。再取得した内容を新しい変更対象にはしない。
internal abstract record LabelChange(string Summary)
{
    internal abstract Task<LabelResult> ApplyAsync(LabelEditor editor, LabelSession session, CancellationToken token);
    internal abstract string DescribeActual(LabelSession session);

    internal static readonly string[] Priorities = ["priority:high", "priority:medium", "priority:low"];

    private static string ListNames(IEnumerable<BoardLabel> labels) =>
        string.Join("\n", labels.Select(l => "  • " + l.Name).DefaultIfEmpty("  なし"));

    internal sealed record Issue(long[] Ids, string Description) : LabelChange(Description)
    {
        internal override Task<LabelResult> ApplyAsync(LabelEditor editor, LabelSession session, CancellationToken token) =>
            editor.SaveAsync(session, Ids, token);

        internal override string DescribeActual(LabelSession session) => ListNames(session.Current) +
            (session.HoldReason == null ? "" : $"\n保留理由　{session.HoldReason}") +
            "\n\n閉じると実行状況を再取得します。確認後に「ラベルを編集」で選び直してください。";
    }

    internal sealed record Repository(long? Id, string Name, string Color, string Description) : LabelChange(Description)
    {
        internal override Task<LabelResult> ApplyAsync(LabelEditor editor, LabelSession session, CancellationToken token) =>
            editor.ManageAsync(session, Id, Name, Color, token);

        internal override string DescribeActual(LabelSession session)
        {
            var label = session.Catalog.FirstOrDefault(l => l.Id == Id || Id == null &&
                string.Equals(l.Name, Name, StringComparison.OrdinalIgnoreCase));
            return label == null ? "対象が見つかりません。" : $"{label.Name}  #{label.Color}";
        }
    }

    internal static Issue? ForIssue(LabelSession session, IEnumerable<long> otherIds, string? priority,
        out string error, long? skillId = null)
    {
        var ids = otherIds.ToHashSet();
        ids.ExceptWith(session.Catalog.Where(l => l.IsSkill).Select(l => l.Id));
        if (skillId == null)
            ids.UnionWith(session.Current.Where(l => l.IsSkill).Select(l => l.Id));
        else if (skillId != 0)
        {
            if (!session.Skills.Any(l => l.Id == skillId))
            {
                error = "許可済みのスキルを選んでください。";
                return null;
            }
            ids.Add(skillId.Value);
        }
        var current = session.Current.Select(l => l.Id).ToHashSet();
        if (priority == null) // 複数の優先度が付いている場合は変更が指示されるまで全て保持する。
            ids.UnionWith(session.Current.Where(l => Priorities.Contains(l.Name)).Select(l => l.Id));
        else if (priority.Length > 0)
        {
            var choice = session.Catalog.FirstOrDefault(l => l.Name == priority);
            if (choice == null)
            {
                error = $"{priority} がありません。「リポジトリで管理」から先に作成してください。";
                return null;
            }
            ids.Add(choice.Id);
        }
        var add = session.Catalog.Where(l => ids.Contains(l.Id) && !current.Contains(l.Id)).ToArray();
        var remove = session.Current.Where(l => !ids.Contains(l.Id)).ToArray();
        if (add.Length + remove.Length == 0)
        {
            error = "ラベルに変更がありません。";
            return null;
        }
        var skillChange = add.Concat(remove).Any(l => l.IsSkill);
        if ((skillChange || add.Any(l => l.Name == "ai-ready") || remove.Any(l => l.Name == "ai-needs-review"))
            && !session.CanWrite)
        {
            error = "スキルの変更・実行許可の付与・保留の解除には write・maintain・admin のいずれかが必要です。";
            return null;
        }
        error = "";
        var summary = $"追加\n{ListNames(add)}\n\n解除\n{ListNames(remove)}";
        if (skillChange && session.Current.Concat(add).Any(l => l.Name == "ai-ready"))
            summary += "\n\nai-ready があるため定期実行と競合する場合があります。保存後にラベル・保留・実行状況を確認してください。";
        if (add.Any(l => l.Name == "ai-ready"))
            summary += "\n\nai-ready を付けると、指定実行を依頼しなくても通常の自動選定で実装が始まる場合があります。";
        if (remove.Any(l => l.Name == "ai-ready"))
            summary += "\n\n実行中に ai-ready を外すと、実装済みでも PR の公開が見送られる場合があります。";
        if (remove.Any(l => l.Name == "ai-needs-review"))
            summary += $"\n\n保留理由　{session.HoldReason ?? "未確認"}\n保留の解除により通常の自動選定が再開する場合があります。回答後の自動再評価には ai-ready と ai-needs-review を残してください。";
        return new(ids.ToArray(), summary);
    }

    internal static Repository? ForRepository(BoardLabel? original, string name, string color, out string error)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Any(char.IsControl))
        {
            error = "名前は前後の空白や改行を除いて入力してください。";
            return null;
        }
        if (color.StartsWith('#')) color = color[1..];
        if (color.Length != 6 || !color.All(char.IsAsciiHexDigit))
        {
            error = "色は6桁の16進数で入力してください。";
            return null;
        }
        if (original?.Name == name && string.Equals(original.Color, color, StringComparison.OrdinalIgnoreCase))
        {
            error = "名前と色に変更がありません。";
            return null;
        }
        string[] reserved = ["ai-ready", "ai-needs-review", .. Priorities];
        if (original != null && original.Name != name &&
            (original.IsSkill || BoardLabel.IsSkillName(name) ||
             reserved.Contains(original.Name, StringComparer.OrdinalIgnoreCase) ||
             reserved.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            error = "自動実行・優先度・スキル用の名前への変更、またはその名前からの変更はできません。";
            return null;
        }
        error = "";
        var before = original == null ? "新規作成" : $"変更前\n{original.Name}  #{original.Color}\n\n変更後";
        return new(original?.Id, name, color, $"リポジトリ全体の変更です。既存ラベルへの変更は、そのラベルを使うすべての Issue と PR に反映されます。\n\n{before}\n{name}  #{color}");
    }
}
