using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using RetroImage.UI;
using RetroImage.UI.Services;


internal sealed partial class Program
{
    private static Task Main(string[] args)
    {
        Platform.Services = new BrowserPlatformServices();
        return BuildAvaloniaApp()
            .WithInterFont()
            .StartBrowserAppAsync("out");
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>();
}

internal sealed partial class BrowserPlatformServices : IPlatformServices
{
    public bool IsBrowser => true;

    public Task DownloadAsync(string fileName, byte[] data)
    {
        Download(fileName, data);
        return Task.CompletedTask;
    }

    // Implemented in wwwroot/main.js.
    [JSImport("globalThis.retroImageDownload")]
    private static partial void Download(string fileName, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);
}
