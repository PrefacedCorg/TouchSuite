using System.Windows;

namespace TouchSuite.InputSizeProbe;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool auto = Environment.GetCommandLineArgs()
            .Any(a => string.Equals(a, "--auto", StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow(auto);
        MainWindow = window;
        window.Show();
    }
}
