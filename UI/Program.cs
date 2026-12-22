using Avalonia;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MotorControllerApp;
using System.Device.Gpio;

namespace UI;

internal static class Program
{
    // Avalonia needs an STA thread on Windows, so this can't be top-level statements
    [STAThread]
    public static int Main(string[] args)
    {
        using var host = BuildHost(args);

        // Resolved up front so a GPIO or configuration problem fails before any window opens.
        // Disposed when the window closes, which cancels any motion still in progress.
        using var motorController = host.Services.GetRequiredService<ISynchronizedDualAxisController>();

        return ConfigureApp(() => new App(host.Services)).StartWithClassicDesktopLifetime(args);
    }

    // Looked up by name by the XAML previewer; don't rename or remove
    public static AppBuilder BuildAvaloniaApp() => ConfigureApp(() => new App());

    private static AppBuilder ConfigureApp(Func<App> createApp) =>
        AppBuilder.Configure(createApp)
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static IHost BuildHost(string[] args)
    {
        var builder = Host.CreateDefaultBuilder(args);

        builder.ConfigureServices((ctx, services) =>
        {
            // Initialize GPIO controller
            if (IsRaspberryPi())
            {
                services.AddSingleton<GpioController>();
                services.AddSingleton<IGpioController, GpioControllerWrapper>();
            }
            else // Windows, Linux dev machines, macOS — use simulation
                services.AddSingleton<IGpioController, FakeGpioController>();

            services.Configure<LinearAxisConfig>(ctx.Configuration.GetSection("LinearAxisConfig"));
            services.Configure<RotaryAxisConfig>(ctx.Configuration.GetSection("RotaryAxisConfig"));
            services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<LinearAxisConfig>>().Value);
            services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RotaryAxisConfig>>().Value);

            services.AddSingleton(sp => new SynchronizedDualAxisConfig
            {
                LinearAxisConfig = sp.GetRequiredService<LinearAxisConfig>(),
                RotaryAxisConfig = sp.GetRequiredService<RotaryAxisConfig>(),
                GearRatio = 0.4
            });

            services.AddSingleton<ISynchronizedDualAxisController, SynchronizedDualAxisController>();

        }).ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddConsole();
            logging.SetMinimumLevel(LogLevel.Information);
        }).ConfigureAppConfiguration((ctx, config) =>
        {
            config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
        });

        return builder.Build();
    }

    // Detect Raspberry Pi hardware
    private static bool IsRaspberryPi()
    {
        try
        {
            return File.ReadAllText("/proc/device-tree/model")
                       .Contains("Raspberry Pi", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
