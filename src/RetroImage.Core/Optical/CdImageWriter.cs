using System.Text;

namespace RetroImage.Core.Optical;

/// <summary>
/// Writes CD images in other container formats (conversion). Output is streamed
/// in blocks of about 1 MB, so a full CD never has to fit in memory twice.
/// </summary>
public static class CdImageWriter
{
    private const int BlockFrames = 448; // ~1 MB of 2352-byte frames, ~0.9 MB of 2048-byte sectors

    /// <summary>Writes the first data track as a plain .iso (2048-byte sectors), sector for sector.</summary>
    public static async Task WriteIsoAsync(OpticalImage image, Stream output, CancellationToken cancellationToken = default)
    {
        var track = image.DataTrack;
        var block = new byte[BlockFrames * 2048];
        for (long first = 0; first < track.Frames; first += BlockFrames)
        {
            int count = (int)Math.Min(BlockFrames, track.Frames - first);
            for (int i = 0; i < count; i++) track.ReadUser(first + i, block.AsSpan(i * 2048, 2048));
            await output.WriteAsync(block.AsMemory(0, count * 2048), cancellationToken);
        }
    }

    public static void WriteIso(OpticalImage image, Stream output) =>
        WriteIsoAsync(image, output).GetAwaiter().GetResult();

    /// <summary>
    /// Writes every track into one .bin of raw 2352-byte frames and returns the
    /// matching .cue sheet. Data stored as 2048-byte sectors gets a regenerated
    /// sync, header, EDC and ECC; audio is written as 16-bit little-endian PCM.
    /// </summary>
    /// <param name="replaceDataTrack">
    /// Optional writer for the data track's 2048-byte sectors (a rebuilt ISO streamed
    /// straight in), together with its sector count; other tracks are copied.
    /// </param>
    public static async Task<string> WriteBinCueAsync(OpticalImage image, Stream binOutput, string binFileName,
        CancellationToken cancellationToken = default, (Func<Stream, Task> Write, long Frames)? replaceDataTrack = null)
    {
        var cue = new StringBuilder();
        cue.Append("FILE \"").Append(binFileName).Append("\" BINARY\r\n");
        var block = new byte[BlockFrames * CdSector.RawSize];
        long position = 0;   // frames written to the .bin
        long absolute = 0;   // absolute LBA on the disc (LBA 0 = 00:02:00)

        for (int t = 0; t < image.CdTracks.Count; t++)
        {
            var track = image.CdTracks[t];
            cue.Append($"  TRACK {track.Number:D2} {track.CueMode}\r\n");
            // Track 1's 2-second pregap is implicit; later pregaps are written as PREGAP (not stored).
            if (t > 0 && track.Pregap > 0)
            {
                cue.Append($"    PREGAP {Msf(track.Pregap)}\r\n");
                absolute += track.Pregap;
            }
            cue.Append($"    INDEX 01 {Msf(position)}\r\n");
            if (replaceDataTrack is { } replacement && track == image.DataTrack)
            {
                var encoder = new RawFrameEncoderStream(binOutput, track.Kind, absolute);
                await replacement.Write(encoder);
                await encoder.FinishAsync(replacement.Frames, cancellationToken);
                position += replacement.Frames;
                absolute += replacement.Frames;
                continue;
            }
            for (long first = 0; first < track.Frames; first += BlockFrames)
            {
                int count = (int)Math.Min(BlockFrames, track.Frames - first);
                for (int i = 0; i < count; i++)
                    track.ReadRaw(first + i, absolute + first + i, block.AsSpan(i * CdSector.RawSize, CdSector.RawSize));
                await binOutput.WriteAsync(block.AsMemory(0, count * CdSector.RawSize), cancellationToken);
            }
            position += track.Frames;
            absolute += track.Frames;
        }
        return cue.ToString();
    }

    public static string WriteBinCue(OpticalImage image, Stream binOutput, string binFileName) =>
        WriteBinCueAsync(image, binOutput, binFileName).GetAwaiter().GetResult();

    /// <summary>Turns a stream of 2048-byte sectors into raw 2352-byte frames as it is written.</summary>
    private sealed class RawFrameEncoderStream(Stream inner, CdTrackKind kind, long firstLba) : Stream
    {
        private readonly byte[] _pending = new byte[2048];
        private int _pendingLength;
        private long _frames;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _frames * 2048 + _pendingLength;
        public override long Position { get => Length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var output = new byte[(buffer.Length / 2048 + 1) * CdSector.RawSize];
            int produced = 0;
            while (buffer.Length > 0)
            {
                int n = Math.Min(2048 - _pendingLength, buffer.Length);
                buffer.Span[..n].CopyTo(_pending.AsSpan(_pendingLength));
                _pendingLength += n;
                buffer = buffer[n..];
                if (_pendingLength == 2048)
                {
                    Encode(output.AsSpan(produced, CdSector.RawSize));
                    produced += CdSector.RawSize;
                }
            }
            if (produced > 0) await inner.WriteAsync(output.AsMemory(0, produced), cancellationToken);
        }

        private void Encode(Span<byte> frame)
        {
            if (kind == CdTrackKind.Mode2) CdSector.BuildMode2Form1(frame, firstLba + _frames, _pending);
            else CdSector.BuildMode1(frame, firstLba + _frames, _pending);
            _frames++;
            _pendingLength = 0;
        }

        /// <summary>Flushes a partial last sector and checks the sector count.</summary>
        public async Task FinishAsync(long expectedFrames, CancellationToken cancellationToken)
        {
            if (_pendingLength > 0)
            {
                _pending.AsSpan(_pendingLength).Clear();
                var frame = new byte[CdSector.RawSize];
                Encode(frame);
                await inner.WriteAsync(frame, cancellationToken);
            }
            if (_frames != expectedFrames)
                throw new IOException($"The rebuilt data track has {_frames} sectors, expected {expectedFrames}.");
        }
    }

    /// <summary>Size in bytes of the .bin <see cref="WriteBinCueAsync"/> produces.</summary>
    public static long BinSize(OpticalImage image) => image.CdTracks.Sum(t => t.Frames) * CdSector.RawSize;

    public static string Msf(long frames) => $"{frames / 75 / 60:D2}:{frames / 75 % 60:D2}:{frames % 75:D2}";
}
