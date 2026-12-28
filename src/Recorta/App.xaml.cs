using System.IO;
using System.Windows;

namespace Recorta;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var window = new MainWindow();
        var firstFile = e.Args.FirstOrDefault(a => File.Exists(a));
        if (firstFile is not null)
        {
            window.InitialFilePath = Path.GetFullPath(firstFile);
        }

        window.Show();
    }
}
