using Scheduler.Core.Contracts;

namespace Scheduler.Core.Capacity;

/// <summary>1リポジトリの完全な稼働情報と、全リポジトリの未解放予約から判定する。</summary>
public sealed class CapacityEvaluator : ICapacityEvaluator
{
    private static readonly CapacityDecision Unavailable = new(CapacityStatus.Unavailable, null);

    public CapacityDecision Evaluate(ScheduleDefinition schedule, RepositorySettings settings,
        ApiRead<RepositoryActivity> activity, IReadOnlyList<Reservation> reservations)
    {
        var repository = schedule.Target.Repository;
        if (activity is not { Status: ReadStatus.Complete, Data: { Runs: not null } data } ||
            settings.MaxConcurrentJobs < 1 || !SameRepository(repository, settings.Repository) ||
            !SameRepository(repository, data.Repository))
            return Unavailable;

        var running = 0;
        var queued = 0;
        var reserved = 0;
        var workerActive = false;
        var unresolved = false;

        // 予約と突き合わせるキーは、このリポジトリの確定した Run ID のみ。
        var runs = new Dictionary<long, WorkflowRun>();
        var jobs = new Dictionary<long, (long RunId, ActionStatus Status)>();
        var reflected = new HashSet<long>();
        foreach (var run in data.Runs)
        {
            if (run is not { Id: > 0, Jobs: not null } || !Enum.IsDefined(run.Status) ||
                string.IsNullOrWhiteSpace(run.Workflow))
                return Unavailable;

            if (!runs.TryAdd(run.Id, run))
            {
                var previous = runs[run.Id];
                if (previous.Status != run.Status || previous.Workflow != run.Workflow ||
                    !previous.Jobs.SequenceEqual(run.Jobs))
                    return Unavailable;
                continue;
            }

            var activeJob = false;
            foreach (var job in run.Jobs)
            {
                if (job is not { Id: > 0 } || !Enum.IsDefined(job.Status))
                    return Unavailable;
                if (!jobs.TryAdd(job.Id, (run.Id, job.Status)))
                {
                    if (jobs[job.Id] != (run.Id, job.Status))
                        return Unavailable;
                    continue;
                }

                if (job.Status == ActionStatus.Completed)
                    continue;
                if (run.Status == ActionStatus.Completed)
                    return Unavailable;
                activeJob = true;
                if (job.Status == ActionStatus.InProgress)
                    running++;
                else
                    queued++;
            }

            if (run.Status != ActionStatus.Completed)
            {
                workerActive |= IsWorker(run.Workflow);
                // 直列 Job の切替中は実行数が一時的にゼロでも1枠を保持する。
                if (!activeJob && run.Jobs.Count > 0)
                    reserved++;
            }
            if (run.Status == ActionStatus.Completed || run.Jobs.Count > 0)
                reflected.Add(run.Id);
        }

        var decisions = new Dictionary<Guid, Reservation>();
        foreach (var reservation in reservations)
        {
            if (reservation?.Target?.Repository is null || !Enum.IsDefined(reservation.Status))
                return Unavailable;
            if (!decisions.TryAdd(reservation.DecisionId, reservation))
            {
                if (decisions[reservation.DecisionId] != reservation)
                    return Unavailable;
                continue;
            }

            // 設定編集で送信先が変わっても、未解決の要求は元のタスク ID を止める。
            var confirmed = reservation.Status == ReservationStatus.Dispatched && reservation.RunId is > 0;
            if (!confirmed && reservation.TaskId == schedule.Id)
                unresolved = true;
            if (!SameRepository(repository, reservation.Target.Repository))
                continue;

            if (confirmed && reflected.Contains(reservation.RunId!.Value))
                continue;

            // 期限だけで解放しない。Run だけが現れても Job が見えるまでは予約を数える。
            reserved++;
            workerActive |= IsWorker(reservation.Target.Workflow);
        }

        // 待機を除外した場合も表示用内訳には実数を残す。
        var slots = new SlotUsage(running, queued, reserved, settings.MaxConcurrentJobs, settings.CountQueuedJobs);
        var used = (long)running + reserved + (settings.CountQueuedJobs ? queued : 0);
        if (unresolved)
            return new(CapacityStatus.UnresolvedReservation, slots);
        if (workerActive && IsWorker(schedule.Target.Workflow))
            return new(CapacityStatus.WorkerActive, slots);
        return new(used >= settings.MaxConcurrentJobs ? CapacityStatus.LimitReached : CapacityStatus.Available, slots);
    }

    private static bool SameRepository(RepositoryKey left, RepositoryKey right) =>
        left is not null && right is not null &&
        SamePart(left.Host, right.Host) && SamePart(left.Repository, right.Repository);

    private static bool SamePart(string left, string right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool IsWorker(string workflow) =>
        string.Equals(Path.GetFileName(workflow), "codex-issues.yml", StringComparison.OrdinalIgnoreCase);
}
