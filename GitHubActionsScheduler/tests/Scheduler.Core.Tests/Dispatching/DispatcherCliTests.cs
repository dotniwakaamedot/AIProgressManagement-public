using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.History;
using Scheduler.Core.Storage;

namespace Scheduler.Core.Tests.Dispatching;

[TestClass]
public sealed class DispatcherCliTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dispatcher cli ");
    private string Marker(string name) => Path.Combine(root.FullName, name);
    private FileSchedulerStore Store => new(Marker("data"));
    private string StateFile => Path.Combine(Store.DataDirectory, "state.json");
    private string[] Calls => File.Exists(Marker("calls")) ? File.ReadAllLines(Marker("calls")) : [];
    private string[] Posts => Calls.Where(line => line.StartsWith("POST ")).ToArray();

    [TestInitialize]
    public void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Windows の Dispatcher 実行ファイルを使う結合試験です。");
    }

    [TestCleanup]
    public void Cleanup() => root.Delete(recursive: true);

    private async Task<IStoreSession> Acquire() =>
        await Store.TryAcquireAsync(default) ?? throw new AssertFailedException("試験ストアの排他競合");

    private async Task<SchedulerState> State()
    {
        await using var session = await Acquire();
        return (await session.LoadAsync(default)).State;
    }

    private async Task Seed(params string[] ids)
    {
        await Run(0, "--init");
        await using var session = await Acquire();
        var data = await session.LoadAsync(default);
        var tasks = ids.Select(id => new ScheduleDefinition(id, id, true,
            new(new("example.invalid", $"org/{id}"), "ci.yml", "main"), new IntervalSchedule(60),
            true, new Dictionary<string, JsonElement>())).ToArray();
        var due = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60);
        await session.SaveSettingsAsync(new SchedulerSnapshot(
            data.Schedules with { Schedules = tasks },
            data.Settings with { Repositories = tasks.Select(t => new RepositorySettings(t.Target.Repository, 1, true)).ToArray() },
            data.State with { Schedules = ids.Select(id => new ScheduleState(id, due, TimeZoneInfo.Local.Id)).ToArray() }),
            0, 0, default);
    }

    private ProcessStartInfo Command(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Scheduler.Dispatcher.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root.FullName,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--data-dir", Store.DataDirectory }
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["GAS_GH_PATH"] = Path.Combine(AppContext.BaseDirectory, "Scheduler.FakeGh.exe");
        start.Environment["GAS_GITHUB_HOST"] = "example.invalid";
        start.Environment["FAKE_GH_DIRECTORY"] = root.FullName;
        return start;
    }

    private Task<string> Run(int expected, params string[] args) => Run(expected, Command(args));

    private static async Task<string> Run(int expected, ProcessStartInfo start)
    {
        using var process = Process.Start(start)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var output = await stdout + await stderr;
            Assert.IsFalse(output.Contains("FakeCliSecret-9c02"));
            Assert.AreEqual(expected, process.ExitCode, output);
            return output;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [TestMethod]
    public async Task AppHostDoesNotCreateConsoleAndManualHelpStillWritesToPipe()
    {
        var command = Command();
        command.ArgumentList.Clear();
        command.ArgumentList.Add("--help");
        using var image = new PEReader(File.OpenRead(command.FileName));
        Assert.AreEqual(Subsystem.WindowsGui, image.PEHeaders.PEHeader!.Subsystem);

        command.CreateNoWindow = false;
        var output = await Run(0, command);
        StringAssert.Contains(output, "--diagnose");
        StringAssert.Contains(output, "ExitCode=0");
        Assert.AreEqual(0, Calls.Length);
    }

    [TestMethod]
    public async Task MissingStoreOrConfigurationAndInvalidArgumentsNeverDispatch()
    {
        await Run(4);
        Assert.IsFalse(File.Exists(StateFile));
        await Seed("A");
        var before = File.ReadAllText(StateFile);
        foreach (var key in new[] { "GAS_GH_PATH", "GAS_GITHUB_HOST" })
        {
            var command = Command();
            command.Environment.Remove(key);
            StringAssert.Contains(await Run(7, command), "GAS_GH_PATH");
        }
        await Run(2, "--manual", "A", "--request-id", "bad-id");
        await Run(2, "--manual", "missing");
        await Run(2, "--dry-run", "--unexpected");
        Assert.AreEqual(before, File.ReadAllText(StateFile));
        Assert.AreEqual(0, Calls.Length);
    }

    [TestMethod]
    public async Task DiagnosisAndDryRunsUseOnlyGetsAndLeaveScheduleAndReservationIntact()
    {
        await Seed("A");
        var before = File.ReadAllText(StateFile);
        await Run(0, "--diagnose", "A");
        Assert.IsTrue(Calls.Contains("GET user"));
        StringAssert.Contains(await Run(0, "--dry-run"), "WouldDispatch");
        StringAssert.Contains(await Run(0, "--manual", "A", "--dry-run"), "WouldDispatch");
        File.WriteAllText(Marker("denied"), "");
        StringAssert.Contains(await Run(5, "--diagnose", "A"), "PermissionDenied");
        Assert.AreEqual(before, File.ReadAllText(StateFile));
        Assert.AreEqual(0, Posts.Length);
    }

    [TestMethod]
    public async Task DiagnosisPersistsBackoffAndDryRunsDoNotReleaseARealReservation()
    {
        await Seed("A", "B");
        await Run(0, "--manual", "A");
        var before = File.ReadAllText(StateFile);
        var sent = await State();
        // 模擬判定で完了済み Run を取得しても、実際の照合は次の本処理に委ねる。
        await Run(0, "--manual", "A", "--dry-run");
        Assert.IsTrue(Calls.Contains("GET repos/org/A/actions/runs/42"));
        Assert.AreEqual(before, File.ReadAllText(StateFile));

        File.WriteAllText(Marker("limited"), "");
        var start = DateTimeOffset.UtcNow;
        StringAssert.Contains(await Run(5, "--diagnose", "A"), "RateLimited");
        var calls = Calls;
        File.Delete(Marker("limited"));
        StringAssert.Contains(await Run(5, "--diagnose", "B"), "RateLimited");
        StringAssert.Contains(await Run(5, "--dry-run"), "RateLimited");
        CollectionAssert.AreEqual(calls, Calls);
        var limited = await State();
        Assert.IsTrue(limited.RateLimits.Single().RetryAfterUtc >= start.AddHours(1));
        Assert.AreEqual(sent.Reservations.Single(), limited.Reservations.Single());
        Assert.AreEqual(sent.TrackedRuns.Single(), limited.TrackedRuns.Single());
        Assert.IsTrue(sent.Schedules.SequenceEqual(limited.Schedules));
        Assert.AreEqual(1, Posts.Length);
    }

    [TestMethod]
    public async Task WriteFailureStopsBeforeSending()
    {
        await Seed("A");
        var before = File.ReadAllText(StateFile);
        // 読み取りは許し、Windows 上での置換だけを拒否する。
        using (File.Open(StateFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            StringAssert.Contains(await Run(4), "StorageError");
        Assert.AreEqual(before, File.ReadAllText(StateFile));
        Assert.AreEqual(0, Posts.Length);
    }

    [TestMethod]
    public async Task OtherRepositoryContinuesAfterPermissionDeniedWithoutLeakingCliOutput()
    {
        await Seed("A", "B");
        File.WriteAllText(Marker("denied"), "");
        var output = await Run(5);
        StringAssert.Contains(output, "PermissionDenied");
        StringAssert.Contains(output, "Dispatched");
        StringAssert.Contains(Posts.Single(), "repos/org/B/");
        Assert.AreEqual("org/B", (await State()).TrackedRuns.Single().Target.Repository.Repository);
        AssertNoCliOutputInStorage();
    }

    [TestMethod]
    public async Task RejectedDispatchReleasesReservationAndRedactsError()
    {
        await Seed("A");
        File.WriteAllText(Marker("reject"), "");
        StringAssert.Contains(await Run(5), "DispatchError");
        Assert.AreEqual(1, Posts.Length);
        Assert.AreEqual(0, (await State()).Reservations.Count);
        AssertNoCliOutputInStorage();
    }

    private void AssertNoCliOutputInStorage()
    {
        foreach (var path in Directory.EnumerateFiles(Store.DataDirectory, "*", SearchOption.AllDirectories))
            Assert.IsFalse(File.ReadAllText(path).Contains("FakeCliSecret-9c02"));
    }

    [TestMethod]
    public async Task ManualRequestIsIdempotentAndNextInvocationConfirmsRunWithoutWaiting()
    {
        await Seed("A");
        var due = (await State()).Schedules.Single().NextRunAtUtc;
        var id = Guid.NewGuid();
        string[] args = ["--manual", "A", "--request-id", id.ToString()];
        StringAssert.Contains(await Run(0, args), "Dispatched");
        var state = await State();
        Assert.IsNotNull(state.LastStartedAtUtc);
        Assert.IsNotNull(state.LastSucceededAtUtc);
        Assert.AreEqual(due, state.Schedules.Single().NextRunAtUtc);
        Assert.AreEqual(42L, state.TrackedRuns.Single().RunId);
        Assert.IsFalse(Calls.Any(c => c.Contains("/runs/42")));
        var reservation = state.Reservations.Single();
        Assert.AreEqual(id, reservation.RequestId);

        StringAssert.Contains(await Run(0, args), "AlreadyProcessed");
        var after = await State();
        Assert.AreEqual(0, after.TrackedRuns.Count + after.Reservations.Count);
        Assert.AreEqual(1, Posts.Length);
        var history = new JsonLinesHistoryStore(Path.Combine(Store.DataDirectory, "history"));
        var day = DateOnly.FromDateTime(reservation.ReservedAtUtc.UtcDateTime);
        var result = await history.ReadAsync(day, default).SingleAsync(d => d.DecisionId == reservation.DecisionId);
        Assert.AreEqual("success", result.Conclusion);
    }

    [TestMethod]
    public async Task ConcurrentRequestsAreBusyAndCrashAfterAcceptanceReconcilesWithoutResending()
    {
        await Seed("A");
        File.WriteAllText(Marker("hold"), "");
        using var process = Process.Start(Command())!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(Marker("accepted")) && !process.HasExited)
                await Task.Delay(25, timeout.Token);
            Assert.IsTrue(File.Exists(Marker("accepted")));
            StringAssert.Contains(await Run(3), "Busy");
            StringAssert.Contains(await Run(3, "--manual", "A"), "Busy");
            Assert.IsFalse(process.HasExited);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        var interrupted = await State();
        Assert.IsNotNull(interrupted.LastStartedAtUtc);
        Assert.IsNull(interrupted.LastSucceededAtUtc);
        var reservation = interrupted.Reservations.Single();
        Assert.AreEqual(ReservationStatus.Reserved, reservation.Status);
        Assert.IsTrue(interrupted.Schedules.Single().NextRunAtUtc > reservation.ScheduledAtUtc);
        File.Delete(Marker("hold"));
        await Run(0);
        Assert.IsTrue(Calls.Any(c => c.Contains("ci.yml/runs?event=workflow_dispatch")));
        Assert.IsTrue(Calls.Any(c => c.Contains("/runs/42/jobs")));
        var pending = (await State()).Reservations.Single();
        Assert.AreEqual(reservation.DecisionId, pending.DecisionId);
        Assert.AreEqual(ReservationStatus.DispatchUnknown, pending.Status);
        Assert.IsNull(pending.RunId);
        Assert.AreEqual(1, Posts.Length);
    }
}
