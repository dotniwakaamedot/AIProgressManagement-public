using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.Scheduling;

namespace Scheduler.Core.Tests.Scheduling;

[TestClass]
public sealed class ScheduleCalculatorTests
{
    private readonly IScheduleCalculator calculator = new ScheduleCalculator();
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time");
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static readonly DateTimeOffset Nine = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);

    private static ScheduleDefinition TaskFor(ScheduleRule rule, bool catchUp = true) =>
        new("A", "集計", true, new(new("github.example.com", "test/repo"), "test.yml", "main"),
            rule, catchUp, new Dictionary<string, JsonElement>());

    [DataTestMethod]
    [DataRow(1)]
    [DataRow(5)]
    [DataRow(120)]
    public void UnspecifiedFirstRunUsesSaveMinuteAndNeverDrifts(int minutes)
    {
        var task = TaskFor(new IntervalSchedule(minutes));
        var state = calculator.ApplyEdit(null, task, null, Nine.AddSeconds(48), Tokyo);
        Assert.AreEqual(Nine.AddMinutes(minutes), state.NextRunAtUtc);
        Assert.AreEqual(Tokyo.Id, state.TimeZoneId);

        var result = calculator.Evaluate(task, state, Nine.AddMinutes(minutes).AddSeconds(59), Tokyo);
        Assert.AreEqual(ScheduleAction.Evaluate, result.Action);
        Assert.AreEqual(Nine.AddMinutes(2 * minutes), result.NextRunAtUtc);
    }

    [DataTestMethod]
    [DataRow(0, false, ScheduleAction.Evaluate, 0, 1, 5)]
    [DataRow(1, false, ScheduleAction.SkipMissed, 0, 1, 5)]
    [DataRow(17, true, ScheduleAction.Evaluate, 15, 4, 20)]
    [DataRow(17, false, ScheduleAction.SkipMissed, 15, 4, 20)]
    [DataRow(20, false, ScheduleAction.Evaluate, 20, 5, 25)]
    [DataRow(20, true, ScheduleAction.Evaluate, 20, 5, 25)]
    public void LatestDueMinuteDeterminesWhetherToCatchUp(int minute, bool catchUp, ScheduleAction action,
        int latest, int count, int next)
    {
        var task = TaskFor(new IntervalSchedule(5, Nine), catchUp);
        var state = calculator.ApplyEdit(null, task, null, Nine.AddMinutes(-37), Utc);
        var now = Nine.AddMinutes(minute + 1).AddTicks(-1);
        var result = calculator.Evaluate(task, state, now, Utc);
        Assert.AreEqual(new ScheduleEvaluation(action, Nine.AddMinutes(latest), Nine.AddMinutes(next),
            new ScheduleWindow(Nine, Nine.AddMinutes(latest), count, count - 1)), result);

        var advanced = state with { NextRunAtUtc = result.NextRunAtUtc };
        Assert.AreEqual(new ScheduleEvaluation(ScheduleAction.NotDue, null, result.NextRunAtUtc),
            calculator.Evaluate(task, advanced, now, Utc));
    }

    [TestMethod]
    public void ManualActivityRenameAndZoneChangeKeepIntervalDue()
    {
        var task = TaskFor(new IntervalSchedule(5));
        var manual = new ScheduleState(task.Id, Nine, Utc.Id, Nine.AddMinutes(1), Nine.AddMinutes(1),
            DecisionResult.Dispatched);
        var renamed = task with { Name = "変更" };
        var state = calculator.ApplyEdit(task, renamed, manual, Nine.AddMinutes(2), Tokyo);
        Assert.AreEqual(manual with { TimeZoneId = Tokyo.Id }, state);
        Assert.AreEqual(Nine, calculator.Evaluate(renamed, state, Nine.AddMinutes(2), Tokyo).ScheduledAtUtc);
    }

    [TestMethod]
    public void DisableAndReenableSkipOldMinutesButRetainAnchorAndHistory()
    {
        var task = TaskFor(new IntervalSchedule(60, Nine.AddMinutes(17)));
        var state = new ScheduleState(task.Id, Nine.AddMinutes(77), Utc.Id,
            LastDispatchedAtUtc: Nine, RetryScheduledAtUtc: Nine.AddMinutes(17));
        var disabled = task with { Enabled = false };
        var off = calculator.ApplyEdit(task, disabled, state, Nine.AddMinutes(30), Utc);
        Assert.AreEqual(state with { NextRunAtUtc = null, RetryScheduledAtUtc = null }, off);
        Assert.AreEqual(new ScheduleEvaluation(ScheduleAction.Disabled, null, null),
            calculator.Evaluate(disabled, off, Nine.AddHours(3), Utc));

        var on = calculator.ApplyEdit(disabled, task, off, Nine.AddMinutes(197), Utc);
        Assert.AreEqual(Nine.AddMinutes(257), on.NextRunAtUtc);
        Assert.AreEqual(Nine, on.LastDispatchedAtUtc);
    }

    [TestMethod]
    public void TimingEditReplacesOverdueScheduleAndCancelsRetry()
    {
        var task = TaskFor(new IntervalSchedule(5));
        var state = new ScheduleState(task.Id, Nine, Utc.Id, RetryScheduledAtUtc: Nine.AddMinutes(-5));
        var edited = task with { Schedule = new IntervalSchedule(10) };
        var updated = calculator.ApplyEdit(task, edited, state, Nine.AddMinutes(17), Utc);
        Assert.AreEqual(new ScheduleState(task.Id, Nine.AddMinutes(27), Utc.Id), updated);
    }

    [TestMethod]
    public void NewWallClockZoneReplacesOldDailyMinuteOnSaveAndEvaluation()
    {
        var task = TaskFor(new DailySchedule(new TimeOnly(9, 0)));
        var state = new ScheduleState(task.Id, Nine, Utc.Id);
        var now = Nine.AddMinutes(17);
        var expected = Nine.AddHours(15); // 翌日の東京09:00
        var updated = calculator.ApplyEdit(task, task, state, now, Tokyo);
        Assert.AreEqual(new ScheduleState(task.Id, expected, Tokyo.Id), updated);
        Assert.AreEqual(TimeSpan.Zero, updated.NextRunAtUtc!.Value.Offset);
        Assert.AreEqual(new ScheduleEvaluation(ScheduleAction.NotDue, null, expected),
            calculator.Evaluate(task, state, now, Tokyo));
    }

    [TestMethod]
    public void MissingDailyMinuteMovesToFirstValidMinuteThenRestoresLocalTime()
    {
        var task = TaskFor(new DailySchedule(new TimeOnly(2, 30)));
        var first = new DateTimeOffset(2026, 3, 7, 7, 30, 0, TimeSpan.Zero);
        var gap = new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero);
        var next = new DateTimeOffset(2026, 3, 9, 6, 30, 0, TimeSpan.Zero);
        var state = calculator.ApplyEdit(null, task, null, first.AddHours(-1), Eastern);
        var result = calculator.Evaluate(task, state, gap.AddMinutes(50), Eastern);
        Assert.AreEqual(new ScheduleEvaluation(ScheduleAction.Evaluate, gap, next,
            new ScheduleWindow(first, gap, 2, 1)), result);
        Assert.AreEqual(gap, calculator.ApplyEdit(null, task, null, first, Eastern).NextRunAtUtc);
    }

    [TestMethod]
    public void RepeatedDailyMinuteOccursOnlyAtEarlierUtcInstant()
    {
        var task = TaskFor(new DailySchedule(new TimeOnly(1, 30)), false);
        var first = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);
        var second = first.AddHours(1);
        var next = first.AddHours(25);
        var state = calculator.ApplyEdit(null, task, null, first.AddMinutes(-1), Eastern);
        Assert.AreEqual(first, state.NextRunAtUtc);
        var result = calculator.Evaluate(task, state, first, Eastern);
        Assert.AreEqual(next, result.NextRunAtUtc);
        Assert.AreEqual(ScheduleAction.NotDue,
            calculator.Evaluate(task, state with { NextRunAtUtc = next }, second, Eastern).Action);
        Assert.AreEqual(ScheduleAction.SkipMissed, calculator.Evaluate(task, state, second, Eastern).Action);
        Assert.AreEqual(next, calculator.ApplyEdit(null, task, null, first.AddMinutes(15), Eastern).NextRunAtUtc);
    }

    [TestMethod]
    public void InvalidTimesAndUnrelatedStateCannotDriveDecisions()
    {
        ScheduleRule[] invalid =
        [
            new IntervalSchedule(0), new IntervalSchedule(-1),
            new IntervalSchedule(1, Nine.AddTicks(1)),
            new IntervalSchedule(1, Nine.ToOffset(TimeSpan.FromHours(9))),
            new DailySchedule(new TimeOnly(8, 0, 1))
        ];
        var state = new ScheduleState("A", Nine, Utc.Id);
        foreach (var rule in invalid)
        {
            Assert.ThrowsException<ArgumentException>(() => calculator.ApplyEdit(null, TaskFor(rule), null, Nine, Utc));
            Assert.ThrowsException<ArgumentException>(() => calculator.Evaluate(TaskFor(rule), state, Nine, Utc));
        }

        var task = TaskFor(new IntervalSchedule(1));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.Evaluate(task, state with { NextRunAtUtc = null }, Nine, Utc));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.Evaluate(task, state with { Id = "B" }, Nine, Utc));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.ApplyEdit(task, task with { Id = "B" }, state, Nine, Utc));
    }
}
