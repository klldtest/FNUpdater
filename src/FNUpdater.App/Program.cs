using Avalonia;

namespace FNUpdater;

internal static class Program
{
    private static Mutex? _one;

    [STAThread]
    public static void Main(string[] args)
    {
        _one = new Mutex(true, "FNUpdater.SingleInstance", out bool created);
        if (!created) return;
        if (OperatingSystem.IsLinux())
        {
            try { NativeEngine.mallopt(-8, 2); } catch { }
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
