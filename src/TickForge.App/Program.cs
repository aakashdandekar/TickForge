using Avalonia;

namespace TickForge.App;

internal static class Program
{
    internal static string InitialMode { get; private set; } = "";
    internal static string InitialSymbol { get; private set; } = "";
    internal static string? ProxyUrl { get; private set; }
    internal static bool EnablePlugins { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--mode" && i + 1 < args.Length)
                InitialMode = args[++i].ToLowerInvariant();
            else if (args[i] == "--symbol" && i + 1 < args.Length)
                InitialSymbol = args[++i].ToUpperInvariant();
            else if (args[i] == "--proxy" && i + 1 < args.Length)
                ProxyUrl = args[++i];
            else if (args[i] == "--enable-plugins")
                EnablePlugins = true;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
