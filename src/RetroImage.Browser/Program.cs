using System;
using System.IO;
using System.Threading;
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

    // The whole app (image + working memory) must fit in the 2 GB WebAssembly heap.
    public long MaxOpenBytes => 1_200_000_000;

    public Stream OpenDownload(string fileName) => new DownloadStream(fileName);

    public bool PreferDownloads => !HasNativeSavePicker();

    [JSImport("globalThis.retroImageHasNativeSavePicker")]
    private static partial bool HasNativeSavePicker();

    // Implemented in wwwroot/main.js.
    [JSImport("globalThis.retroImageDownload")]
    private static partial void Download(string fileName, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("globalThis.retroImageDownloadBegin")]
    internal static partial int DownloadBegin(string fileName);

    [JSImport("globalThis.retroImageDownloadAppend")]
    internal static partial void DownloadAppend(int id, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("globalThis.retroImageDownloadEnd")]
    internal static partial void DownloadEnd(int id);
}

/// <summary>Write-only stream whose pieces are copied into JavaScript memory and saved as one download on dispose.</summary>
internal sealed class DownloadStream(string fileName) : Stream
{
    private readonly int _id = BrowserPlatformServices.DownloadBegin(fileName);
    private long _length;
    private bool _done;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position { get => _length; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        // JS copies each piece out of the .NET heap, so nothing accumulates here.
        const int piece = 1 << 20;
        while (buffer.Length > 0)
        {
            int n = Math.Min(piece, buffer.Length);
            BrowserPlatformServices.DownloadAppend(_id, buffer[..n].ToArray());
            buffer = buffer[n..];
            _length += n;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_done)
        {
            _done = true;
            BrowserPlatformServices.DownloadEnd(_id);
        }
        base.Dispose(disposing);
    }
}
