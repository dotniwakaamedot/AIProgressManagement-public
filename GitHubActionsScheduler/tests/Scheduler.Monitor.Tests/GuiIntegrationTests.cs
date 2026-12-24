using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.Core.Storage;
using Scheduler.GUI;
using Scheduler.GUI.Monitoring;
using Scheduler.GUI.Operations;
using Scheduler.GUI.Schedules;

namespace Scheduler.Monitor.Tests;

[STATestClass, DoNotParallelize]
public class GuiIntegrationTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("gui test ");
    private readonly TaskManager tasks = new();
    private readonly string? previous = Environment.GetEnvironmentVariable("FAKE_GH_DIRECTORY");
    private static readonly RepositoryKey Repo = new("example.invalid", "org/A");
    private static readonly ScheduleDefinition Schedule = new("daily", "定期", true, new(Repo, "ci.yml", "main"),
        new IntervalSchedule(60), true, new Dictionary<string, JsonElement>());
    private static readonly RepositorySettings Settings = new(Repo, 1, true);
    private string Marker(string file) => Path.Combine(root.FullName, file);
    private string[] Calls => File.Exists(Marker("calls")) ? File.ReadAllLines(Marker("calls")) : [];
    private int Posts => Calls.Count(line => line.StartsWith("POST "));
    private FileSchedulerStore Store => new(Marker("data"));
    private GuiServices Open(string? host = "example.invalid") => new(Store, tasks, TaskManager.Definition,
        Path.Combine(AppContext.BaseDirectory, "Scheduler.FakeGh.exe"), host, TimeProvider.System);

    [TestInitialize]
    public void Initialize() => Environment.SetEnvironmentVariable("FAKE_GH_DIRECTORY", root.FullName);

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("FAKE_GH_DIRECTORY", previous);
        root.Delete(true);
    }

    private async Task<GuiServices> Seed()
    {
        var app = Open();
        Assert.IsNotNull(app.Monitor.Dispatcher);
        await app.InitializeAsync();
        var saved = await app.Editor.SaveAsync(new(0, 0, [Schedule], [Settings]));
        Assert.AreEqual(OperationStatus.Completed, saved.Status);
        await app.Monitor.LoadSnapshot(default);
        return app;
    }

    [TestMethod]
    public async Task RepositoryPickerUsesConfiguredCliAndOnlyReadsTheChosenOwner()
    {
        var app = await Seed();
        Assert.AreEqual(0, Calls.Length);
        Assert.AreEqual("example.invalid", app.Editor.ApprovedHost);
        var result = await app.Editor.ListRepositoriesAsync(app.Editor.ApprovedHost!, "org", default);
        Assert.AreEqual(ReadStatus.Complete, result.Status);
        CollectionAssert.AreEqual(new[] { "A", "B" }, result.Data!.ToArray());
        CollectionAssert.AreEqual(new[]
        {
            "GET user", "GET users/org", "GET orgs/org/repos?type=all&sort=full_name&per_page=100&page=1"
        }, Calls);
    }

    [TestMethod]
    public async Task ChangedSettingsAndLockPreventManualDispatch()
    {
        var app = await Seed();
        var request = new ManualRequest("daily", Guid.NewGuid());
        await using (var held = await Store.TryAcquireAsync(default))
        {
            var busy = await app.Monitor.Dispatcher!.ExecuteAsync(request, default);
            Assert.AreEqual(OperationStatus.Busy, busy.Status);
        }
        var updated = Schedule with { Target = Schedule.Target with { Ref = "other" } };
        await app.Editor.SaveAsync(new(1, 1, [updated], [Settings]));
        var conflict = await app.Monitor.Dispatcher!.ExecuteAsync(request, default);
        Assert.AreEqual(OperationStatus.Conflict, conflict.Status);
        Assert.AreEqual("other", (await app.Monitor.LoadSnapshot(default)).Schedules.Single().Target.Ref);
        Assert.AreEqual(0, Calls.Length);
    }

    [TestMethod]
    public async Task DiagnosisSeparatesRunnerFailureAndPersistsRateLimit()
    {
        var app = await Seed();
        var result = await app.Monitor.Diagnose("daily", default);
        Assert.AreEqual(ReadStatus.Complete, result.Connection.Status);
        Assert.AreEqual(CheckStatus.Passed, result.Connection.Data!.WorkflowEnabled);
        Assert.AreEqual(ReadStatus.NotFound, result.Runners.Status);
        File.WriteAllText(Marker("limited"), "");
        var before = Calls.Length;
        Assert.AreEqual(ReadStatus.RateLimited, (await app.Monitor.Diagnose("daily", default)).Connection.Status);
        var restart = Open();
        await restart.Monitor.LoadSnapshot(default);
        Assert.AreEqual(ReadStatus.RateLimited, (await restart.Monitor.Diagnose("daily", default)).Connection.Status);
        Assert.AreEqual(before + 1, Calls.Length);
        Assert.AreEqual(0, Posts);
    }

    [TestMethod]
    public async Task MissingRunIdRetainsReservationUntilExplicitMatchingAfterRestart()
    {
        var app = await Seed();
        File.WriteAllText(Marker("missing-id"), "");
        var request = new ManualRequest("daily", Guid.NewGuid());
        var report = await app.Monitor.Dispatcher!.ExecuteAsync(request, default);
        var decision = report.Decisions.Single();
        Assert.AreEqual(DecisionReason.MissingRunId, decision.Reason);
        var restart = Open();
        await restart.Monitor.LoadSnapshot(default);
        var duplicate = await restart.Monitor.Dispatcher!.ExecuteAsync(request, default);
        Assert.AreEqual(DecisionResult.SkippedDuplicate, duplicate.Decisions.Single().Result);
        var reservations = restart.Monitor.Reservations!;
        var review = (await reservations.InspectAsync(default)).Single();
        Assert.AreEqual(decision.DecisionId, review.Reservation.DecisionId);
        Assert.IsNull(review.Reservation.RunId);
        Assert.AreEqual(42L, review.Candidates.Data!.Single().Id);
        var resolution = new ReservationResolution(decision.DecisionId, ResolutionKind.LinkRun,
            "GitHub の実行記録で対象と Run ID の一致を確認", DateTimeOffset.UtcNow, 42);
        Assert.AreEqual(OperationStatus.Completed, await reservations.ResolveAsync(resolution, default));
        Assert.AreEqual(1, Posts);
        var entries = new List<DecisionRecord>();
        await foreach (var row in restart.Monitor.History.ReadAsync(DateOnly.FromDateTime(decision.EvaluatedAtUtc.UtcDateTime), default))
            entries.Add(row);
        Assert.AreEqual(resolution, entries.Single(row => row.DecisionId == decision.DecisionId).Resolution);
    }

    [TestMethod]
    public void FirstLaunchRequiresExplicitInitializationAndMonitorReflectsEdits() => OnUi(async () =>
    {
        var app = Open();
        var window = new MainWindow(app) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        window.Show();
        try
        {
            await Until(() => Get<Button>(window, "Initialize").IsEnabled);
            Assert.IsFalse(File.Exists(Path.Combine(Store.DataDirectory, "state.json")));
            Click(window, "Initialize");
            await Until(() => Get<ContentControl>(window, "EditorHost").Content is ScheduleEditor);
            var saved = await app.Editor.SaveAsync(new(0, 0, [Schedule], [Settings]));
            Assert.AreEqual(OperationStatus.Completed, saved.Status);
            var monitor = Content<MonitoringView>(window, "MonitorHost");
            Get<TabControl>(window, "Sections").SelectedIndex = 1;
            await Until(() => Get<ComboBox>(monitor, "Schedules").Items.Count == 1);
            StringAssert.Contains(Get<TextBlock>(monitor, "SelectedTarget").Text, "ci.yml");
            Assert.AreEqual(0, Calls.Length);
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public void ShellKeepsTaskAcrossCloseAndCanStopItWithoutCredentials() => OnUi(async () =>
    {
        await Seed();
        var window = await Show(Open());
        var monitor = Content<MonitoringView>(window, "MonitorHost");
        try
        {
            var editor = Content<ScheduleEditor>(window, "EditorHost");
            Assert.AreEqual(1, Get<DataGrid>(editor, "ScheduleGrid").Items.Count);
            await monitor.ReloadAsync();
            Click(monitor, "Register");
            Assert.AreEqual(true, tasks.Report.Enabled);
            Click(monitor, "Disable");
            Assert.AreEqual(false, tasks.Report.Enabled);
            Click(monitor, "Enable");
        }
        finally { window.Close(); }
        Assert.AreEqual(true, tasks.Report.Enabled);

        window = await Show(Open(null));
        try
        {
            monitor = Content<MonitoringView>(window, "MonitorHost");
            await monitor.ReloadAsync();
            Assert.IsFalse(Get<CheckBox>(monitor, "ConfirmManual").IsEnabled);
            Click(monitor, "Disable");
            Assert.AreEqual(false, tasks.Report.Enabled);
            Assert.IsFalse(Get<Button>(monitor, "Enable").IsEnabled);
            Get<CheckBox>(monitor, "ConfirmRemoval").IsChecked = true;
            Click(monitor, "Unregister");
            Assert.AreEqual(WindowsTaskStatus.Missing, tasks.Report.Status);
        }
        finally { window.Close(); }
        Assert.AreEqual(0, Calls.Length);
    });

    [TestMethod]
    public void ManualButtonUsesSharedCapacityAuthReservationHistoryAndKeepsUiResponsive() => OnUi(async () =>
    {
        var app = await Seed();
        var before = (await app.Editor.LoadLocalAsync()).Data!.Snapshot.State.Schedules.Single();
        var view = new MonitoringView(app.Monitor);
        await view.ReloadAsync();
        void Send()
        {
            Get<CheckBox>(view, "ConfirmManual").IsChecked = true;
            Click(view, "Execute");
        }
        string Notice() => Get<TextBlock>(view, "Notice").Text;
        async Task Done() => await Until(() => Get<Button>(view, "Refresh").IsEnabled);
        foreach (var (flag, reason) in new[] { ("unauthorized", "認証失敗"), ("denied", "権限不足"), ("busy", "上限到達") })
        {
            File.WriteAllText(Marker(flag), "");
            Send();
            await Done();
            StringAssert.Contains(Notice(), reason);
            Assert.AreEqual(0, Posts);
            File.Delete(Marker(flag));
        }

        File.WriteAllText(Marker("hold"), "");
        Send();
        try
        {
            await Until(() => File.Exists(Marker("accepted")));
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert.IsFalse(Get<Button>(view, "Execute").IsEnabled);
            Assert.AreEqual("処理中…", Notice());
            Assert.IsNull(await Store.TryAcquireAsync(default));
        }
        finally { File.Delete(Marker("hold")); }
        await Done();
        StringAssert.Contains(Notice(), "Run ID 42");
        Assert.AreEqual(1, Posts);
        var state = (await Open().Editor.LoadLocalAsync()).Data!.Snapshot.State;
        Assert.AreEqual(before.NextRunAtUtc, state.Schedules.Single().NextRunAtUtc);
        var reservation = state.Reservations.Single();
        Assert.AreEqual(42L, reservation.RunId);
        Assert.IsNotNull(reservation.RequestId);
        StringAssert.Contains(Notice(), reservation.RequestId.Value.ToString());
        Get<DatePicker>(view, "Day").SelectedDate = reservation.ReservedAtUtc.UtcDateTime.Date;
        Click(view, "ReadHistory");
        await Done();
        Assert.IsTrue(Get<DataGrid>(view, "History").Items.Count >= 1);
        var rows = new List<DecisionRecord>();
        await foreach (var row in app.Monitor.History.ReadAsync(DateOnly.FromDateTime(reservation.ReservedAtUtc.UtcDateTime), default))
            rows.Add(row);
        Assert.AreEqual(reservation.RequestId, rows.Single(r => r.DecisionId == reservation.DecisionId).RequestId);
        Assert.IsFalse(rows.Any(r => r.ToString().Contains("FakeCliSecret")));
    });

    private static async Task<MainWindow> Show(GuiServices app)
    {
        var window = new MainWindow(app) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        window.Show();
        await Until(() => Get<StackPanel>(window, "Startup").IsEnabled);
        Assert.IsInstanceOfType<ScheduleEditor>(Get<ContentControl>(window, "EditorHost").Content,
            Get<TextBlock>(window, "StartupNotice").Text);
        return window;
    }

    private static T Get<T>(FrameworkElement view, string name) => (T)view.FindName(name);
    private static T Content<T>(MainWindow window, string name) => (T)Get<ContentControl>(window, name).Content;
    private static void Click(FrameworkElement view, string name)
    {
        var button = Get<Button>(view, name);
        Assert.IsTrue(button.IsEnabled, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(20, deadline.Token);
    }

    // 本番と同じ STA のメッセージループで非同期クリックの継続を実行する。
    private static void OnUi(Func<Task> action)
    {
        var frame = new DispatcherFrame();
        async Task Run()
        {
            try { await action(); }
            finally { frame.Continue = false; }
        }
        var task = Dispatcher.CurrentDispatcher.InvokeAsync(Run).Task.Unwrap();
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private sealed class TaskManager : IWindowsTaskManager
    {
        public static WindowsTaskDefinition Definition => new("test", @"C:\test\Scheduler.Dispatcher.exe",
            @"C:\test", "test", TimeSpan.FromMinutes(1), true, true, false);
        public WindowsTaskReport Report = new(WindowsTaskStatus.Missing);
        public Task<WindowsTaskReport> RegisterAsync(WindowsTaskDefinition definition, CancellationToken ct) =>
            Task.FromResult(Report = new(WindowsTaskStatus.Succeeded, definition, true));
        public Task<WindowsTaskReport> QueryAsync(string name, CancellationToken ct) => Task.FromResult(Report);
        public Task<WindowsTaskReport> SetEnabledAsync(string name, bool enabled, CancellationToken ct) =>
            Task.FromResult(Report = Report with { Enabled = enabled });
        public Task<WindowsTaskReport> UnregisterAsync(string name, CancellationToken ct)
        {
            Report = new(WindowsTaskStatus.Missing);
            return Task.FromResult(new WindowsTaskReport(WindowsTaskStatus.Succeeded));
        }
    }
}
