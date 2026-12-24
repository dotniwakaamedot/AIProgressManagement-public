using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.Storage;

internal static class SnapshotValidator
{
    private static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition)
            throw new InvalidDataException("スケジューラの設定または状態が不正です。");
    }

    private static bool Text(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Any(char.IsControl);

    private static bool Utc(DateTimeOffset? value) =>
        value is null || (value != default(DateTimeOffset) && value.Value.Offset == TimeSpan.Zero);

    private static bool Minute(DateTimeOffset? value) =>
        value is null || (Utc(value) && value.Value.Ticks % TimeSpan.TicksPerMinute == 0);

    private static bool Host(string host) => Text(host) && !host.EndsWith('.') &&
        host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') &&
        Uri.CheckHostName(host) == UriHostNameType.Dns;

    private static string Repository(RepositoryKey key)
    {
        Require(key != null && Host(key.Host) && Text(key.Repository) &&
            !key.Repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase));
        var parts = key.Repository.Split('/');
        Require(parts.Length == 2 && parts.All(p => p.Length > 0 && p is not ("." or "..") &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')));
        return $"{key.Host}/{key.Repository}".ToUpperInvariant();
    }

    private static string Target(WorkflowTarget target)
    {
        Require(target != null && Text(target.Workflow) && Text(target.Ref) &&
            !target.Workflow.Contains('/') && !target.Workflow.Contains('\\') &&
            (target.Workflow.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
             target.Workflow.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)));
        return Repository(target.Repository);
    }

    public static void Validate(SchedulerSnapshot data)
    {
        var state = data.State;
        Require(data.Schedules.SchemaVersion == SchedulerJson.SchemaVersion &&
            data.Settings.SchemaVersion == SchedulerJson.SchemaVersion &&
            state.SchemaVersion == SchedulerJson.SchemaVersion &&
            state.Generation >= 0 && state.Revision >= 0 &&
            state.Generation == data.Settings.Generation && state.Generation == data.Schedules.Generation);
        Require(data.Schedules.Schedules != null && data.Settings.Repositories != null &&
            state.Schedules != null && state.Reservations != null && state.TrackedRuns != null &&
            state.ProcessedRequestIds != null && state.RateLimits != null && state.PendingHistory != null);

        var repositories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var settings in data.Settings.Repositories)
            Require(settings != null && settings.MaxConcurrentJobs > 0 && repositories.Add(Repository(settings.Repository)));

        var definitions = new Dictionary<string, ScheduleDefinition>(StringComparer.Ordinal);
        foreach (var task in data.Schedules.Schedules)
        {
            Require(task != null && Text(task.Id) && Text(task.Name) && definitions.TryAdd(task.Id, task) &&
                repositories.Contains(Target(task.Target)));
            Require(task.Schedule switch
            {
                IntervalSchedule interval => interval.IntervalMinutes > 0 && Minute(interval.FirstRunAtUtc),
                DailySchedule daily => daily.LocalTime.Ticks % TimeSpan.TicksPerMinute == 0,
                _ => false
            });
            Require(task.Inputs != null && task.Inputs.All(input => Text(input.Key) &&
                input.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False));
        }

        foreach (var entry in state.Schedules)
        {
            Require(entry != null && Text(entry.Id) && Text(entry.TimeZoneId));
            Require(definitions.Remove(entry.Id, out var task));
            Require(task.Enabled == entry.NextRunAtUtc.HasValue && Minute(entry.NextRunAtUtc) &&
                Minute(entry.RetryScheduledAtUtc) && Utc(entry.LastEvaluatedAtUtc) && Utc(entry.LastDispatchedAtUtc));
        }
        Require(definitions.Count == 0 && Utc(state.LastStartedAtUtc) && Utc(state.LastSucceededAtUtc));

        // 予約と追跡で同じ Run を共有できるのは、同じ判定を表す場合だけ。
        var owners = new Dictionary<(string Repository, long RunId), Guid>();
        void RegisterRun(string repository, long runId, Guid decisionId)
        {
            var key = (repository, runId);
            Require(owners.TryAdd(key, decisionId) || owners[key] == decisionId);
        }

        // 削除後や対象変更後も予約時の対象が正しい。現在の設定への参照は要求しない。
        var pending = new Dictionary<Guid, Reservation>();
        var occurrences = new HashSet<(string, DateTimeOffset)>();
        var requests = new HashSet<Guid>();
        foreach (var reservation in state.Reservations)
        {
            Require(reservation != null && reservation.DecisionId != Guid.Empty &&
                pending.TryAdd(reservation.DecisionId, reservation) && Text(reservation.TaskId));
            var repository = Target(reservation.Target);
            Require(Utc(reservation.ReservedAtUtc) && Utc(reservation.ExpiresAtUtc) &&
                reservation.ExpiresAtUtc > reservation.ReservedAtUtc && reservation.RunId is null or > 0);
            if (reservation.RunId is { } runId)
                RegisterRun(repository, runId, reservation.DecisionId);
            if (reservation.ScheduledAtUtc is { } scheduled)
                Require(Minute(scheduled) && reservation.RequestId == null && occurrences.Add((reservation.TaskId, scheduled)));
            else
                Require(reservation.RequestId is { } request && request != Guid.Empty && requests.Add(request));
        }

        var tracked = new HashSet<Guid>();
        foreach (var run in state.TrackedRuns)
        {
            Require(run != null && run.DecisionId != Guid.Empty && tracked.Add(run.DecisionId) && run.RunId > 0);
            var repository = Target(run.Target);
            RegisterRun(repository, run.RunId, run.DecisionId);
            if (pending.TryGetValue(run.DecisionId, out var reservation))
                Require(run.RunId == reservation.RunId && repository == Target(reservation.Target) &&
                    run.Target.Workflow == reservation.Target.Workflow && run.Target.Ref == reservation.Target.Ref);
        }

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var limit in state.RateLimits)
            Require(limit != null && Host(limit.Host) && hosts.Add(limit.Host) && Utc(limit.RetryAfterUtc));

        var processed = new HashSet<Guid>();
        foreach (var id in state.ProcessedRequestIds)
            Require(id != Guid.Empty && processed.Add(id));

        foreach (var record in state.PendingHistory)
        {
            Require(record != null && record.SchemaVersion == SchedulerJson.SchemaVersion &&
                record.DecisionId != Guid.Empty && Text(record.TaskId) && Text(record.TaskName) &&
                Utc(record.EvaluatedAtUtc) && Minute(record.ScheduledAtUtc) && record.RunId is null or > 0);
            Target(record.Target);
            if (record.Window is { } window)
                Require(Minute(window.FirstAtUtc) && Minute(window.LastAtUtc) && window.FirstAtUtc <= window.LastAtUtc &&
                    window.DueCount > 0 && window.AggregatedCount >= 0 && window.AggregatedCount <= window.DueCount);
            if (record.Resolution is { } resolution)
                Require(resolution.DecisionId == record.DecisionId && Utc(resolution.ResolvedAtUtc) &&
                    Text(resolution.Reason) &&
                    (resolution.Kind == ResolutionKind.LinkRun ? resolution.RunId is > 0 : resolution.RunId == null));
        }
    }
}
