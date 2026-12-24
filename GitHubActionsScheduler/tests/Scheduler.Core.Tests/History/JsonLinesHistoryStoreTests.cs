using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.History;

namespace Scheduler.Core.Tests.History;

[TestClass]
public sealed class JsonLinesHistoryStoreTests
{
    private readonly string directory = Directory.CreateTempSubdirectory("scheduler-history-").FullName;
    private readonly DateOnly day = new(2026, 12, 13);
    private readonly DecisionRecord accepted = JsonSerializer.Deserialize<DecisionRecord>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "v1", "2026-12-13.jsonl")),
        SchedulerJson.Options)!;
    private JsonLinesHistoryStore Store => new(directory);
    private string FileName => Path.Combine(directory, "2026-12-13.jsonl");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, recursive: true);

    [TestMethod]
    public async Task SampleRoundTripsWithoutLosingAcceptanceWhenRunFinishes()
    {
        await Store.AppendAsync(accepted, default);
        Assert.AreEqual(accepted, await Store.ReadAsync(day, default).SingleAsync());

        var running = accepted with { RunStatus = ActionStatus.InProgress };
        var failed = running with { RunStatus = ActionStatus.Completed, Conclusion = "failure" };
        await Store.AppendAsync(running, default);
        await Store.AppendAsync(failed, default);
        await Store.AppendAsync(accepted, default);
        await Store.AppendAsync(failed, default);

        Assert.AreEqual(failed, await Store.ReadAsync(day, default).SingleAsync());
        var lines = File.ReadAllLines(FileName);
        Assert.AreEqual(3, lines.Length);
        Assert.AreEqual(accepted, JsonSerializer.Deserialize<DecisionRecord>(lines[0], SchedulerJson.Options));
        Assert.AreEqual(failed, JsonSerializer.Deserialize<DecisionRecord>(lines[2], SchedulerJson.Options));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            Store.AppendAsync(failed with { Conclusion = "success" }, default));
    }

    [TestMethod]
    public async Task AllDecisionKindsAndManualRequestIdentitiesRemainDistinct()
    {
        (DecisionResult Result, DecisionReason Reason)[] cases =
        [
            (DecisionResult.SkippedCapacity, DecisionReason.LimitReached),
            (DecisionResult.SkippedDisabled, DecisionReason.Disabled),
            (DecisionResult.SkippedDuplicate, DecisionReason.AlreadyProcessed),
            (DecisionResult.ApiError, DecisionReason.ReadFailed),
            (DecisionResult.AuthError, DecisionReason.AuthenticationFailed),
            (DecisionResult.DispatchError, DecisionReason.Rejected),
            (DecisionResult.DispatchUnknown, DecisionReason.ResponseLost),
            (DecisionResult.SkippedCatchUp, DecisionReason.CatchUpDisabled),
            (DecisionResult.WouldDispatch, DecisionReason.DryRun)
        ];
        var expected = new List<DecisionRecord>();
        foreach (var (result, reason) in cases)
        {
            var manual = result != DecisionResult.SkippedCatchUp;
            var record = accepted with
            {
                DecisionId = Guid.NewGuid(), Result = result, Reason = reason, RunId = null, RunStatus = null,
                Slots = null, Trigger = manual ? Trigger.Manual : Trigger.CatchUp,
                ScheduledAtUtc = manual ? null : accepted.ScheduledAtUtc, Window = manual ? null : accepted.Window,
                RequestId = manual ? Guid.NewGuid() : null
            };
            await Store.AppendAsync(record, default);
            expected.Add(record);
        }
        CollectionAssert.AreEquivalent(expected, await Store.ReadAsync(day, default).ToListAsync());
    }

    [TestMethod]
    public async Task ConflictingDecisionIdFailsWithoutChangingOriginal()
    {
        await Store.AppendAsync(accepted, default);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            Store.AppendAsync(accepted with { TaskId = "different" }, default));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            Store.AppendAsync(accepted with { RunId = 800 }, default));
        var original = File.ReadAllText(FileName);
        File.AppendAllText(FileName, original);
        Assert.AreEqual(accepted, await Store.ReadAsync(day, default).SingleAsync());
        File.AppendAllText(FileName, original.Replace("check-001", "other-task"));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(async () =>
            await Store.ReadAsync(day, default).ToListAsync());
    }

    [TestMethod]
    public async Task UtcMidnightStartsNewFileButLaterResolutionBelongsToOriginalDecision()
    {
        var midnight = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
        var pending = accepted with
        {
            Result = DecisionResult.DispatchUnknown, Reason = DecisionReason.ResponseLost,
            RunId = null, RunStatus = null, EvaluatedAtUtc = midnight.AddTicks(-1)
        };
        var tomorrow = accepted with { DecisionId = Guid.NewGuid(), EvaluatedAtUtc = midnight };
        Assert.AreEqual(0, await Store.ReadAsync(day, default).CountAsync());
        await Store.AppendAsync(pending, default);
        await Store.AppendAsync(tomorrow, default);
        var linked = pending with
        {
            RunId = 500, Resolution = new(pending.DecisionId, ResolutionKind.LinkRun,
                "GitHub の実行記録で対象と Run ID の一致を確認", midnight.AddMinutes(1), 500)
        };
        await Store.AppendAsync(linked, default);
        Assert.AreEqual(linked, await Store.ReadAsync(day, default).SingleAsync());
        Assert.AreEqual(tomorrow, await Store.ReadAsync(day.AddDays(1), default).SingleAsync());
        Assert.AreEqual(2, File.ReadAllLines(FileName).Length);
    }

    [TestMethod]
    public async Task ConfirmedRejectionCannotGainARunLater()
    {
        var pending = accepted with
        {
            Result = DecisionResult.DispatchUnknown, Reason = DecisionReason.Interrupted,
            RunId = null, RunStatus = null
        };
        var resolved = pending with
        {
            Resolution = new(pending.DecisionId, ResolutionKind.ConfirmNotAccepted,
                "GitHub の監査記録で未受理を確認", pending.EvaluatedAtUtc.AddMinutes(5))
        };
        await Store.AppendAsync(pending, default);
        await Store.AppendAsync(resolved, default);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            Store.AppendAsync(resolved with { RunId = 500 }, default));
        Assert.AreEqual(resolved, await Store.ReadAsync(day, default).SingleAsync());
    }

    [TestMethod]
    public async Task UnknownTextAndPseudoSecretsDoNotReachDiskOrDisplay()
    {
        var unsafeRecord = accepted with
        {
            TaskId = "ghp_FAKE_001",
            TaskName = "Authorization Bearer FAKE_002",
            Target = new(new("https://user:FAKE_003@host", "owner/github_pat_FAKE_004"),
                "gh api stdout FAKE_005", "refs/heads/secret_FAKE_006"),
            RunStatus = ActionStatus.Completed, Conclusion = "raw failure FAKE_007",
            Resolution = new(accepted.DecisionId, ResolutionKind.LinkRun,
                "inputs: {\"value\":\"FAKE_008\"}\nerror text", accepted.EvaluatedAtUtc, accepted.RunId)
        };
        await Store.AppendAsync(unsafeRecord, default);
        var text = File.ReadAllText(FileName);
        Assert.IsFalse(text.Contains("FAKE") || text.Contains("inputs") || text.Contains("error text"));
        var visible = await Store.ReadAsync(day, default).SingleAsync();
        Assert.AreEqual("非表示", visible.Resolution!.Reason);
        Assert.AreEqual(accepted.DecisionId, visible.DecisionId);
        Assert.AreEqual(accepted.Reason, visible.Reason);

        File.WriteAllText(FileName, JsonSerializer.Serialize(unsafeRecord, SchedulerJson.Options));
        Assert.AreEqual(visible, await Store.ReadAsync(day, default).SingleAsync());
    }

    [TestMethod]
    public async Task TruncatedTailIsNotOverwrittenOrIncludedInErrorMessages()
    {
        await Store.AppendAsync(accepted, default);
        File.AppendAllText(FileName, "{\"FAKE_SECRET\":");
        var before = File.ReadAllBytes(FileName);
        var failure = await Assert.ThrowsExceptionAsync<InvalidDataException>(async () =>
            await Store.ReadAsync(day, default).ToListAsync());
        Assert.IsFalse(failure.ToString().Contains("FAKE_SECRET"));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            Store.AppendAsync(accepted with { DecisionId = Guid.NewGuid() }, default));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(FileName));
    }

    [TestMethod]
    public async Task ValidLastLineWithoutTerminatorCanBeFollowedByAnotherRecord()
    {
        File.WriteAllText(FileName, JsonSerializer.Serialize(accepted, SchedulerJson.Options));
        await Store.AppendAsync(accepted with { DecisionId = Guid.NewGuid() }, default);
        Assert.AreEqual(2, await Store.ReadAsync(day, default).CountAsync());
    }

    [TestMethod]
    public async Task LockedFileAndCancellationAreReportedToCaller()
    {
        await Store.AppendAsync(accepted, default);
        using (File.Open(FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsExceptionAsync<IOException>(() =>
                Store.AppendAsync(accepted with { DecisionId = Guid.NewGuid() }, default));
        }
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() =>
            Store.AppendAsync(accepted, new CancellationToken(true)));
        Assert.AreEqual(accepted, await Store.ReadAsync(day, default).SingleAsync());
    }

    [TestMethod]
    public async Task InvalidIdentityAndNonUtcTimestampsAreRejectedBeforeWriting()
    {
        foreach (var invalid in new[]
        {
            accepted with { SchemaVersion = 2 },
            accepted with { DecisionId = Guid.Empty },
            accepted with { EvaluatedAtUtc = accepted.EvaluatedAtUtc.ToOffset(TimeSpan.FromHours(9)) },
            accepted with { Resolution = new(Guid.NewGuid(), ResolutionKind.ConfirmNotAccepted,
                "GitHub の監査記録で未受理を確認", accepted.EvaluatedAtUtc) }
        })
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => Store.AppendAsync(invalid, default));
        Assert.IsFalse(File.Exists(FileName));
    }
}
