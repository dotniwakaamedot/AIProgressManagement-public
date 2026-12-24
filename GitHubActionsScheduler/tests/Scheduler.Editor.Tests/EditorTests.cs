using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Schedules;

namespace Scheduler.Editor.Tests;

[TestClass]
public class EditorTests
{
    [TestMethod]
    public void GridDistinguishesUnknownFromZeroAndShowsScheduleAndHistory() => OnUi(ui =>
    {
        var grid = Find<DataGrid>(ui.View, "ScheduleGrid");
        Assert.AreEqual(2, grid.Items.Count);
        Assert.AreEqual(11, grid.Columns.Count);
        string Cell(int column) => ((TextBlock)grid.Columns[column].GetCellContent(grid.Items[0])).Text;
        Assert.AreEqual("有効", Cell(0));
        Assert.AreEqual("定期チェック", Cell(1));
        Assert.AreEqual("github.example.com/example/project", Cell(2));
        Assert.AreEqual("check.yml", Cell(3));
        Assert.AreEqual("5 分ごと", Cell(4));
        Assert.AreEqual("未取得", Cell(5));
        Assert.AreEqual("未取得", Cell(6));
        Assert.AreEqual("3", Cell(7));
        Assert.AreNotEqual("—", Cell(8));
        Assert.AreNotEqual("—", Cell(9));
        Assert.AreEqual("起動受付", Cell(10));

        ui.LoadUsage();
        Assert.AreEqual("0", Cell(5));
        Assert.AreEqual("2", Cell(6));
    });

    [TestMethod]
    public void ReloadExplainsUnavailableCapacityInBothLists() => OnUi(ui =>
    {
        foreach (var (status, reason) in new[] { (ReadStatus.PermissionDenied, "権限不足"),
            (ReadStatus.AuthError, "認証失敗"), (ReadStatus.RateLimited, "レート制限") })
        {
            ui.LoadFailure(status);
            foreach (var (name, index) in new[] { ("ScheduleGrid", 5), ("RepositoryGrid", 3) })
            {
                ui.Select(name);
                var grid = Find<DataGrid>(ui.View, name);
                var text = ((TextBlock)grid.Columns[index].GetCellContent(grid.Items[0])).Text;
                Assert.AreEqual($"未取得（{reason}）", text);
            }
        }
    });

    [TestMethod]
    public void SelectRepositoryFromApprovedHostAndSaveNormalizedKey() => OnUi(ui =>
    {
        ui.ApprovedHost = "github.example.com";
        ui.Click("AddRepository");
        Assert.AreEqual(ui.ApprovedHost, Find<TextBox>(ui.Form, "Host").Text);
        ui.Set("Owner", " Example ");
        Assert.AreEqual(0, ui.Lookups.Count);
        ui.Click("FetchRepositories");
        Assert.AreEqual(("github.example.com", "Example"), ui.Lookups.Single());
        var list = Find<ComboBox>(ui.Form, "Repository");
        Assert.AreEqual(2, list.Items.Count);
        list.SelectedIndex = 1;
        ui.Click("Save");
        Assert.AreEqual(new RepositoryKey("github.example.com", "example/tools"),
            ui.Saves.Single().Repositories.Last().Repository);
    });

    [TestMethod]
    public void ChangingOwnerOrHostClearsCandidatesAndBlocksUnapprovedLookups() => OnUi(ui =>
    {
        ui.Click("AddRepository");
        ui.Click("FetchRepositories");
        ui.Set("Owner", "example");
        ui.Click("FetchRepositories");
        var list = Find<ComboBox>(ui.Form, "Repository");
        list.SelectedIndex = 0;
        ui.Set("Owner", "other");
        Assert.AreEqual(0, list.Items.Count);
        Assert.AreEqual("", list.Text);
        ui.Set("Host", "other.example.com");
        ui.Click("FetchRepositories");
        Assert.AreEqual(1, ui.Lookups.Count);
        StringAssert.Contains(Find<TextBlock>(ui.Form, "LookupStatus").Text, "GAS_GITHUB_HOST");
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
    });

    [TestMethod]
    public void FailedLookupAllowsManualRegistration() => OnUi(ui =>
    {
        ui.Click("AddRepository");
        ui.Set("Owner", "example");
        ui.Result = new(ReadStatus.AuthError);
        ui.Click("FetchRepositories");
        StringAssert.Contains(Find<TextBlock>(ui.Form, "LookupStatus").Text, "認証失敗");
        ui.Set("Repository", "Manual");
        ui.Click("Save");
        Assert.AreEqual("example/manual", ui.Saves.Single().Repositories.Last().Repository.Repository);
    });

    [TestMethod]
    public void EmptySettingsGuideUserToCreateRepositoryBeforeFirstSchedule() => OnUi(ui =>
    {
        ui.LoadEmpty();
        ui.Click("AddSchedule");
        Assert.AreEqual(1, Find<TabControl>(ui.View, "Lists").SelectedIndex);
        ui.Click("AddRepository");
        ui.Set("Repository", "example/tools");
        ui.Click("Save");
        Find<TabControl>(ui.View, "Lists").SelectedIndex = 0;
        ui.Click("AddSchedule");
        ui.Set("TaskName", "最初の予定");
        ui.Set("Workflow", "check.yml");
        ui.Set("Ref", "main");
        ui.Click("Save");
        var added = ui.Saves.Last().Schedules.Single();
        Assert.AreEqual(new RepositoryKey("github.com", "example/tools"), added.Target.Repository);
        Assert.AreEqual(new IntervalSchedule(60), added.Schedule);
        Assert.IsFalse(added.Enabled);
    });

    [TestMethod]
    public void FailedInputLookupShowsHttpStatusAndRetryConfirmsNoInputs() => OnUi(ui =>
    {
        ui.ApprovedHost = "github.example.com";
        ui.Click("AddSchedule");
        ui.Click("FetchOptions");
        ui.FormResult = new(ReadStatus.ApiError) { HttpStatus = 503 };
        ui.Click("FetchInputs");
        var status = Find<TextBlock>(ui.Form, "InputStatus");
        StringAssert.Contains(status.Text, "HTTP 503");
        Assert.AreEqual("{}", Find<TextBox>(ui.Form, "Inputs").Text);
        ui.FormResult = new(ReadStatus.ApiError) { Problem = ReadProblem.NoResponse };
        ui.Click("FetchInputs");
        StringAssert.Contains(status.Text, "HTTP 応答");
        ui.FormResult = new(ReadStatus.Complete, new(true, true, []));
        ui.Click("FetchInputs");
        StringAssert.Contains(status.Text, "入力項目はありません");
        Assert.AreEqual(Visibility.Visible, Find<TextBlock>(ui.Form, "ScheduleWarning").Visibility);
        Assert.AreEqual(0, ui.Saves.Count);
    });

    [TestMethod]
    public void GithubOptionsAndTypedInputsPopulateANewSchedule() => OnUi(ui =>
    {
        ui.ApprovedHost = "github.example.com";
        ui.Click("AddSchedule");
        ui.Click("FetchOptions");
        Assert.AreEqual("check.yml", Find<ComboBox>(ui.Form, "Workflow").Text);
        Assert.AreEqual("Check", Find<TextBox>(ui.Form, "TaskName").Text);
        var reference = Find<ComboBox>(ui.Form, "Ref");
        Assert.AreEqual("main", reference.Text);
        reference.SelectedIndex = 1;
        ui.Click("FetchInputs");
        Assert.AreEqual(Visibility.Visible, Find<TextBlock>(ui.Form, "ScheduleWarning").Visibility);
        var controls = Find<StackPanel>(ui.Form, "InputFields").Children;
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        StringAssert.Contains(ui.Notice, "必須");
        ((ComboBox)controls[1]).SelectedIndex = 2;
        ((ComboBox)controls[3]).SelectedIndex = 2;
        ((TextBox)controls[5]).Text = "3";
        ui.Click("Save");
        var schedule = ui.Saves.Single().Schedules.Last();
        Assert.AreEqual("v1", schedule.Target.Ref);
        Assert.AreEqual("build", schedule.Inputs["mode"].GetString());
        Assert.IsFalse(schedule.Inputs["flag"].GetBoolean());
        Assert.AreEqual(3, schedule.Inputs["count"].GetInt32());
        Assert.IsNull(((IntervalSchedule)schedule.Schedule).FirstRunAtUtc);
    });

    [TestMethod]
    public void ChangingRefClearsFieldsAndRawEditingKeepsValidation() => OnUi(ui =>
    {
        ui.ApprovedHost = "github.example.com";
        ui.Click("AddSchedule");
        ui.Click("FetchOptions");
        ui.Click("FetchInputs");
        var fields = Find<StackPanel>(ui.Form, "InputFields");
        ui.Set("Inputs", """{"mode":"wrong"}""");
        Assert.AreEqual(0, fields.Children.Count);
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        StringAssert.Contains(ui.Notice, "mode");
        ui.Set("Inputs", """{"mode":"check"}""");
        ui.Click("FetchInputs");
        Assert.AreEqual(1, ((ComboBox)fields.Children[1]).SelectedIndex);
        Find<ComboBox>(ui.Form, "Ref").SelectedIndex = 1;
        Assert.AreEqual(0, fields.Children.Count);
        Assert.AreEqual(Visibility.Collapsed, Find<TextBlock>(ui.Form, "ScheduleWarning").Visibility);
        Assert.AreEqual("""{"mode":"check"}""", Find<TextBox>(ui.Form, "Inputs").Text);
    });

    [TestMethod]
    public void ScheduleLookupRejectsWrongHostAndKeepsManualEntry() => OnUi(ui =>
    {
        ui.Click("AddSchedule");
        ui.Set("TaskName", "手動");
        ui.Set("Workflow", "manual.yml");
        ui.Set("Ref", "main");
        ui.Click("FetchOptions");
        StringAssert.Contains(Find<TextBlock>(ui.Form, "LookupStatus").Text, "GAS_GITHUB_HOST");
        Find<ComboBox>(ui.Form, "Amount").SelectedIndex = 29;
        ui.Click("Save");
        var saved = ui.Saves.Single().Schedules.Last();
        Assert.AreEqual("manual.yml", saved.Target.Workflow);
        Assert.AreEqual(new IntervalSchedule(30), saved.Schedule);
    });

    [TestMethod]
    public void EditingPreservesFirstUtcAndExistingTargetWhenOptionsRefresh() => OnUi(ui =>
    {
        ui.ApprovedHost = "github.example.com";
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        ui.Set("Ref", "release/custom");
        ui.Click("FetchOptions");
        ui.Click("Save");
        var saved = ui.Saves.Single().Schedules.First();
        Assert.AreEqual("release/custom", saved.Target.Ref);
        Assert.AreEqual("定期チェック", saved.Name);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
            ((IntervalSchedule)saved.Schedule).FirstRunAtUtc);
    });

    [TestMethod]
    public void NewIntervalIsValidatedAndConvertedToMinutesAndUtc() => OnUi(ui =>
    {
        ui.Click("AddSchedule");
        ui.Set("TaskName", "毎時");
        ui.Set("Workflow", "run.yml");
        ui.Set("Ref", "release/main");
        ui.Set("Inputs", """{"mode":"test","check":true,"n":2}""");
        ui.Set("Amount", "2");
        Find<CheckBox>(ui.Form, "SpecifyFirst").IsChecked = true;
        Find<DatePicker>(ui.Form, "FirstDate").SelectedDate = new DateTime(2027, 1, 15);
        Find<ComboBox>(ui.Form, "FirstHour").SelectedIndex = 9;
        Find<ComboBox>(ui.Form, "FirstMinute").SelectedIndex = 17;
        Find<ComboBox>(ui.Form, "Unit").SelectedIndex = 1;
        Find<CheckBox>(ui.Form, "Enabled").IsChecked = true;
        Find<CheckBox>(ui.Form, "CatchUp").IsChecked = true;
        ui.Click("Save");
        var edit = ui.Saves.Single();
        Assert.AreEqual(3L, edit.ExpectedGeneration);
        Assert.AreEqual(8L, edit.ExpectedRevision);
        var added = edit.Schedules.Single(s => s.Name == "毎時");
        Assert.IsTrue(added.Enabled && added.CatchUp);
        Assert.AreEqual("release/main", added.Target.Ref);
        Assert.AreEqual(2, added.Inputs["n"].GetInt32());
        Assert.AreEqual(new IntervalSchedule(120, new DateTimeOffset(2027, 1, 15, 9, 17, 0,
            TimeZoneInfo.Local.GetUtcOffset(new DateTime(2027, 1, 15, 9, 17, 0))).ToUniversalTime()), added.Schedule);
        Assert.AreEqual(edit.Repositories.Single().Repository, added.Target.Repository);
    });

    [TestMethod]
    public void InputsRejectUnpairedSurrogatesAndAllowValidPairsAfterCorrection() => OnUi(ui =>
    {
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        foreach (var invalid in new[] { """{"\uD800":"x"}""", """{"mode":"\uD800"}""", """{"mode":"\uDC00"}""" })
        {
            ui.Set("Inputs", invalid);
            ui.Click("Save");
            Assert.AreEqual(0, ui.Saves.Count);
            Assert.AreEqual(invalid, Find<TextBox>(ui.Form, "Inputs").Text);
            StringAssert.Contains(ui.Notice, "Inputs");
        }
        ui.Set("Inputs", """{"mode":"\uD83D\uDE00"}""");
        ui.Click("Save");
        Assert.AreEqual("😀", ui.Saves.Single().Schedules.First().Inputs["mode"].GetString());
    });

    [TestMethod]
    public void InputsUseDispatchSizeAfterEncodingAndCanBeSavedAgain() => OnUi(ui =>
    {
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        var value = new string('あ', 10_920) + "abcd";
        var json = "{\"mode\":\"" + value + "\"}";
        ui.Set("Inputs", json.Replace("abcd", "abcde"));
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        StringAssert.Contains(ui.Notice, "65,535");

        ui.Set("Inputs", json);
        ui.Click("Save");
        var saved = ui.Saves.Single().Schedules.First().Inputs;
        Assert.AreEqual(65_535, JsonSerializer.Serialize(saved).Length);
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        ui.Set("Inputs", " " + Find<TextBox>(ui.Form, "Inputs").Text);
        ui.Click("Save");
        Assert.AreEqual(2, ui.Saves.Count);
        Assert.AreEqual(value, ui.Saves.Last().Schedules.First().Inputs["mode"].GetString());
    });

    [TestMethod]
    public void BadInputsDatesAndRefsPreserveDraftAndDoNotSave() => OnUi(ui =>
    {
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        ui.Set("TaskName", "保存前の変更");
        foreach (var (field, value) in new[]
        {
            ("Amount", "0"), ("Amount", "1.5"),
            ("Workflow", "../file.yml"), ("Ref", ""), ("Ref", "foo..bar"), ("Ref", ".main"),
            ("Inputs", "[]"), ("Inputs", "{"), ("Inputs", """{"a":1,"a":2}"""),
            ("Inputs", """{"a":null}"""), ("Inputs", """{"a":{"b":true}}"""),
            ("Inputs", """{" a":"x"}"""), ("Inputs", """{"a ":"x"}"""), ("Inputs", """{"a\tb":"x"}"""),
            ("Inputs", """{"a":"ghp_dummy"}""")
        })
        {
            string Text() => ui.Form.FindName(field) is ComboBox box ? box.Text : Find<TextBox>(ui.Form, field).Text;
            var before = Text();
            ui.Set(field, value);
            ui.Click("Save");
            Assert.AreEqual(0, ui.Saves.Count, field);
            Assert.AreEqual(value, Text());
            Assert.AreEqual("保存前の変更", Find<TextBox>(ui.Form, "TaskName").Text);
            Assert.IsFalse(string.IsNullOrEmpty(ui.Notice));
            Assert.IsFalse(ui.Notice.Contains("ghp_dummy"));
            ui.Set(field, before);
        }

        Find<DatePicker>(ui.Form, "FirstDate").SelectedDate = null;
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        Find<RadioButton>(ui.Form, "Daily").IsChecked = true;
        Find<ComboBox>(ui.Form, "DailyHour").SelectedIndex = -1;
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        Find<ComboBox>(ui.Form, "DailyHour").SelectedIndex = 7;
        Find<ComboBox>(ui.Form, "DailyMinute").SelectedIndex = 42;
        ui.Click("Save");
        var schedule = ui.Saves.Single().Schedules.First();
        Assert.AreEqual("check-001", schedule.Id);
        Assert.AreEqual(new DailySchedule(new TimeOnly(7, 42)), schedule.Schedule);
    });

    [TestMethod]
    public void CancelAndConfirmDeletionAndToggle() => OnUi(ui =>
    {
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        ui.Set("TaskName", "破棄");
        ui.Click("Cancel");
        ui.Click("DeleteSchedule");
        ui.Click("Cancel");
        Assert.AreEqual(0, ui.Saves.Count);
        ui.Click("ToggleSchedule");
        var first = ui.Saves.Single().Schedules.First();
        Assert.IsFalse(first.Enabled);
        Assert.AreEqual("定期チェック", first.Name);
        ui.Select("ScheduleGrid");
        ui.Click("DeleteSchedule");
        ui.Click("Save");
        Assert.AreEqual("daily-002", ui.Saves.Last().Schedules.Single().Id);
        Assert.AreEqual(1, ui.Saves.Last().Repositories.Count);
    });

    [TestMethod]
    public void SharedLimitPreviewIncludesReservationsAndBothAffectedTasks() => OnUi(ui =>
    {
        ui.LoadUsage();
        ui.Select("RepositoryGrid");
        ui.Click("EditRepository");
        var affected = Find<TextBlock>(ui.Form, "Affected").Text;
        StringAssert.Contains(affected, "定期チェック");
        StringAssert.Contains(affected, "日次集計");
        var preview = Find<TextBlock>(ui.Form, "Preview");
        StringAssert.Contains(preview.Text, "予約 1   使用 3   空き 0");
        ui.Set("Limit", "0");
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        ui.Set("Limit", "5");
        Find<CheckBox>(ui.Form, "IncludeQueued").IsChecked = false;
        StringAssert.Contains(preview.Text, "使用 1   空き 4");
        ui.Click("Save");
        var edit = ui.Saves.Single();
        Assert.AreEqual(5, edit.Repositories.Single().MaxConcurrentJobs);
        Assert.IsFalse(edit.Repositories.Single().CountQueuedJobs);
        Assert.AreEqual(2, edit.Schedules.Count);
    });

    [TestMethod]
    public void NormalizedRepositoriesCannotBypassSharedLimit() => OnUi(ui =>
    {
        ui.Select("RepositoryGrid");
        ui.Click("AddRepository");
        ui.Set("Host", "GITHUB.example.com");
        ui.Set("Repository", "EXAMPLE/Project");
        ui.Click("Save");
        Assert.AreEqual(0, ui.Saves.Count);
        StringAssert.Contains(ui.Notice, "登録済み");
        ui.Set("Repository", "EXAMPLE/Project2");
        ui.Click("Save");
        Assert.AreEqual(new RepositoryKey("github.example.com", "example/project2"),
            ui.Saves.Single().Repositories.Last().Repository);
    });

    [TestMethod]
    public void ConflictBlocksSavingUntilReloadAndErrorsDoNotRevealDetails() => OnUi(ui =>
    {
        ui.Select("ScheduleGrid");
        ui.Click("EditSchedule");
        ui.Set("TaskName", "控える内容");
        ui.Status = OperationStatus.Busy;
        ui.Click("Save");
        StringAssert.Contains(ui.Notice, "実行中");
        ui.Status = OperationStatus.StorageError;
        ui.Click("Save");
        Assert.IsFalse(ui.Notice.Contains("sensitive"));
        ui.Status = OperationStatus.Conflict;
        ui.Click("Save");
        StringAssert.Contains(ui.Notice, "再読込");
        Assert.AreEqual("控える内容", Find<TextBox>(ui.Form, "TaskName").Text);
        Assert.IsFalse(Find<Button>(ui.View, "Save").IsEnabled);
        ui.Click("Reload");
        Assert.AreEqual(Visibility.Visible, Find<TabControl>(ui.View, "Lists").Visibility);
    });

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        (T)root.FindName(name);

    private static void OnUi(Action<Fixture> test)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { test(new Fixture()); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }

    private sealed class Fixture : IEditorSource
    {
        private EditorData data;
        public ScheduleEditor View { get; }
        public List<SettingsEdit> Saves { get; } = [];
        public string? ApprovedHost { get; set; } = "github.com";
        public Task<ApiRead<ScheduleOptions>> GetScheduleOptionsAsync(RepositoryKey repository, CancellationToken token) =>
            Task.FromResult(new ApiRead<ScheduleOptions>(ReadStatus.Complete,
                new("main", [new("check.yml", "Check")], [new("main", false), new("v1", true)])));
        public ApiRead<DispatchForm> FormResult { get; set; } = new(ReadStatus.Complete,
                new(true, true, [new("mode", "choice", true, false, ["check", "build"]),
                    new("flag", "boolean", false, false, ["true", "false"]),
                    new("count", "number", false, false, [])]));
        public Task<ApiRead<DispatchForm>> GetDispatchFormAsync(WorkflowTarget target, CancellationToken token) =>
            Task.FromResult(FormResult);
        public List<(string Host, string Owner)> Lookups { get; } = [];
        public ApiRead<IReadOnlyList<string>> Result { get; set; } = new(ReadStatus.Complete, ["App", "Tools"]);

        public Task<ApiRead<IReadOnlyList<string>>> ListRepositoriesAsync(
            string host, string owner, CancellationToken cancellationToken)
        {
            Lookups.Add((host, owner));
            return Task.FromResult(Result);
        }
        public OperationStatus Status { get; set; } = OperationStatus.Completed;
        public FrameworkElement Form => (FrameworkElement)Find<ContentControl>(View, "Form").Content;
        public string Notice => Find<TextBlock>(View, "Notice").Text;

        public Fixture()
        {
            static T Read<T>(string name) => JsonSerializer.Deserialize<T>(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples/v1", name)), SchedulerJson.Options)!;
            data = new(new(Read<SchedulesFile>("schedules.json"),
                Read<RepositorySettingsFile>("repository-settings.json"), Read<SchedulerState>("state.json")),
                new Dictionary<RepositoryKey, SlotUsage>());
            View = new(this, data);
            Layout();
        }

        public void LoadEmpty()
        {
            var snapshot = data.Snapshot;
            data = data with
            {
                Snapshot = new(snapshot.Schedules with { Schedules = [] },
                    snapshot.Settings with { Repositories = [] },
                    new SchedulerState(1, 3, 8, [], [], [], [], [], []))
            };
            Click("Reload");
        }

        public void LoadFailure(ReadStatus status)
        {
            data = data with { Failures = new Dictionary<RepositoryKey, ReadStatus>
                { [new("GITHUB.example.com", "Example/Project")] = status } };
            Click("Reload");
        }

        public void LoadUsage()
        {
            data = data with
            {
                Usage = new Dictionary<RepositoryKey, SlotUsage>
                {
                    [new("GITHUB.example.com", "Example/Project")] = new(0, 2, 1, 3, true)
                }
            };
            Click("Reload");
        }

        public Task<EditorResponse> LoadAsync() => Task.FromResult(new EditorResponse(OperationStatus.Completed, data));

        public Task<EditorResponse> SaveAsync(SettingsEdit edit)
        {
            Saves.Add(edit);
            if (Status == OperationStatus.StorageError)
                throw new IOException("sensitive");
            if (Status != OperationStatus.Completed)
                return Task.FromResult(new EditorResponse(Status));
            data = data with
            {
                Snapshot = data.Snapshot with
                {
                    Schedules = data.Snapshot.Schedules with { Schedules = edit.Schedules },
                    Settings = data.Snapshot.Settings with { Repositories = edit.Repositories }
                }
            };
            return LoadAsync();
        }

        public void Select(string grid)
        {
            Find<TabControl>(View, "Lists").SelectedIndex = grid == "ScheduleGrid" ? 0 : 1;
            Find<DataGrid>(View, grid).SelectedIndex = 0;
            Layout();
        }

        public void Set(string field, string text)
        {
            if (Form.FindName(field) is ComboBox combo) combo.Text = text;
            else Find<TextBox>(Form, field).Text = text;
        }

        public void Click(string name)
        {
            var button = Find<Button>(View, name) ?? Find<Button>(Form, name);
            Assert.IsTrue(button.IsEnabled, name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
        }

        private void Layout()
        {
            View.Measure(new Size(1500, 600));
            View.Arrange(new Rect(0, 0, 1500, 600));
            View.UpdateLayout();
            View.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        }
    }
}
