#if WINDOWS_TASK_PROBE
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.WindowsTasks;
using static Scheduler.Core.Contracts.WindowsTaskStatus;

namespace Scheduler.Core.Tests.WindowsTasks;

// 通常のテストには含めない。実行条件と後片付けは同ディレクトリの README を参照。
[TestClass]
[SupportedOSPlatform("windows")]
public sealed class WindowsTaskProbe
{
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestMethod]
    public async Task ReadOnly()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive();
        var manager = new WindowsTaskManager($"Scheduler.Probe.{Guid.NewGuid():N}",
            Path.Combine(Environment.SystemDirectory, "hostname.exe"), Environment.SystemDirectory);
        Assert.AreEqual(Missing, (await manager.QueryAsync(manager.Definition.Name, Token)).Status);
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        dynamic task = service.NewTask(0);
        try
        {
            const string sid = "S-1-5-21-111-222-333-444";
            task.XmlText = TaskXml.Build(manager.Definition, sid, DateTimeOffset.UtcNow);
            Assert.AreEqual(sid, TaskXml.RegisteredUser((string)task.XmlText, manager.Definition));
        }
        finally
        {
            Marshal.ReleaseComObject(task);
            Marshal.ReleaseComObject(service);
        }
    }

    [TestMethod]
    public async Task RegisterIsolatedTask()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SCHEDULER_ALLOW_TASK_PROBE") != "1")
            Assert.Inconclusive("隔離環境で明示的に許可した場合のみ登録します。");

        var id = Guid.TryParseExact(Environment.GetEnvironmentVariable("SCHEDULER_PROBE_ID"), "N", out var supplied)
            ? supplied : Guid.NewGuid();
        string name = $"Scheduler.Probe.{id:N}";
        Console.WriteLine($"検証タスク名 {name}");
        using var user = WindowsIdentity.GetCurrent();
        var definition = WindowsTaskManager.Expected(name, Path.Combine(Environment.SystemDirectory, "hostname.exe"),
            Environment.SystemDirectory, user.Name);
        var created = false;
        var manager = new WindowsTaskManager(definition, user.User!.Value, () => new ProbeFolder(() => created = true));
        Assert.AreEqual(Missing, (await manager.QueryAsync(name, Token)).Status);
        await ProbeExecution.RunAsync(VerifyAsync, CleanupAsync);

        async Task VerifyAsync()
        {
            var report = await manager.RegisterAsync(manager.Definition, Token);
            Console.WriteLine($"登録結果 {report.Status}、今回の新規作成 {created}");
            Assert.AreEqual(Succeeded, report.Status);
            Assert.IsTrue(created);
            Assert.IsTrue(report.Enabled);
            Assert.AreEqual(manager.Definition, report.Definition);
            Assert.IsFalse((await manager.SetEnabledAsync(name, false, Token)).Enabled);
            Assert.IsTrue((await manager.SetEnabledAsync(name, true, Token)).Enabled);
            for (int i = 0; i < 36; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                report = await manager.QueryAsync(name, Token);
                Assert.AreEqual(Succeeded, report.Status);
                if (report.LastResult == 0 && report.LastRunAtUtc.HasValue && report.NextRunAtUtc.HasValue)
                {
                    Console.WriteLine($"最終結果 0、最終実行 {report.LastRunAtUtc:O}、次回 {report.NextRunAtUtc:O}");
                    return;
                }
            }
            Assert.Fail("3分以内に正常終了と次回時刻を確認できませんでした。");
        }

        async Task CleanupAsync()
        {
            if (created)
            {
                var cleanup = await manager.UnregisterAsync(name, Token);
                Console.WriteLine($"解除結果 {cleanup.Status}");
                Assert.AreEqual(Succeeded, cleanup.Status);
            }
            Assert.AreEqual(Missing, (await manager.QueryAsync(name, Token)).Status);
        }
    }

    // 競合で既存の登録を検出した場合は、そのタスクを解除しない。
    private sealed class ProbeFolder(Action created) : ITaskFolder
    {
        private readonly ComTaskFolder folder = new();
        public RegisteredTask? Read(string name) => folder.Read(name);
        public void Create(string name, string xml, string sid)
        {
            folder.Create(name, xml, sid);
            created();
        }
        public void SetEnabled(string name, bool enabled) => folder.SetEnabled(name, enabled);
        public void Delete(string name) => folder.Delete(name);
        public void Dispose() => folder.Dispose();
    }
}
#endif
