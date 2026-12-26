namespace RetroImage.Core.Optical.Chd;

/// <summary>
/// Minimal FLAC frame decoder for CHD "cdfl" hunks: a headerless sequence of
/// FLAC frames holding 16-bit stereo samples, written out as big-endian
/// sample pairs (as MAME stores CD audio in CHDs).
/// </summary>
internal static class FlacDecoder
{
    private static readonly int[][] FixedCoefficients =
    [
        [],
        [1],
        [2, -1],
        [3, -3, 1],
        [4, -6, 4, -1],
    ];

    /// <summary>
    /// Decodes frames until <paramref name="output"/> holds <paramref name="byteCount"/> bytes.
    /// Returns the input offset just past the last frame consumed.
    /// </summary>
    public static int Decode(byte[] input, int offset, int length, byte[] output, int byteCount)
    {
        var reader = new BitReader(input, offset, length);
        int totalSamples = byteCount / 4; // stereo, 16-bit
        int written = 0;
        int[][] channels = [new int[65536], new int[65536]];

        while (written < totalSamples)
        {
            int blockSize = ReadFrameHeader(reader, out int channelAssignment, out int sampleBits);
            int numChannels = channelAssignment <= 7 ? channelAssignment + 1 : 2;
            if (numChannels != 2) throw new InvalidDataException("CHD FLAC data is not stereo.");

            for (int ch = 0; ch < 2; ch++)
            {
                int bps = sampleBits;
                if ((channelAssignment == 8 && ch == 1) || (channelAssignment == 9 && ch == 0) || (channelAssignment == 10 && ch == 1)) bps++;
                DecodeSubframe(reader, channels[ch], blockSize, bps);
            }

            var left = channels[0];
            var right = channels[1];
            for (int i = 0; i < blockSize; i++)
            {
                int l, r;
                switch (channelAssignment)
                {
                    case 8: l = left[i]; r = l - right[i]; break;            // left/side
                    case 9: r = right[i]; l = left[i] + r; break;            // side/right
                    case 10:                                                 // mid/side
                        int mid = (left[i] << 1) | (right[i] & 1);
                        l = (mid + right[i]) >> 1;
                        r = (mid - right[i]) >> 1;
                        break;
                    default: l = left[i]; r = right[i]; break;
                }
                if (written >= totalSamples) break;
                int o = written * 4;
                output[o] = (byte)(l >> 8);
                output[o + 1] = (byte)l;
                output[o + 2] = (byte)(r >> 8);
                output[o + 3] = (byte)r;
                written++;
            }

            reader.AlignToByte();
            reader.Read(16); // frame CRC-16
        }
        return reader.BytePosition;
    }

    private static int ReadFrameHeader(BitReader r, out int channelAssignment, out int sampleBits)
    {
        uint sync = r.Read(14);
        if (sync != 0x3FFE) throw new InvalidDataException("Lost FLAC frame sync in CHD data.");
        r.Read(1); // reserved
        r.Read(1); // blocking strategy
        int blockSizeCode = (int)r.Read(4);
        int sampleRateCode = (int)r.Read(4);
        channelAssignment = (int)r.Read(4);
        int sampleSizeCode = (int)r.Read(3);
        r.Read(1);
        sampleBits = sampleSizeCode switch { 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, _ => 16 };

        // UTF-8 style frame/sample number.
        uint first = r.Read(8);
        int extra = first < 0x80 ? 0 : first < 0xE0 ? 1 : first < 0xF0 ? 2 : first < 0xF8 ? 3 : first < 0xFC ? 4 : first < 0xFE ? 5 : 6;
        for (int i = 0; i < extra; i++) r.Read(8);

        int blockSize = blockSizeCode switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (blockSizeCode - 2),
            6 => (int)r.Read(8) + 1,
            7 => (int)r.Read(16) + 1,
            >= 8 => 256 << (blockSizeCode - 8),
            _ => throw new InvalidDataException("Reserved FLAC block size."),
        };
        if (sampleRateCode == 12) r.Read(8);
        else if (sampleRateCode is 13 or 14) r.Read(16);
        r.Read(8); // header CRC-8
        return blockSize;
    }

    private static void DecodeSubframe(BitReader r, int[] samples, int blockSize, int bps)
    {
        r.Read(1); // zero padding
        int type = (int)r.Read(6);
        int wasted = 0;
        if (r.ReadBit()) wasted = r.ReadUnary() + 1;
        bps -= wasted;

        if (type == 0)
        {
            int value = r.ReadSigned(bps);
            Array.Fill(samples, value, 0, blockSize);
        }
        else if (type == 1)
        {
            for (int i = 0; i < blockSize; i++) samples[i] = r.ReadSigned(bps);
        }
        else if (type is >= 8 and <= 12)
        {
            int order = type & 7;
            for (int i = 0; i < order; i++) samples[i] = r.ReadSigned(bps);
            DecodeResidual(r, samples, blockSize, order);
            var c = FixedCoefficients[order];
            for (int i = order; i < blockSize; i++)
            {
                long sum = 0;
                for (int j = 0; j < order; j++) sum += (long)c[j] * samples[i - 1 - j];
                samples[i] += (int)sum;
            }
        }
        else if (type >= 32)
        {
            int order = (type & 31) + 1;
            for (int i = 0; i < order; i++) samples[i] = r.ReadSigned(bps);
            int precision = (int)r.Read(4) + 1;
            if (precision == 16) throw new InvalidDataException("Invalid FLAC LPC precision.");
            int shift = r.ReadSigned(5);
            var coefs = new int[order];
            for (int i = 0; i < order; i++) coefs[i] = r.ReadSigned(precision);
            DecodeResidual(r, samples, blockSize, order);
            for (int i = order; i < blockSize; i++)
            {
                long sum = 0;
                for (int j = 0; j < order; j++) sum += (long)coefs[j] * samples[i - 1 - j];
                samples[i] += (int)(sum >> shift);
            }
        }
        else
        {
            throw new InvalidDataException($"Reserved FLAC subframe type {type}.");
        }

        if (wasted > 0)
            for (int i = 0; i < blockSize; i++) samples[i] <<= wasted;
    }

    private static void DecodeResidual(BitReader r, int[] samples, int blockSize, int predictorOrder)
    {
        int method = (int)r.Read(2);
        if (method > 1) throw new InvalidDataException("Reserved FLAC residual coding method.");
        int paramBits = method == 0 ? 4 : 5;
        int escape = method == 0 ? 15 : 31;
        int partitionOrder = (int)r.Read(4);
        int partitions = 1 << partitionOrder;
        int pos = predictorOrder;

        for (int p = 0; p < partitions; p++)
        {
            int count = (blockSize >> partitionOrder) - (p == 0 ? predictorOrder : 0);
            int param = (int)r.Read(paramBits);
            if (param == escape)
            {
                int bits = (int)r.Read(5);
                for (int i = 0; i < count; i++) samples[pos++] = r.ReadSigned(bits);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    uint q = (uint)r.ReadUnary();
                    uint value = (q << param) | r.Read(param);
                    samples[pos++] = (int)(value >> 1) ^ -(int)(value & 1);
                }
            }
        }
    }
}
