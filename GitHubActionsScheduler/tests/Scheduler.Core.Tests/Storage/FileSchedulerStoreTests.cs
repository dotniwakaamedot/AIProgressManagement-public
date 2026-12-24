using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.Storage;

namespace Scheduler.Core.Tests.Storage;

[TestClass]
public sealed class FileSchedulerStoreTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("scheduler-storage-");
    private string Folder => Path.Combine(root.FullName, "data");
    private FileSchedulerStore Store => new(Folder);
    private string StateFile => Path.Combine(Folder, "state.json");
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestCleanup]
    public void Cleanup() => root.Delete(recursive: true);

    private async Task<IStoreSession> Acquire() =>
        await Store.TryAcquireAsync(Token) ?? throw new AssertFailedException("Unexpected lock contention");

    private async Task<SchedulerSnapshot> Seed(IStoreSession session)
    {
        await session.InitializeAsync(Token);
        foreach (var name in new[] { "schedules.json", "repository-settings.json", "state.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "examples", "v1", name), Path.Combine(Folder, name), true);
        return await session.LoadAsync(Token);
    }

    [TestMethod]
    public async Task OnlyExplicitInitializationInAnEmptyDirectoryCreatesData()
    {
        await using var session = await Acquire();
        await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => session.LoadAsync(Token));
        var fresh = await session.InitializeAsync(Token);
        Assert.AreEqual(0L, fresh.State.Revision);
        Assert.AreEqual(0, fresh.Schedules.Schedules.Count);
        Assert.AreEqual(0, (await session.LoadAsync(Token)).State.Reservations.Count);
        File.Delete(StateFile);
        await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => session.LoadAsync(Token));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.InitializeAsync(Token));
        Assert.IsFalse(File.Exists(StateFile));
    }

    [TestMethod]
    public async Task ACopyMovedToAnotherDirectoryDoesNotBecomeASecondLiveStore()
    {
        Assert.ThrowsException<ArgumentException>(() => new FileSchedulerStore("relative"));
        Assert.ThrowsException<ArgumentException>(() => new FileSchedulerStore(AppContext.BaseDirectory));
        await using (var session = await Acquire())
            await Seed(session);
        var other = Path.Combine(root.FullName, "other");
        Directory.Move(Folder, other);
        await using var copy = await new FileSchedulerStore(other).TryAcquireAsync(Token);
        Assert.IsNotNull(copy);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => copy.LoadAsync(Token));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => copy.InitializeAsync(Token));
    }

    [TestMethod]
    public async Task SaveAdvancesBothVersionsAndPreservesReservationsAcrossEditAndDelete()
    {
        await using var session = await Acquire();
        var initial = await Seed(session);
        var original = initial.State.Reservations.Single();
        var definition = initial.Schedules.Schedules[0];
        var changed = definition with { Target = definition.Target with { Ref = "topic" } };
        var edited = await session.SaveSettingsAsync(initial with
        {
            Schedules = initial.Schedules with { Schedules = [changed, initial.Schedules.Schedules[1]] },
            State = initial.State with { Reservations = [], TrackedRuns = [] }
        }, 3, 8, Token);
        Assert.AreEqual(4L, edited.State.Generation);
        Assert.AreEqual(9L, edited.State.Revision);
        Assert.AreEqual("topic", edited.Schedules.Schedules[0].Target.Ref);
        Assert.AreEqual(original, (await session.LoadAsync(Token)).State.Reservations.Single());

        await session.SaveSettingsAsync(edited with
        {
            Schedules = edited.Schedules with { Schedules = [] },
            Settings = edited.Settings with { Repositories = [] },
            State = edited.State with { Schedules = [], Reservations = [] }
        }, 4, 9, Token);
        var saved = await session.LoadAsync(Token);
        Assert.AreEqual(0, saved.State.Schedules.Count);
        Assert.AreEqual(original, saved.State.Reservations.Single());
        Assert.AreEqual(original.DecisionId, saved.State.TrackedRuns.Single().DecisionId);
        Assert.AreEqual(5L, saved.State.Generation);
        Assert.AreEqual(saved.State.Generation, saved.Schedules.Generation);
        Assert.AreEqual(saved.State.Generation, saved.Settings.Generation);
        Assert.AreEqual(10L, saved.State.Revision);
        await Assert.ThrowsExceptionAsync<StoreConflictException>(() => session.SaveSettingsAsync(edited, 4, 9, Token));
    }

    private static SchedulerState ReserveAndAdvance(SchedulerState state)
    {
        var due = state.Schedules[0];
        var pending = state.Reservations.Single() with
        {
            DecisionId = Guid.NewGuid(), ScheduledAtUtc = due.NextRunAtUtc, RunId = null,
            Status = ReservationStatus.Reserved
        };
        return state with
        {
            Schedules = [due with { NextRunAtUtc = due.NextRunAtUtc!.Value.AddMinutes(5) }, state.Schedules[1]],
            Reservations = [.. state.Reservations, pending]
        };
    }

    [TestMethod]
    public async Task ReservationAndNextOccurrenceAdvanceTogetherAndRejectStaleEditors()
    {
        SchedulerSnapshot editing;
        await using (var gui = await Acquire())
            editing = await Seed(gui);
        var updated = ReserveAndAdvance(editing.State);
        await using (var dispatcher = await Acquire())
        {
            var result = await dispatcher.SaveStateAsync(updated, 8, Token);
            Assert.AreEqual(9L, result.Revision);
            Assert.AreEqual(3L, result.Generation);
        }

        await using var reopened = await Acquire();
        await Assert.ThrowsExceptionAsync<StoreConflictException>(() => reopened.SaveSettingsAsync(editing, 3, 8, Token));
        await Assert.ThrowsExceptionAsync<StoreConflictException>(() => reopened.SaveStateAsync(editing.State, 8, Token));
        var actual = (await reopened.LoadAsync(Token)).State;
        Assert.AreEqual(updated.Schedules[0], actual.Schedules[0]);
        Assert.AreEqual(updated.Reservations[1], actual.Reservations[1]);
        Assert.AreEqual(9L, actual.Revision);
    }

    [TestMethod]
    public async Task AWriterFailureDuringSerializationLeavesNoPartialStateOrTemporaryFiles()
    {
        await using var session = await Acquire();
        var original = await Seed(session);
        var updated = ReserveAndAdvance(original.State);
        var before = File.ReadAllBytes(StateFile);
        var failing = updated with { Reservations = new FailingList<Reservation>(updated.Reservations) };
        var error = await Assert.ThrowsExceptionAsync<IOException>(() => session.SaveStateAsync(failing, 8, Token));
        Assert.AreEqual(unchecked((int)0x80070070), error.HResult);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(StateFile));
        Assert.AreEqual(0, Directory.GetFiles(Folder, "*.tmp").Length);
        Assert.AreEqual(8L, (await session.LoadAsync(Token)).State.Revision);
    }

    // 初回の整合性検証を通し、シリアライズ中の読み出しでディスク満杯相当の例外を発生させる。
    private sealed class FailingList<T>(IReadOnlyList<T> source) : IReadOnlyList<T>
    {
        private int passes;
        public int Count => source.Count;
        public T this[int index] => source[index];
        public IEnumerator<T> GetEnumerator()
        {
            if (++passes > 1)
                throw new IOException("Simulated disk full", unchecked((int)0x80070070));
            return source.GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [TestMethod]
    public async Task AnInterruptedSettingsReplacementBlocksLoadingAndKeepsOldReservations()
    {
        await using var session = await Acquire();
        var original = await Seed(session);
        var before = File.ReadAllBytes(StateFile);
        using (File.Open(Path.Combine(Folder, "repository-settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                await session.SaveSettingsAsync(original, 3, 8, Token);
                Assert.Fail("Replacement should fail when the destination disallows deletion.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Windows の共有違反またはアクセス拒否。以下で途中世代の拒否も確認する。
            }
        }
        CollectionAssert.AreEqual(before, File.ReadAllBytes(StateFile));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.LoadAsync(Token));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.SaveStateAsync(original.State, 8, Token));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.InitializeAsync(Token));
    }

    [DataTestMethod]
    [DataRow("schema")]
    [DataRow("generation")]
    [DataRow("duplicateSchedule")]
    [DataRow("duplicateReservation")]
    [DataRow("duplicateRepository")]
    [DataRow("unknownRepository")]
    [DataRow("unknownSchedule")]
    [DataRow("invalidInterval")]
    [DataRow("invalidZoneOffset")]
    [DataRow("invalidRun")]
    [DataRow("nullElement")]
    [DataRow("truncated")]
    public async Task CorruptOrInconsistentDataStopsLoadAndSave(string damage)
    {
        await using var session = await Acquire();
        var original = await Seed(session);
        var schedules = original.Schedules;
        var first = schedules.Schedules[0];
        var settings = original.Settings;
        var repo = settings.Repositories[0];
        var state = original.State;
        switch (damage)
        {
            case "schema": state = state with { SchemaVersion = 2 }; break;
            case "generation": schedules = schedules with { Generation = 4 }; break;
            case "duplicateSchedule": schedules = schedules with { Schedules = [first, first] }; break;
            case "duplicateReservation": state = state with { Reservations = [state.Reservations[0], state.Reservations[0]] }; break;
            case "duplicateRepository":
                settings = settings with { Repositories = [repo, repo with { Repository = new("GITHUB.EXAMPLE.COM", "Example/PROJECT") }] };
                break;
            case "unknownRepository": settings = settings with { Repositories = [] }; break;
            case "unknownSchedule": state = state with { Schedules = [state.Schedules[0]] }; break;
            case "invalidInterval":
                schedules = schedules with { Schedules = [first with { Schedule = new IntervalSchedule(0) }, schedules.Schedules[1]] };
                break;
            case "invalidZoneOffset": state = state with { LastStartedAtUtc = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)) }; break;
            case "invalidRun": state = state with { TrackedRuns = [state.TrackedRuns[0] with { RunId = 1 }] }; break;
            case "nullElement": state = state with { Reservations = [null!] }; break;
            case "truncated": break;
            default: Assert.Fail(); break;
        }
        File.WriteAllText(StateFile, damage == "truncated" ? "{" : JsonSerializer.Serialize(state, SchedulerJson.Options));
        File.WriteAllText(Path.Combine(Folder, "schedules.json"), JsonSerializer.Serialize(schedules, SchedulerJson.Options));
        File.WriteAllText(Path.Combine(Folder, "repository-settings.json"), JsonSerializer.Serialize(settings, SchedulerJson.Options));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.LoadAsync(Token));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.SaveStateAsync(original.State, 8, Token));
    }

    [DataTestMethod]
    [DataRow("reservations")]
    [DataRow("tracked")]
    [DataRow("across")]
    public async Task ARunCannotBelongToTwoDecisionsEvenWithDifferentRepositoryCasing(string collision)
    {
        await using var session = await Acquire();
        var state = (await Seed(session)).State;
        var first = state.Reservations.Single();
        var tracked = state.TrackedRuns.Single();
        var other = first with
        {
            DecisionId = Guid.NewGuid(), ScheduledAtUtc = first.ScheduledAtUtc!.Value.AddMinutes(5),
            Target = first.Target with { Repository = new("GITHUB.EXAMPLE.COM", "Example/PROJECT") }
        };
        var otherRun = tracked with { DecisionId = other.DecisionId, Target = other.Target };
        var invalid = collision switch
        {
            "reservations" => state with { Reservations = [first, other], TrackedRuns = [] },
            "tracked" => state with { Reservations = [], TrackedRuns = [tracked, otherRun] },
            "across" => state with { TrackedRuns = [otherRun] },
            _ => throw new AssertFailedException()
        };
        var before = File.ReadAllBytes(StateFile);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.SaveStateAsync(invalid, 8, Token));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(StateFile));
        File.WriteAllText(StateFile, JsonSerializer.Serialize(invalid, SchedulerJson.Options));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => session.LoadAsync(Token));
    }

    [TestMethod]
    public async Task ARunCanBeTrackedForItsOwnReservationAndReusedInAnotherRepository()
    {
        await using var session = await Acquire();
        var state = (await Seed(session)).State;
        var tracked = state.TrackedRuns.Single();
        var alias = tracked with
        {
            Target = tracked.Target with { Repository = new("GITHUB.EXAMPLE.COM", "Example/PROJECT") }
        };
        var other = tracked with
        {
            DecisionId = Guid.NewGuid(),
            Target = tracked.Target with { Repository = new("github.example.com", "example/another") }
        };
        await session.SaveStateAsync(state with { TrackedRuns = [alias, other] }, 8, Token);
        var saved = (await session.LoadAsync(Token)).State;
        Assert.AreEqual(alias.DecisionId, saved.Reservations.Single().DecisionId);
        CollectionAssert.AreEqual(new[] { alias, other }, saved.TrackedRuns.ToArray());
    }

    [TestMethod]
    public async Task SessionLifetimeAndCancellationProtectAllWriters()
    {
        var first = await Acquire();
        Assert.IsNull(await Store.TryAcquireAsync(Token));
        await first.DisposeAsync();
        await using var second = await Acquire();
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => first.InitializeAsync(Token));
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => second.InitializeAsync(new CancellationToken(true)));
        await second.InitializeAsync(Token);
    }

    [TestMethod]
    public async Task AnotherWindowsProcessBlocksAllWritersUntilAbnormalExit()
    {
        await using (var initial = await Acquire())
            await Seed(initial);

        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = Folder,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference = 'Stop'; " +
                "$lock = [IO.File]::Open('.scheduler.lock', 'Open', 'ReadWrite', 'None'); " +
                "[Console]::WriteLine('locked'); [Console]::ReadLine()"
            }
        };
        using var owner = Process.Start(start)!;
        try
        {
            Assert.AreEqual("locked", await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.IsNull(await Store.TryAcquireAsync(Token));
        }
        finally
        {
            if (!owner.HasExited)
                owner.Kill();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        // Windows では強制終了通知の直後にファイルハンドルが解放中の場合がある。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        IStoreSession? next;
        while ((next = await Store.TryAcquireAsync(timeout.Token)) == null)
            await Task.Delay(25, timeout.Token);
        await using var recovered = next;
        Assert.AreEqual(1, (await recovered.LoadAsync(Token)).State.Reservations.Count);
    }
}
