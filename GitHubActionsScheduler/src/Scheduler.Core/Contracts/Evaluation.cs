namespace Scheduler.Core.Contracts;

public enum ScheduleAction { NotDue, Evaluate, SkipMissed, Disabled }

public sealed record ScheduleEvaluation(
    ScheduleAction Action, DateTimeOffset? ScheduledAtUtc, DateTimeOffset? NextRunAtUtc,
    ScheduleWindow? Window = null);

public interface IScheduleCalculator
{
    ScheduleState ApplyEdit(ScheduleDefinition? previous, ScheduleDefinition current,
        ScheduleState? state, DateTimeOffset savedAtUtc, TimeZoneInfo timeZone);
    ScheduleEvaluation Evaluate(ScheduleDefinition schedule, ScheduleState state,
        DateTimeOffset nowUtc, TimeZoneInfo timeZone);
}

public enum CapacityStatus { Unavailable, Available, LimitReached, WorkerActive, UnresolvedReservation }

public sealed record CapacityDecision(CapacityStatus Status, SlotUsage? Slots);

public interface ICapacityEvaluator
{
    CapacityDecision Evaluate(ScheduleDefinition schedule, RepositorySettings settings,
        ApiRead<RepositoryActivity> activity, IReadOnlyList<Reservation> reservations);
}
