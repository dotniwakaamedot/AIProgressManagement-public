using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Monitoring;
using Scheduler.GUI.Operations;
using Trigger = Scheduler.Core.Contracts.Trigger;

namespace Scheduler.Monitor.Tests;

[STATestClass]
public class MonitoringViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 23, 30, 0, TimeSpan.Zero);
    private static readonly WorkflowTarget Target = new(new("github.example.com", "example/demo"), "test.yml", "main");
    private const string FakeSecret = "ghp_pseudoTestCredential";
    private readonly Services fake = new();
    private MonitoringView view = null!;

    private T Get<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
    private string Text(string name) => Get<TextBlock>(name).Text;
    private Button Button(string name) => Get<Button>(name);
    private void Click(string name) => Button(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void Select(string name, int index) => Get<ComboBox>(name).SelectedIndex = index;

    [TestInitialize]
    public void Initialize()
    {
        view = new MonitoringView(new MonitorServices(fake.Snapshot, fake.Diagnose, fake, fake, fake, fake, Services.TaskSpec), fake);
        view.ReloadAsync().GetAwaiter().GetResult();
        Assert.AreEqual(0, Get<ComboBox>("Schedules").SelectedIndex);
    }

    [TestMethod]
    public void DiagnosisSeparatesUnavailableFromZeroAndDoesNotRenderRawErrors()
    {
        StringAssert.Contains(Text("SelectedTarget"), "example/demo");
        Click("Diagnose");
        StringAssert.Contains(Text("Diagnosis"), "起動権限 未確認");
        StringAssert.Contains(Text("Diagnosis"), "Runner　取得不可（権限不足）");
        Assert.IsFalse(Text("Diagnosis").Contains(FakeSecret));
        fake.Runners = new(ReadStatus.Complete, new(1, 1));
        Click("Diagnose");
        StringAssert.Contains(Text("Diagnosis"), "空き 0 台");
        fake.ThrowDiagnosis = true;
        Click("Diagnose");
        StringAssert.Contains(Text("Notice"), "操作結果を確認できません");
        Assert.IsFalse((Text("Notice") + Text("Diagnosis")).Contains(FakeSecret));
        Assert.AreEqual(0, fake.Requests.Count);
    }

    [TestMethod]
    public void ManualRequestConsumesConfirmationAndCannotTargetDisabledSchedule()
    {
        Assert.IsFalse(Button("Execute").IsEnabled);
        var confirm = Get<CheckBox>("ConfirmManual");
        confirm.IsChecked = true;
        Click("Execute");
        Click("Execute");
        Assert.AreEqual(1, fake.Requests.Count);
        var request = (ManualRequest)fake.Requests.Single();
        Assert.AreEqual("daily", request.TaskId);
        Assert.AreNotEqual(Guid.Empty, request.RequestId);
        StringAssert.Contains(Text("Notice"), "進行中");
        confirm.IsChecked = true;
        Select("Schedules", 1);
        Assert.AreEqual(false, confirm.IsChecked);
        Assert.IsFalse(confirm.IsEnabled);
        Click("Execute");
        Assert.AreEqual(1, fake.Requests.Count);
    }

    [TestMethod]
    public void OnlyOneMatchingManualDecisionCanBeDisplayed()
    {
        var previous = new DecisionRecord(1, Guid.NewGuid(), "daily", "日次", Target, Trigger.Manual,
            Now, DecisionResult.Dispatched, DecisionReason.Accepted, RequestId: Guid.NewGuid(), RunId: 777);
        fake.Decisions = request => [previous, previous with { RequestId = request.RequestId, RunId = 42 }];
        Get<CheckBox>("ConfirmManual").IsChecked = true;
        Click("Execute");
        StringAssert.Contains(Text("Notice"), "Run ID 42");
        Assert.IsFalse(Text("Notice").Contains("777"));

        fake.Decisions = request => [previous, previous with { TaskId = "other", RequestId = request.RequestId }];
        Get<CheckBox>("ConfirmManual").IsChecked = true;
        Click("Execute");
        StringAssert.Contains(Text("Notice"), "特定できません");
        fake.Decisions = request => [previous with { RequestId = request.RequestId },
            previous with { RequestId = request.RequestId, RunId = 42 }];
        Get<CheckBox>("ConfirmManual").IsChecked = true;
        Click("Execute");
        StringAssert.Contains(Text("Notice"), "特定できません");
    }

    [TestMethod]
    public void MissingExecutableAllowsStoppingAndRemovingOnlyTheVerifiedTask()
    {
        foreach (var report in new WindowsTaskReport[]
        {
            new(WindowsTaskStatus.InvalidPath),
            new(WindowsTaskStatus.InvalidPath, Services.TaskSpec with { User = "another" }, true),
            new(WindowsTaskStatus.InvalidPath, Services.TaskSpec with { Name = "other" }, true),
            new(WindowsTaskStatus.Conflict, Services.TaskSpec, true)
        })
        {
            fake.Report = report;
            Click("Refresh");
            Assert.IsFalse(Button("Disable").IsEnabled);
            Assert.IsFalse(Get<CheckBox>("ConfirmRemoval").IsEnabled);
            Assert.IsFalse(Button("Unregister").IsEnabled);
        }

        fake.Report = new(WindowsTaskStatus.InvalidPath, Services.TaskSpec, true);
        Click("Refresh");
        StringAssert.Contains(Text("TaskInfo"), "実行ファイル");
        Assert.IsTrue(Button("Disable").IsEnabled);
        Click("Disable");
        StringAssert.Contains(Text("TaskInfo"), "登録済み（無効）");
        Assert.IsFalse(Button("Enable").IsEnabled);
        Assert.IsFalse(Button("Register").IsEnabled);
        Assert.IsFalse(Button("Unregister").IsEnabled);
        Get<CheckBox>("ConfirmRemoval").IsChecked = true;
        Click("Unregister");
        CollectionAssert.AreEqual(new[] { "disable", "unregister" }, fake.Actions);
        StringAssert.Contains(Text("TaskInfo"), "未登録");
    }

    [TestMethod]
    public void TaskOperationsRequeryStatusAndBlockConflicts()
    {
        StringAssert.Contains(Text("EnvironmentInfo"), "gh.exe");
        StringAssert.Contains(Text("EnvironmentInfo"), "23:29:00");
        StringAssert.Contains(Text("EnvironmentInfo"), "23:28:00");
        Assert.IsTrue(Button("Register").IsEnabled);
        Click("Register");
        StringAssert.Contains(Text("TaskInfo"), "最終結果 7");
        StringAssert.Contains(Text("TaskInfo"), "次回 2026-12-13 23:31:00");
        Click("Disable");
        Assert.IsTrue(Button("Enable").IsEnabled);
        Click("Enable");
        Assert.IsFalse(Button("Unregister").IsEnabled);
        Get<CheckBox>("ConfirmRemoval").IsChecked = true;
        Click("Unregister");
        CollectionAssert.AreEqual(new[] { "register", "disable", "enable", "unregister" }, fake.Actions);
        StringAssert.Contains(Text("TaskInfo"), "未登録");
        fake.Report = new(WindowsTaskStatus.Conflict);
        Click("Refresh");
        Assert.IsFalse(Button("Register").IsEnabled);
        Assert.IsFalse(Button("Unregister").IsEnabled);
        StringAssert.Contains(Text("TaskInfo"), "別タスク");
    }

    [TestMethod]
    public void HistoryBindsUtcWindowCapacityAndRunProgressWithoutSecretText()
    {
        Get<TabControl>("Pages").SelectedIndex = 1;
        Click("ReadHistory");
        view.Measure(new Size(3000, 500));
        view.Arrange(new Rect(0, 0, 3000, 500));
        view.UpdateLayout();
        Assert.AreEqual(new DateOnly(2026, 12, 13), fake.ReadDay);
        var grid = Get<DataGrid>("History");
        Assert.AreEqual(3, grid.Items.Count);
        string Cell(int row, string column) =>
            ((TextBlock)grid.Columns.Single(c => (string)c.Header == column).GetCellContent(grid.Items[row])).Text;
        Assert.AreEqual("2026-12-13 23:25:00", Cell(0, "予定（UTC）"));
        Assert.AreEqual("2026-12-13 23:30:00", Cell(0, "判定（UTC）"));
        Assert.AreEqual("回収", Cell(0, "起動"));
        Assert.AreEqual("受付済み", Cell(0, "判定結果"));
        Assert.AreEqual("42", Cell(0, "Run ID"));
        Assert.AreEqual("実行中", Cell(0, "実行状態"));
        Assert.AreEqual("未確定", Cell(0, "最終結果"));
        StringAssert.Contains(Cell(0, "実行枠"), "予約 1　上限 3");
        Assert.AreEqual("上限到達", Cell(1, "理由"));
        Assert.AreEqual("未取得", Cell(1, "実行枠"));
        Assert.AreEqual("43", Cell(2, "Run ID"));
        Assert.AreEqual("Run ID を紐付け", Cell(2, "保留の解決"));
        Assert.AreEqual("完了", Cell(2, "実行状態"));
        Assert.AreEqual("失敗", Cell(2, "最終結果"));
        Assert.IsFalse(grid.Items.Cast<object>().Any(row => row.ToString()!.Contains(FakeSecret)));
    }

    [TestMethod]
    public void LinkRequiresExplicitCandidateAndEvidenceAndCannotReplay()
    {
        Click("Inspect");
        Assert.AreEqual(3, Get<ComboBox>("Reviews").Items.Count);
        StringAssert.Contains(Text("ReviewInfo"), "test.yml @ main");
        StringAssert.Contains(Text("ReviewInfo"), "経過 30 分");
        Assert.IsFalse(Get<RadioButton>("Link").IsEnabled);
        Select("Candidates", 0);
        Assert.IsFalse(Button("Resolve").IsEnabled);
        Get<RadioButton>("Link").IsChecked = true;
        Select("Candidates", 1);
        Assert.IsFalse(Button("Resolve").IsEnabled);
        Get<RadioButton>("Link").IsChecked = true;
        Click("Resolve");
        Click("Resolve");
        var resolution = fake.Resolutions.Single();
        Assert.AreEqual(ResolutionKind.LinkRun, resolution.Kind);
        Assert.AreEqual(43L, resolution.RunId);
        Assert.AreEqual(fake.ReservationId, resolution.DecisionId);
        Assert.AreEqual(Now, resolution.ResolvedAtUtc);
        StringAssert.Contains(resolution.Reason, "実行記録");
        Assert.AreEqual(0, fake.Requests.Count);
    }

    [TestMethod]
    public void NoCandidatesDoesNotProveRejectionAndPartialReadCannotResolve()
    {
        Click("Inspect");
        Select("Reviews", 1);
        Select("Candidates", 0);
        Assert.IsFalse(Get<RadioButton>("Link").IsEnabled);
        Assert.IsFalse(Get<RadioButton>("NotAccepted").IsEnabled);
        StringAssert.Contains(Text("ReviewInfo"), "部分取得");
        Select("Reviews", 2);
        Assert.IsFalse(Button("Resolve").IsEnabled);
        Assert.AreEqual(0, fake.Resolutions.Count);
        Get<RadioButton>("NotAccepted").IsChecked = true;
        Click("Resolve");
        var resolution = fake.Resolutions.Single();
        Assert.IsNull(resolution.RunId);
        Assert.AreEqual(ResolutionKind.ConfirmNotAccepted, resolution.Kind);
        StringAssert.Contains(resolution.Reason, "監査記録");
    }

    private sealed class Services : TimeProvider, IDispatcher, IWindowsTaskManager, IReservationReconciler, IHistoryStore
    {
        public override DateTimeOffset GetUtcNow() => Now;
        public static readonly WindowsTaskDefinition TaskSpec = new("GitHubActionsScheduler.Dispatcher",
            @"C:\Test\Dispatcher.exe", @"C:\Test", "tester", TimeSpan.FromMinutes(1), true, true, false);
        public ApiRead<RunnerSummary> Runners = new(ReadStatus.PermissionDenied);
        public bool ThrowDiagnosis;
        public WindowsTaskReport Report = new(WindowsTaskStatus.Missing);
        public readonly List<string> Actions = [];
        public readonly List<DispatchRequest> Requests = [];
        public Func<ManualRequest, IReadOnlyList<DecisionRecord>>? Decisions;
        public readonly List<ReservationResolution> Resolutions = [];
        public readonly Guid ReservationId = Guid.NewGuid();
        public DateOnly ReadDay;

        public Task<MonitorSnapshot> Snapshot(CancellationToken ct) => Task.FromResult(new MonitorSnapshot(
            @"C:\Test\gh.exe", @"C:\Data", @"C:\Data\logs", Now.AddMinutes(-1), Now.AddMinutes(-2),
            [new("daily", "日次", Target, true), new("off", "停止中", Target, false)]));

        public Task<MonitorDiagnosis> Diagnose(string id, CancellationToken ct) => ThrowDiagnosis
            ? throw new InvalidOperationException(FakeSecret)
            : Task.FromResult(new MonitorDiagnosis(new(ReadStatus.Complete, new("github.example.com", FakeSecret,
                "main", CheckStatus.Passed, CheckStatus.Passed, CheckStatus.Passed, CheckStatus.Unknown)), Runners));

        public Task<DispatchReport> ExecuteAsync(DispatchRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Decisions != null && request is ManualRequest manual)
                return Task.FromResult(new DispatchReport(OperationStatus.Completed, Decisions(manual), false));
            return Task.FromResult(new DispatchReport(OperationStatus.Busy, [], false));
        }

        public Task<WindowsTaskReport> QueryAsync(string name, CancellationToken ct) => Task.FromResult(Report);

        public Task<WindowsTaskReport> RegisterAsync(WindowsTaskDefinition definition, CancellationToken ct)
        {
            Actions.Add("register");
            return Task.FromResult(Report = new(WindowsTaskStatus.Succeeded, definition, true, 7, Now, Now.AddMinutes(1)));
        }

        public Task<WindowsTaskReport> SetEnabledAsync(string name, bool enabled, CancellationToken ct)
        {
            Actions.Add(enabled ? "enable" : "disable");
            return Task.FromResult(Report = Report with { Enabled = enabled });
        }

        public Task<WindowsTaskReport> UnregisterAsync(string name, CancellationToken ct)
        {
            Actions.Add("unregister");
            Report = new(WindowsTaskStatus.Missing);
            return Task.FromResult(new WindowsTaskReport(WindowsTaskStatus.Succeeded));
        }

        public Task<IReadOnlyList<ReservationReview>> InspectAsync(CancellationToken ct)
        {
            var reservation = new Reservation(ReservationId, "daily", Target, Now.AddMinutes(-30),
                Now.AddMinutes(-20), ReservationStatus.DispatchUnknown, Now.AddMinutes(-30));
            var run = new WorkflowRun(42, "test.yml", "main", Now.AddMinutes(-30), ActionStatus.Completed, []);
            return Task.FromResult<IReadOnlyList<ReservationReview>>([
                new(reservation, new(ReadStatus.Complete, [run, run with { Id = 43 }])),
                new(reservation with { DecisionId = Guid.NewGuid() }, new(ReadStatus.Incomplete, [run])),
                new(reservation with { DecisionId = Guid.NewGuid() }, new(ReadStatus.Complete, [])),
                new(reservation with { ExpiresAtUtc = Now.AddMinutes(1) }, new(ReadStatus.Complete, []))
            ]);
        }

        public Task<OperationStatus> ResolveAsync(ReservationResolution resolution, CancellationToken ct)
        {
            Resolutions.Add(resolution);
            return Task.FromResult(OperationStatus.Completed);
        }

        public Task AppendAsync(DecisionRecord record, CancellationToken ct) => throw new NotSupportedException();

        public async IAsyncEnumerable<DecisionRecord> ReadAsync(DateOnly day, [EnumeratorCancellation] CancellationToken ct)
        {
            ReadDay = day;
            await Task.CompletedTask;
            yield return new(1, Guid.NewGuid(), "daily", FakeSecret, Target, Trigger.CatchUp, Now,
                DecisionResult.Dispatched, DecisionReason.Accepted, Now.AddMinutes(-5),
                Slots: new(1, 0, 1, 3, true), RunId: 42, RunStatus: ActionStatus.InProgress);
            yield return new(1, Guid.NewGuid(), "daily", "日次", Target, Trigger.Scheduled, Now,
                DecisionResult.SkippedCapacity, DecisionReason.LimitReached);
            yield return new(1, ReservationId, "daily", "日次", Target, Trigger.Manual, Now,
                DecisionResult.DispatchUnknown, DecisionReason.ResponseLost, RunId: 43, RunStatus: ActionStatus.Completed,
                Conclusion: "failure", Resolution: new(ReservationId, ResolutionKind.LinkRun, FakeSecret, Now, 43));
        }
    }
}
