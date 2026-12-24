using System.Windows;
using Scheduler.GUI.Operations;

namespace Scheduler.GUI;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is not ([] or ["--smoke-test"]))
        {
            Shutdown(2);
            return;
        }
        try
        {
            var shell = new MainWindow(GuiServices.Create(), e.Args.Length != 0);
            shell.Show();
        }
        catch (Exception)
        {
            if (e.Args.Length == 0)
                MessageBox.Show("起動できません。実行ユーザー、保存先と配布先を確認してください。");
            Shutdown(1);
        }
    }
}
