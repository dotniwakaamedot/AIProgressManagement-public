using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.WindowsTasks;
using static Scheduler.Core.Contracts.WindowsTaskStatus;

namespace Scheduler.Core.Tests.WindowsTasks;

[TestClass]
public sealed class WindowsTaskManagerTests
{
    private const string Sid = "S-1-5-21-111-222-333-444";
    private const string Name = WindowsTaskManager.TaskName;
    private static readonly CancellationToken Token = CancellationToken.None;
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 23, 59, 42, TimeSpan.Zero);
    private readonly FakeFolder folder = new();
    private DirectoryInfo directory = null!;
    private WindowsTaskDefinition definition = null!;
    private WindowsTaskManager manager = null!;

    [TestInitialize]
    public void Setup()
    {
        directory = Directory.CreateTempSubdirectory("Scheduler & 試験 ");
        var path = Path.Combine(directory.FullName, "Scheduler.Dispatcher.exe");
        File.WriteAllText(path, "");
        definition = WindowsTaskManager.Expected(Name, path, directory.FullName, @"test\user");
        manager = new WindowsTaskManager(definition, Sid, () => folder);
    }

    [TestCleanup]
    public void Cleanup()
    {
        File.Delete(definition.ExecutablePath);
        directory.Delete();
    }

    [TestMethod]
    public void DefinitionIsIndefiniteAndContainsOnlyTheDispatcher()
    {
        Assert.AreEqual("GitHubActionsScheduler.Dispatcher", Name);
        var xml = XElement.Parse(TaskXml.Build(definition, Sid, Now));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        string Value(string key) => xml.Descendants(ns + key).Single().Value;
        Assert.AreEqual("2026-12-14T00:00:00Z", Value("StartBoundary"));
        Assert.AreEqual("PT1M", Value("Interval"));
        Assert.IsFalse(xml.Descendants(ns + "Duration").Any());
        Assert.IsFalse(xml.Descendants(ns + "EndBoundary").Any());
        Assert.AreEqual("true", Value("StartWhenAvailable"));
        Assert.AreEqual("IgnoreNew", Value("MultipleInstancesPolicy"));
        Assert.AreEqual(Sid, Value("UserId"));
        Assert.AreEqual("InteractiveToken", Value("LogonType"));
        Assert.AreEqual("LeastPrivilege", Value("RunLevel"));
        Assert.IsFalse(xml.Descendants(ns + "Password").Any());
        Assert.AreEqual(definition.ExecutablePath, Value("Command"));
        Assert.AreEqual(definition.WorkingDirectory, Value("WorkingDirectory"));
        Assert.IsFalse(xml.Descendants(ns + "Arguments").Any());
        Assert.AreEqual(ns + "Exec", xml.Element(ns + "Actions")!.Elements().Single().Name);
        Assert.AreEqual(ns + "TimeTrigger", xml.Element(ns + "Triggers")!.Elements().Single().Name);
    }

    [TestMethod]
    public async Task RegisterObserveToggleAndRemoveWithoutRecreating()
    {
        Assert.AreEqual(Missing, (await manager.QueryAsync(Name, Token)).Status);
        var created = await manager.RegisterAsync(definition, Token);
        Assert.AreEqual(Succeeded, created.Status);
        Assert.AreEqual(definition, created.Definition);
        Assert.IsTrue(created.Enabled);
        Assert.IsNull(created.LastResult);
        folder.Item = folder.Item! with { LastResult = 17, LastRunAtUtc = Now, NextRunAtUtc = Now.AddMinutes(1) };
        var report = await manager.QueryAsync(Name, Token);
        Assert.AreEqual(17, report.LastResult);
        Assert.AreEqual(Now, report.LastRunAtUtc);
        Assert.AreEqual(Now.AddMinutes(1), report.NextRunAtUtc);
        Assert.IsFalse((await manager.SetEnabledAsync(Name, false, Token)).Enabled);
        Assert.IsFalse((await manager.RegisterAsync(definition, Token)).Enabled);
        Assert.AreEqual(2, folder.Writes);
        Assert.IsTrue((await manager.SetEnabledAsync(Name, true, Token)).Enabled);
        Assert.AreEqual(Succeeded, (await manager.UnregisterAsync(Name, Token)).Status);
        Assert.AreEqual(Missing, (await manager.QueryAsync(Name, Token)).Status);
        Assert.AreEqual(Missing, (await manager.UnregisterAsync(Name, Token)).Status);
        Assert.AreEqual(Missing, (await manager.SetEnabledAsync(Name, true, Token)).Status);
    }

    [DataTestMethod]
    [DataRow("Source", "Other")]
    [DataRow("Command", "other.exe")]
    [DataRow("WorkingDirectory", "other")]
    [DataRow("UserId", "another user")]
    [DataRow("RunLevel", "HighestAvailable")]
    [DataRow("LogonType", "Password")]
    [DataRow("Interval", "PT2M")]
    [DataRow("MultipleInstancesPolicy", "Parallel")]
    [DataRow("StartWhenAvailable", "false")]
    [DataRow("Actions", "Exec")]
    [DataRow("Exec", "Arguments")]
    [DataRow("Repetition", "Duration")]
    public async Task SameNameAloneNeverPermitsAChange(string element, string change)
    {
        var xml = XElement.Parse(TaskXml.Build(definition, Sid, Now));
        var node = xml.Descendants(xml.Name.Namespace + element).Single();
        if (node.HasElements)
            node.Add(new XElement(xml.Name.Namespace + change, "extra"));
        else
            node.Value = change;
        folder.Item = new RegisteredTask(xml.ToString(), 0, true, null, null, null);
        if (element == "UserId")
            Assert.AreEqual(change, (await manager.QueryAsync(Name, Token)).Definition?.User);
        Assert.AreEqual(Conflict, (await manager.RegisterAsync(definition, Token)).Status);
        Assert.AreEqual(Conflict, (await manager.SetEnabledAsync(Name, false, Token)).Status);
        Assert.AreEqual(Conflict, (await manager.UnregisterAsync(Name, Token)).Status);
        Assert.AreEqual(0, folder.Writes);
    }

    [TestMethod]
    public async Task WindowsMayOmitLeastPrivilegeButComMustConfirmIt()
    {
        var xml = XElement.Parse(TaskXml.Build(definition, Sid, Now));
        xml.Descendants(xml.Name.Namespace + "RunLevel").Single().Remove();
        foreach (int runLevel in new[] { 1, -1, 2 })
        {
            folder.Item = new RegisteredTask(xml.ToString(), runLevel, true, null, null, null);
            Assert.AreEqual(Conflict, (await manager.UnregisterAsync(Name, Token)).Status);
        }
        Assert.AreEqual(0, folder.Writes);
        folder.Item = new RegisteredTask(xml.ToString(), 0, true, null, null, null);
        Assert.AreEqual(Succeeded, (await manager.QueryAsync(Name, Token)).Status);
        Assert.AreEqual(Succeeded, (await manager.UnregisterAsync(Name, Token)).Status);
    }

    [TestMethod]
    public async Task RejectsOtherNamesUsersPrivilegesAndPaths()
    {
        foreach (var other in new[]
        {
            definition with { Name = "other" }, definition with { User = "other" },
            definition with { RunWithHighestPrivileges = true }, definition with { Interval = TimeSpan.FromHours(1) },
            definition with { IgnoreNewInstances = false }, definition with { StartWhenAvailable = false }
        })
            Assert.AreEqual(Conflict, (await manager.RegisterAsync(other, Token)).Status);
        foreach (var other in new[]
        {
            definition with { ExecutablePath = "relative.exe" }, definition with { WorkingDirectory = "." },
            definition with { WorkingDirectory = Path.Combine(directory.FullName, "missing") }
        })
            Assert.AreEqual(InvalidPath, (await manager.RegisterAsync(other, Token)).Status);

        Assert.AreEqual(Conflict, (await manager.UnregisterAsync("other", Token)).Status);
        Assert.AreEqual(0, folder.Writes);
    }

    [TestMethod]
    public async Task MissingBinaryCannotBeActivatedButOwnedTaskCanBeRemoved()
    {
        await manager.RegisterAsync(definition, Token);
        await manager.SetEnabledAsync(Name, false, Token);
        File.Delete(definition.ExecutablePath);
        var report = await manager.QueryAsync(Name, Token);
        Assert.AreEqual(InvalidPath, report.Status);
        Assert.AreEqual(definition, report.Definition);
        Assert.AreEqual(InvalidPath, (await manager.SetEnabledAsync(Name, true, Token)).Status);
        Assert.IsFalse(folder.Item!.Enabled);
        Assert.AreEqual(Succeeded, (await manager.UnregisterAsync(Name, Token)).Status);
        Assert.AreEqual(InvalidPath, (await manager.RegisterAsync(definition, Token)).Status);
    }

    [TestMethod]
    public async Task CreationFailureIsReportedWithoutRetry()
    {
        folder.CreateError = new UnauthorizedAccessException();
        Assert.AreEqual(AccessDenied, (await manager.RegisterAsync(definition, Token)).Status);
        folder.CreateError = new COMException("Already exists", unchecked((int)0x800700B7));
        Assert.AreEqual(Conflict, (await manager.RegisterAsync(definition, Token)).Status);
        folder.CreateError = new COMException("Unavailable");
        Assert.AreEqual(Failed, (await manager.RegisterAsync(definition, Token)).Status);
        Assert.AreEqual(3, folder.Writes);
    }

    [TestMethod]
    public async Task CancelledRegistrationDoesNotWrite()
    {
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() =>
            manager.RegisterAsync(definition, new CancellationToken(canceled: true)));
        Assert.AreEqual(0, folder.Writes);
    }

    private sealed class FakeFolder : ITaskFolder
    {
        public RegisteredTask? Item;
        public int Writes;
        public Exception? CreateError;

        public RegisteredTask? Read(string name)
        {
            Assert.AreEqual(Name, name);
            return Item;
        }

        public void Create(string name, string xml, string sid)
        {
            Assert.AreEqual(Name, name);
            Assert.AreEqual(Sid, sid);
            Assert.IsNull(Item);
            Writes++;
            if (CreateError != null) throw CreateError;
            Item = new RegisteredTask(xml, 0, true, null, null, null);
        }

        public void SetEnabled(string name, bool enabled)
        {
            Assert.AreEqual(Name, name);
            Writes++;
            Item = Item! with { Enabled = enabled };
        }

        public void Delete(string name)
        {
            Assert.AreEqual(Name, name);
            Writes++;
            Item = null;
        }

        public void Dispose() { }
    }
}
