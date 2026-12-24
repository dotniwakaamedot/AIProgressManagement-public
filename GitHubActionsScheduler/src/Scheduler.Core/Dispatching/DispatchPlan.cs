using Scheduler.Core.Contracts;

namespace Scheduler.Core.Dispatching;

/// <summary>予定の計算と処理済みへの遷移を分離し、まだ判定していない予定は進めない。</summary>
internal sealed record DispatchPlan(ScheduleDefinition Task, ScheduleState Current,
    ScheduleEvaluation? Due, Guid? RequestId)
{
    public static IReadOnlyList<DispatchPlan> Create(IScheduleCalculator calculator,
        IReadOnlyList<ScheduleDefinition> tasks, ref SchedulerState state, ManualRequest? manual,
        DateTimeOffset now, TimeZoneInfo zone)
    {
        var definitions = tasks.ToDictionary(t => t.Id);
        if (manual is not null)
            return [new(definitions[manual.TaskId], state.Schedules.Single(s => s.Id == manual.TaskId),
                null, manual.RequestId)];

        var candidates = new List<DispatchPlan>();
        var schedules = state.Schedules.ToArray();
        for (var i = 0; i < schedules.Length; i++)
        {
            var current = schedules[i];
            var task = definitions[current.Id];
            if (!task.Enabled)
                continue;

            // 再判定中に次の通常予定が来たら、旧予定を含む期間から最新の1件だけを選ぶ。
            var start = task.CatchUp && current.RetryScheduledAtUtc is { } retry && retry < current.NextRunAtUtc
                ? current with { NextRunAtUtc = retry }
                : current;
            var due = calculator.Evaluate(task, start, now, zone);
            if (due.Action is ScheduleAction.Evaluate or ScheduleAction.SkipMissed)
                candidates.Add(new(task, current with { TimeZoneId = zone.Id }, due, null));
            else if (current.TimeZoneId != zone.Id)
                schedules[i] = current with
                {
                    TimeZoneId = zone.Id, NextRunAtUtc = due.NextRunAtUtc, RetryScheduledAtUtc = null
                };
        }

        state = state with { Schedules = schedules };
        return candidates.OrderBy(p => p.Due!.ScheduledAtUtc)
            .ThenBy(p => p.Current.LastDispatchedAtUtc).ThenBy(p => p.Task.Id, StringComparer.Ordinal).ToArray();
    }

    public DecisionRecord Decision(DateTimeOffset now, DecisionResult result, DecisionReason reason,
        SlotUsage? slots = null)
    {
        var trigger = Due is null ? Trigger.Manual
            : Due.ScheduledAtUtc < now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute))
                ? Trigger.CatchUp : Trigger.Scheduled;
        return new(SchedulerJson.SchemaVersion, Guid.NewGuid(), Task.Id, Task.Name, Task.Target, trigger,
            now, result, reason, Due?.ScheduledAtUtc, RequestId, Due?.Window, slots);
    }

    public SchedulerState Consume(SchedulerState state, DecisionRecord decision, bool retry = false)
    {
        var next = Current with
        {
            LastEvaluatedAtUtc = decision.EvaluatedAtUtc,
            LastResult = decision.Result,
            LastDispatchedAtUtc = decision.Result == DecisionResult.Dispatched
                ? decision.EvaluatedAtUtc : Current.LastDispatchedAtUtc
        };
        if (Due is not null)
            next = next with
            {
                NextRunAtUtc = Due.NextRunAtUtc,
                RetryScheduledAtUtc = retry && Task.CatchUp ? Due.ScheduledAtUtc : null
            };

        return state with
        {
            Schedules = state.Schedules.Select(s => s.Id == Task.Id ? next : s).ToArray(),
            ProcessedRequestIds = RequestId is { } id && !state.ProcessedRequestIds.Contains(id)
                ? [.. state.ProcessedRequestIds, id] : state.ProcessedRequestIds,
            PendingHistory = [decision]
        };
    }
}
