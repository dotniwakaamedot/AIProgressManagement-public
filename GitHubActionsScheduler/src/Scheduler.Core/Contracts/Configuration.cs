using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scheduler.Core.Contracts;

public sealed record RepositoryKey(string Host, string Repository);

public sealed record WorkflowTarget(RepositoryKey Repository, string Workflow, string Ref);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(IntervalSchedule), "interval")]
[JsonDerivedType(typeof(DailySchedule), "daily")]
public abstract record ScheduleRule;

public sealed record IntervalSchedule(int IntervalMinutes, DateTimeOffset? FirstRunAtUtc = null) : ScheduleRule;

public sealed record DailySchedule(TimeOnly LocalTime) : ScheduleRule;

public sealed record ScheduleDefinition(
    string Id, string Name, bool Enabled, WorkflowTarget Target,
    ScheduleRule Schedule, bool CatchUp, IReadOnlyDictionary<string, JsonElement> Inputs);

public sealed record RepositorySettings(RepositoryKey Repository, int MaxConcurrentJobs, bool CountQueuedJobs);

public sealed record SchedulesFile(int SchemaVersion, long Generation, IReadOnlyList<ScheduleDefinition> Schedules);

public sealed record RepositorySettingsFile(
    int SchemaVersion, long Generation, IReadOnlyList<RepositorySettings> Repositories);
