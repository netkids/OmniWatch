using Avalonia;

namespace OmniWatch.App;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        PortableAssetExtractor.EnsureInitialized();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
