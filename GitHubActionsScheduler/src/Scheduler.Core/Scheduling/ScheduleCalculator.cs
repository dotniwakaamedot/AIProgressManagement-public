using Scheduler.Core.Contracts;

namespace Scheduler.Core.Scheduling;

/// <summary>
/// 定期予定を分単位で計算する。手動要求はこの判定を通さず、定期予定を維持する。
/// 呼び出し側は判定結果の次回予定と、判定に使ったタイムゾーン ID を一緒に保存する。
/// </summary>
public sealed class ScheduleCalculator : IScheduleCalculator
{
    public ScheduleState ApplyEdit(ScheduleDefinition? previous, ScheduleDefinition current,
        ScheduleState? state, DateTimeOffset savedAtUtc, TimeZoneInfo timeZone)
    {
        if ((previous is null) != (state is null) ||
            previous is not null && (previous.Id != current.Id || state!.Id != current.Id))
            throw new ArgumentException("An edit must include the previous definition and state for the same task.");

        ValidateRule(current.Schedule);
        var saved = UtcMinute(savedAtUtc);
        state ??= new ScheduleState(current.Id, null, timeZone.Id);
        bool reset = previous is null || !previous.Enabled || previous.Schedule != current.Schedule ||
                     current.Schedule is DailySchedule && state.TimeZoneId != timeZone.Id;

        if (current.Enabled && !reset)
        {
            // 名称や回収設定の変更で処理待ちの予定を飛ばさない。
            return state with
            {
                TimeZoneId = timeZone.Id,
                RetryScheduledAtUtc = current.CatchUp ? state.RetryScheduledAtUtc : null
            };
        }

        return state with
        {
            NextRunAtUtc = current.Enabled ? FirstAfter(current.Schedule, saved, timeZone) : null,
            TimeZoneId = timeZone.Id,
            RetryScheduledAtUtc = null
        };
    }

    public ScheduleEvaluation Evaluate(ScheduleDefinition schedule, ScheduleState state,
        DateTimeOffset nowUtc, TimeZoneInfo timeZone)
    {
        if (schedule.Id != state.Id)
            throw new ArgumentException("The schedule and state must refer to the same task.", nameof(state));
        if (!schedule.Enabled)
            return new(ScheduleAction.Disabled, null, null);

        ValidateRule(schedule.Schedule);
        var now = UtcMinute(nowUtc);
        if (schedule.Schedule is DailySchedule && state.TimeZoneId != timeZone.Id)
            return new(ScheduleAction.NotDue, null, FirstAfter(schedule.Schedule, now, timeZone));

        if (state.NextRunAtUtc is not { } first || UtcMinute(first) != first)
            throw new ArgumentException("An enabled schedule requires a UTC minute for its next run.", nameof(state));
        if (first > now)
            return new(ScheduleAction.NotDue, null, first);

        var (last, next, count) = schedule.Schedule switch
        {
            IntervalSchedule interval => DueIntervals(first, now, interval.IntervalMinutes),
            DailySchedule daily => DueDays(first, now, daily.LocalTime, timeZone),
            _ => throw new NotSupportedException()
        };
        var action = last == now || schedule.CatchUp ? ScheduleAction.Evaluate : ScheduleAction.SkipMissed;
        return new(action, last, next, new ScheduleWindow(first, last, count, count - 1));
    }

    private static DateTimeOffset FirstAfter(ScheduleRule rule, DateTimeOffset saved, TimeZoneInfo zone)
    {
        if (rule is IntervalSchedule interval)
        {
            // 過去の初回指定も位相を維持する。例えば毎時17分なら再有効化後も17分。
            var anchor = interval.FirstRunAtUtc ?? saved;
            return anchor > saved ? anchor : DueIntervals(anchor, saved, interval.IntervalMinutes).Next;
        }

        var time = ((DailySchedule)rule).LocalTime;
        var date = LocalDate(saved, zone);
        var today = DailyUtc(date, time, zone);
        return today > saved ? today : DailyUtc(date.AddDays(1), time, zone);
    }

    private static (DateTimeOffset Last, DateTimeOffset Next, long Count) DueIntervals(
        DateTimeOffset first, DateTimeOffset now, int minutes)
    {
        long period = minutes * TimeSpan.TicksPerMinute;
        long elapsed = (now - first).Ticks / period;
        var last = first.AddTicks(elapsed * period);
        return (last, last.AddTicks(period), elapsed + 1);
    }

    private static (DateTimeOffset Last, DateTimeOffset Next, long Count) DueDays(
        DateTimeOffset first, DateTimeOffset now, TimeOnly time, TimeZoneInfo zone)
    {
        var last = first;
        long count = 1;
        while (true)
        {
            // UTC で24時間ずつ進めると夏時間の前後で現地時刻がずれる。
            var next = DailyUtc(LocalDate(last, zone).AddDays(1), time, zone);
            if (next > now)
                return (last, next, count);

            last = next;
            count++;
        }
    }

    private static DateOnly LocalDate(DateTimeOffset utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, zone).DateTime);

    private static DateTimeOffset DailyUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);

        // 重複する時刻は UTC オフセットの大きい方が先に訪れる。
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static DateTimeOffset UtcMinute(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero)
            throw new ArgumentException("Expected UTC.", nameof(value));
        return value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMinute));
    }

    private static void ValidateRule(ScheduleRule rule)
    {
        switch (rule)
        {
            case IntervalSchedule interval when interval.IntervalMinutes > 0 &&
                (interval.FirstRunAtUtc is not { } first || UtcMinute(first) == first):
            case DailySchedule daily when daily.LocalTime.Ticks % TimeSpan.TicksPerMinute == 0:
                return;
            default:
                throw new ArgumentException("Use a positive interval and minute-aligned schedule times.", nameof(rule));
        }
    }
}
