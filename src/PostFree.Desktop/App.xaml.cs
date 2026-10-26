using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

public partial class App : Application
{
    readonly IHost _host = CreateHost();

    static IHost CreateHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(_ => AppSettings.Load());
        builder.Services.AddSingleton<ServerSession>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<MainWindow>();
        return builder.Build();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Themes.ThemeResources.Initialize();
        await _host.StartAsync();
        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        await _host.StopAsync();
        _host.Dispose();
        base.OnExit(e);
    }
}
