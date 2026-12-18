using System.Windows;

namespace DownloadManager;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ThemeService.Apply(!AppSettings.Load().Light);
        SmoothScrollService.Initialize();
        base.OnStartup(e);
    }

}
