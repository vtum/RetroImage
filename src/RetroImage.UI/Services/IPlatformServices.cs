namespace RetroImage.UI.Services;

/// <summary>Things the desktop and browser heads do differently. Set by each head at startup.</summary>
public interface IPlatformServices
{
    bool IsBrowser { get; }

    /// <summary>Offers a file to the user as a browser download (fallback when no save picker exists).</summary>
    Task DownloadAsync(string fileName, byte[] data);

    /// <summary>A stream that becomes a browser download when disposed; data is handed over in pieces.</summary>
    Stream OpenDownload(string fileName);

    /// <summary>Largest file that can be opened (the browser has a 2 GB memory limit).</summary>
    long MaxOpenBytes { get; }

    /// <summary>True in browsers without a native save dialog (Firefox, Safari): files are saved as downloads.</summary>
    bool PreferDownloads { get; }
}

public sealed class DesktopPlatformServices : IPlatformServices
{
    public bool IsBrowser => false;

    public Task DownloadAsync(string fileName, byte[] data) =>
        throw new NotSupportedException("Downloads are only used in the browser.");

    public Stream OpenDownload(string fileName) =>
        throw new NotSupportedException("Downloads are only used in the browser.");

    public long MaxOpenBytes => long.MaxValue;

    public bool PreferDownloads => false;
}

public static class Platform
{
    public static IPlatformServices Services { get; set; } = new DesktopPlatformServices();
}
