using Scheduler.Core.Contracts;
using Scheduler.GUI.Monitoring;
using Scheduler.GUI.Schedules;

namespace Scheduler.GUI.RepositorySettingsView;

internal sealed record RepositoryRow(RepositorySettings Settings, SlotUsage? Slots, string Affected, ReadStatus? Failure)
{
    public string Name => $"{Settings.Repository.Host}/{Settings.Repository.Repository}";
    public string CountQueued => Settings.CountQueuedJobs ? "含む" : "除外";
    public string Running => Slots?.Running.ToString() ??
        (Failure is { } reason ? $"未取得（{MonitorText.Read(reason)}）" : "未取得");
    public string Queued => Slots?.Queued.ToString() ?? "未取得";
    public string Reserved => Slots?.Reserved.ToString() ?? "未取得";
    public string Used => Usage(Settings.MaxConcurrentJobs, Settings.CountQueuedJobs).Used;
    public string Available => Usage(Settings.MaxConcurrentJobs, Settings.CountQueuedJobs).Available;

    public (string Used, string Available) Usage(int limit, bool includeQueued)
    {
        if (Slots is null)
            return ("未取得", "未取得");
        long used = (long)Slots.Running + Slots.Reserved + (includeQueued ? Slots.Queued : 0);
        return (used.ToString(), Math.Max(0, limit - used).ToString());
    }

    public static RepositoryKey Normalize(RepositoryKey key) =>
        new(key.Host.Trim().ToLowerInvariant(), key.Repository.Trim().ToLowerInvariant());

    public static RepositoryRow[] Create(EditorData data)
    {
        var schedules = data.Snapshot.Schedules.Schedules.ToLookup(s => Normalize(s.Target.Repository));
        var usage = data.Usage.ToDictionary(pair => Normalize(pair.Key), pair => pair.Value);
        var failures = data.Failures.ToDictionary(pair => Normalize(pair.Key), pair => pair.Value);
        return data.Snapshot.Settings.Repositories.Select(settings =>
        {
            var key = Normalize(settings.Repository);
            var names = schedules[key].Select(s => $"{s.Name} ({s.Id})");
            return new RepositoryRow(settings, usage.GetValueOrDefault(key),
                schedules.Contains(key) ? string.Join("、", names) : "なし",
                failures.TryGetValue(key, out var status) ? status : null);
        }).ToArray();
    }
}
