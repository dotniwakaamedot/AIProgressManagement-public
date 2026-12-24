using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kanban.GUI.Tests;

[TestClass]
public class ExecutionPlanTests
{
    [TestMethod]
    public void PrerequisitesPrecedeHigherPriorityDependentsAndJoinWaitsForBoth()
    {
        var plan = ExecutionPlan.Build(Demo.Branching());
        CollectionAssert.AreEqual(new[] { 21, 25, 23, 22, 24 }, plan.Select(n => n.Card.Number).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 1, 2, 2, 3 }, plan.Select(n => n.Stage).ToArray());
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3, 4, 5 }, plan.Select(n => n.Rank).ToArray());
    }

    [TestMethod]
    public void ReadyFirstThenPriorityAndSourceCreationOrderWithoutRankingActiveOrParentIssues()
    {
        var card = Demo.Branching()[0];
        var plan = ExecutionPlan.Build([
            card with { Number = 1, CanRequest = false, Reason = "not_ready" },
            card with { Number = 5, Priority = "low" }, card with { Number = 4 },
            card with { Number = 3 }, card with { Number = 2, Issue = "closed" },
            card with { Number = 6, IsParent = true, CanRequest = false, Reason = "not_ready" },
            .. Demo.Load().Cards.Where(c => c.Number is 45 or 51 or 60)
        ]);
        Assert.AreEqual(8, plan.Count);
        CollectionAssert.AreEqual(new[] { 4, 3, 5, 1 },
            plan.Where(n => n.Rank.HasValue).Select(n => n.Card.Number).ToArray());
    }

    [TestMethod]
    public void UncertainChainsAndCyclesDoNotAffectIndependentWork()
    {
        var blocked = Demo.Branching()[1];
        var plan = ExecutionPlan.Build([
            blocked with { Number = 1, BlockedBy = [2] },
            blocked with { Number = 2, BlockedBy = [1] },
            blocked with { Number = 3, BlockedBy = [1, 21] },
            blocked with { Number = 4, BlockedBy = [99] },
            blocked with { Number = 5, BlockedBy = [4, 4] },
            blocked with { Number = 6, Complete = false },
            blocked with { Number = 7, BlockedBy = [6, 21] },
            Demo.Branching()[0]
        ]);
        Assert.AreEqual(8, plan.Count);
        Assert.AreEqual(21, plan.Single(n => n.Rank != null).Card.Number);
        Assert.AreEqual(3, plan.Count(n => n.Warning?.Contains("循環") == true));
        Assert.AreEqual(7, plan.Count(n => n.Warning != null));
        Assert.IsTrue(plan.Skip(1).All(n => n.Stage > plan[0].Stage));
    }
}
