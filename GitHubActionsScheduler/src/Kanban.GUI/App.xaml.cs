using System.Windows;

namespace Kanban.GUI;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LiveBoard? board = null;
        if (e.Args is ["--repo", var repository])
        {
            try
            {
                var gh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "GitHub CLI", "gh.exe");
                board = new LiveBoard(repository, gh);
            }
            catch (ArgumentException)
            {
                MessageBox.Show("github.com のリポジトリを --repo owner/name で指定してください。");
                Shutdown(2);
                return;
            }
        }
        else if (e.Args is not ([] or ["--smoke-test"]))
        {
            Shutdown(2);
            return;
        }
        var window = new MainWindow(board);
        if (e.Args is ["--smoke-test"])
            window.ContentRendered += (_, _) => window.Close();
        window.Show();
    }
}
