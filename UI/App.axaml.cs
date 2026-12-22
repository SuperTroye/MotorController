using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using MotorControllerApp;

namespace UI;

public partial class App : Application
{
    private readonly IServiceProvider? _services;

    // Used by the XAML previewer, which runs without the DI host
    public App()
    {
    }

    public App(IServiceProvider services) => _services = services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (_services is not null && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(
                _services.GetRequiredService<ISynchronizedDualAxisController>(),
                _services.GetRequiredService<SynchronizedDualAxisConfig>());
        }

        base.OnFrameworkInitializationCompleted();
    }
}
