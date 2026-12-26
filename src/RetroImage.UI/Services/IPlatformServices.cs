namespace RetroImage.UI.Services;

/// <summary>Things the desktop and browser heads do differently. Set by each head at startup.</summary>
public interface IPlatformServices
{
    bool IsBrowser { get; }

    /// <summary>Offers a file to the user as a browser download (fallback when no save picker exists).</summary>
    Task DownloadAsync(string fileName, byte[] data);
}

public sealed class DesktopPlatformServices : IPlatformServices
{
    public bool IsBrowser => false;

    public Task DownloadAsync(string fileName, byte[] data) =>
        throw new NotSupportedException("Downloads are only used in the browser.");
}

public static class Platform
{
    public static IPlatformServices Services { get; set; } = new DesktopPlatformServices();
}
