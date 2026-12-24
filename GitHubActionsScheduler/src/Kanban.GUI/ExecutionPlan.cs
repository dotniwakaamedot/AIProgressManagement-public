namespace Kanban.GUI;

internal sealed record PlanNode(IssueCard Card, int Stage, int? Rank, string? Warning)
{
    public string Badge => Rank is int rank ? $"{rank} 番" : "—";
    public string State => Warning ?? (Card.IsParent ? "親 Issue" : Card.StatusLabel);
}

internal static class ExecutionPlan
{
    // BoardReader supplies cards oldest first. Stable ordering preserves that tie-break.
    internal static List<PlanNode> Build(IReadOnlyList<IssueCard> cards)
    {
        var open = cards.Where(c => c.Issue == "open").ToDictionary(c => c.Number);
        var successors = open.Values.SelectMany(card => card.BlockedBy.Distinct()
            .Select(number => (number, card))).ToLookup(pair => pair.number, pair => pair.card);
        var remaining = open.Values.ToDictionary(c => c.Number, c => c.BlockedBy.Distinct().Count(open.ContainsKey));
        var uncertain = new Dictionary<int, string>();
        foreach (var card in open.Values)
        {
            if (!card.Complete) uncertain[card.Number] = "取得不足";
            else if (card.BlockedBy.Any(n => !open.ContainsKey(n)))
                uncertain[card.Number] = "先行 Issue を要確認";
        }

        // A whole frontier forms one stage. No edge is inferred from priority or parenthood.
        var frontier = open.Values.Where(c => remaining[c.Number] == 0).ToList();
        var stages = new Dictionary<int, int>();
        int stage = 1;
        while (frontier.Count > 0)
        {
            var next = new List<IssueCard>();
            foreach (var card in frontier)
            {
                stages.Add(card.Number, stage);
                foreach (var child in successors[card.Number])
                {
                    if (uncertain.ContainsKey(card.Number))
                        uncertain.TryAdd(child.Number, "先行 Issue を要確認");
                    if (--remaining[child.Number] == 0) next.Add(child);
                }
            }
            frontier = next;
            stage++;
        }

        // Unvisited nodes are in a cycle or depend on one. Never assign them an order.
        foreach (var (number, count) in remaining)
            if (count > 0) uncertain[number] = "循環依存またはその後続";

        // Keep issues with missing predecessors out of the first stage as well.
        foreach (var number in uncertain.Keys) stages[number] = stage;

        bool Planned(IssueCard card) => !uncertain.ContainsKey(card.Number) && !card.IsParent &&
            (card.CanRequest || card.Reason is "blocked" or "not_ready" or "permission");

        int rank = 0;
        return cards.Where(c => c.Issue == "open")
            .OrderBy(c => stages[c.Number])
            .ThenByDescending(Planned)
            .ThenByDescending(c => c.CanRequest)
            .ThenBy(c => c.Priority switch { "high" => 0, "low" => 2, _ => 1 })
            .Select(c => new PlanNode(c, stages[c.Number], Planned(c) ? ++rank : null,
                uncertain.GetValueOrDefault(c.Number)))
            .ToList();
    }
}
