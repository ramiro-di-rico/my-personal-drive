using Avalonia;
using MyPersonalDrive.Services;

namespace MyPersonalDrive;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            e.SetObserved();
        };

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => ConfigureFonts(AppBuilder.Configure<App>()
                .UsePlatformDetect())
            .LogToTrace();

    /// <summary>
    /// The app's font registration, in one place so the UI tests configure exactly what ships.
    /// App.axaml asks every window for Inter in weights up to SemiBold; without the Inter collection
    /// registered, Avalonia cannot create a glyph typeface for a non-Regular weight and the app aborts
    /// on its first window.
    /// </summary>
    internal static AppBuilder ConfigureFonts(AppBuilder builder)
        => builder.WithInterFont();
}
