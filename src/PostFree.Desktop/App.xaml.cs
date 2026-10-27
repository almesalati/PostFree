using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop;

public partial class App : Application
{
    // A plain container: the generic host's configuration, logging and lifetime setup cost startup time and nothing here uses them.
    readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton(_ => AppSettings.Load())
        .AddSingleton<ServerSession>()
        .AddSingleton<MainViewModel>()
        .AddSingleton<MainWindow>()
        .BuildServiceProvider();

    protected override void OnStartup(StartupEventArgs e)
    {
        Perf.Init(e.Args);
        base.OnStartup(e);
        Themes.ThemeResources.Initialize(_services.GetRequiredService<AppSettings>());
        CodeEditor.Preload();
        XmlLayoutSerializer.Preload();
        Splits.Settings = _services.GetRequiredService<AppSettings>();
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services.Dispose();
        base.OnExit(e);
    }
}
