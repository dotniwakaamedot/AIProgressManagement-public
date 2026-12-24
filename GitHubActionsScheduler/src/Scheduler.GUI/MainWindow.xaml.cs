using System.Windows;
using Scheduler.Core.Contracts;
using Scheduler.GUI.Monitoring;
using Scheduler.GUI.Operations;
using Scheduler.GUI.Schedules;

namespace Scheduler.GUI;

public partial class MainWindow : Window
{
    private readonly GuiServices services;

    public MainWindow(GuiServices services, bool smokeTest = false)
    {
        InitializeComponent();
        this.services = services;
        MonitorHost.Content = new MonitoringView(services.Monitor);
        if (services.Monitor.Dispatcher is null)
            ConfigurationWarning.Visibility = Visibility.Visible;
        if (smokeTest)
        {
            // 描画試験は保存先、GitHub、タスク スケジューラにアクセスしない。
            const int schema = SchedulerJson.SchemaVersion;
            var empty = new SchedulerSnapshot(new(schema, 0, []), new(schema, 0, []),
                new(schema, 0, 0, [], [], [], [], [], []));
            EditorHost.Content = new ScheduleEditor(services.Editor, new(empty, new Dictionary<RepositoryKey, SlotUsage>()));
            IsEnabled = false;
            ContentRendered += (_, _) => Close();
        }
        else
            SourceInitialized += async (_, _) => await LoadAsync(false);
    }

    private async void Load_Click(object sender, RoutedEventArgs e) => await LoadAsync(sender == Initialize);

    private async Task LoadAsync(bool initialize)
    {
        if (!Startup.IsEnabled || EditorHost.Content != Startup) return;
        Startup.IsEnabled = false;
        try
        {
            var response = initialize
                ? await services.InitializeAsync()
                : await services.Editor.LoadLocalAsync();
            if (response is { Status: OperationStatus.Completed, Data: not null })
                EditorHost.Content = new ScheduleEditor(services.Editor, response.Data);
            else
                StartupNotice.Text = MonitorText.Status(response.Status);
        }
        catch (Exception)
        {
            StartupNotice.Text = "設定を開けません。新規導入時だけ初期化してください。既存の保存先はファイルとアクセス権を確認してください。";
        }
        finally
        {
            Startup.IsEnabled = true;
        }
    }
}
