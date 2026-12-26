using System.Text;

namespace RetroImage.Core.Optical;

/// <summary>Writes CD images in other container formats (conversion).</summary>
public static class CdImageWriter
{
    /// <summary>Writes the first data track as a plain .iso (2048-byte sectors), sector for sector.</summary>
    public static void WriteIso(OpticalImage image, Stream output)
    {
        var buffer = new byte[2048];
        var track = image.DataTrack;
        for (long i = 0; i < track.Frames; i++)
        {
            track.ReadUser(i, buffer);
            output.Write(buffer);
        }
    }

    /// <summary>
    /// Writes every track into one .bin of raw 2352-byte frames and returns the
    /// matching .cue sheet. Data stored as 2048-byte sectors gets a regenerated
    /// sync, header, EDC and ECC; audio is written as 16-bit little-endian PCM.
    /// </summary>
    public static string WriteBinCue(OpticalImage image, Stream binOutput, string binFileName)
    {
        var cue = new StringBuilder();
        cue.Append("FILE \"").Append(binFileName).Append("\" BINARY\r\n");
        var frame = new byte[CdSector.RawSize];
        long position = 0;   // frames written to the .bin
        long absolute = 0;   // absolute LBA on the disc (LBA 0 = 00:02:00)

        for (int i = 0; i < image.CdTracks.Count; i++)
        {
            var track = image.CdTracks[i];
            cue.Append($"  TRACK {track.Number:D2} {track.CueMode}\r\n");
            // Track 1's 2-second pregap is implicit; later pregaps are written as PREGAP (not stored).
            if (i > 0 && track.Pregap > 0)
            {
                cue.Append($"    PREGAP {Msf(track.Pregap)}\r\n");
                absolute += track.Pregap;
            }
            cue.Append($"    INDEX 01 {Msf(position)}\r\n");
            for (long f = 0; f < track.Frames; f++)
            {
                track.ReadRaw(f, absolute + f, frame);
                binOutput.Write(frame);
            }
            position += track.Frames;
            absolute += track.Frames;
        }
        return cue.ToString();
    }

    /// <summary>Size in bytes of the .bin <see cref="WriteBinCue"/> produces.</summary>
    public static long BinSize(OpticalImage image) => image.CdTracks.Sum(t => t.Frames) * CdSector.RawSize;

    public static string Msf(long frames) => $"{frames / 75 / 60:D2}:{frames / 75 % 60:D2}:{frames % 75:D2}";
}
