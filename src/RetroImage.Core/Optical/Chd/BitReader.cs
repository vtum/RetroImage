namespace RetroImage.Core.Optical.Chd;

/// <summary>Reads bits most-significant first; reading past the end yields zeros (and sets <see cref="Overflow"/>).</summary>
internal sealed class BitReader(byte[] data, int offset, int length)
{
    private readonly int _end = offset + length;
    private int _bytePos = offset;
    private ulong _buffer;
    private int _bits;

    public bool Overflow { get; private set; }

    private void Fill(int needed)
    {
        while (_bits < needed)
        {
            ulong next = 0;
            if (_bytePos < _end) next = data[_bytePos];
            else Overflow |= _bits < needed && _bytePos >= _end + 8;
            _bytePos++;
            _buffer |= next << (56 - _bits);
            _bits += 8;
        }
    }

    public uint Peek(int count)
    {
        if (count == 0) return 0;
        Fill(count);
        return (uint)(_buffer >> (64 - count));
    }

    public void Remove(int count)
    {
        _buffer <<= count;
        _bits -= count;
    }

    public uint Read(int count)
    {
        if (count == 0) return 0;
        if (count > 32) throw new ArgumentOutOfRangeException(nameof(count));
        uint v = Peek(count);
        Remove(count);
        return v;
    }

    public int ReadSigned(int count)
    {
        if (count == 0) return 0;
        uint v = Read(count);
        int shift = 32 - count;
        return (int)(v << shift) >> shift;
    }

    public bool ReadBit() => Read(1) != 0;

    /// <summary>Counts zero bits up to the next one bit (consuming it).</summary>
    public int ReadUnary()
    {
        int zeros = 0;
        while (!ReadBit())
        {
            zeros++;
            if (zeros > 1 << 20) throw new InvalidDataException("Corrupt unary code.");
        }
        return zeros;
    }

    public void AlignToByte() => Remove(_bits % 8);

    /// <summary>Absolute byte position of the next unread bit (after <see cref="AlignToByte"/>).</summary>
    public int BytePosition => _bytePos - _bits / 8;
}

/// <summary>
/// The canonical Huffman decoder used by CHD (port of MAME's huffman_decoder):
/// trees are transmitted either RLE-coded or Huffman-coded.
/// </summary>
internal sealed class HuffmanDecoder
{
    private readonly int _numCodes;
    private readonly int _maxBits;
    private readonly byte[] _numBits;
    private readonly uint[] _bits;
    private ushort[] _lookup = [];

    public HuffmanDecoder(int numCodes, int maxBits)
    {
        _numCodes = numCodes;
        _maxBits = maxBits;
        _numBits = new byte[numCodes];
        _bits = new uint[numCodes];
    }

    public int Decode(BitReader reader)
    {
        uint bits = reader.Peek(_maxBits);
        ushort entry = _lookup[bits];
        reader.Remove(entry & 0x1F);
        return entry >> 5;
    }

    public void ImportTreeRle(BitReader reader)
    {
        int numBits = _maxBits >= 16 ? 5 : _maxBits >= 8 ? 4 : 3;
        int cur = 0;
        while (cur < _numCodes)
        {
            int nodeBits = (int)reader.Read(numBits);
            if (nodeBits != 1)
            {
                _numBits[cur++] = (byte)nodeBits;
                continue;
            }
            nodeBits = (int)reader.Read(numBits);
            if (nodeBits == 1)
            {
                _numBits[cur++] = 1;
                continue;
            }
            int repeat = (int)reader.Read(numBits) + 3;
            while (repeat-- > 0)
            {
                if (cur >= _numCodes) throw new InvalidDataException("CHD Huffman tree overflows.");
                _numBits[cur++] = (byte)nodeBits;
            }
        }
        Build();
    }

    public void ImportTreeHuffman(BitReader reader)
    {
        var small = new HuffmanDecoder(24, 6);
        small._numBits[0] = (byte)reader.Read(3);
        int start = (int)reader.Read(3) + 1;
        int count = 0;
        for (int index = 1; index < 24; index++)
        {
            if (index < start || count == 7)
            {
                small._numBits[index] = 0;
            }
            else
            {
                count = (int)reader.Read(3);
                small._numBits[index] = (byte)(count == 7 ? 0 : count);
            }
        }
        small.Build();

        int temp = _numCodes - 9;
        int rleFullBits = 0;
        while (temp != 0) { temp >>= 1; rleFullBits++; }

        int last = 0;
        int cur = 0;
        while (cur < _numCodes)
        {
            int value = small.Decode(reader);
            if (value != 0)
            {
                _numBits[cur++] = (byte)(last = value - 1);
            }
            else
            {
                int repeat = (int)reader.Read(3) + 2;
                if (repeat == 7 + 2) repeat += (int)reader.Read(rleFullBits);
                for (; repeat != 0 && cur < _numCodes; repeat--) _numBits[cur++] = (byte)last;
            }
        }
        Build();
    }

    private void Build()
    {
        // Canonical code assignment.
        var histogram = new uint[33];
        for (int i = 0; i < _numCodes; i++)
        {
            if (_numBits[i] > _maxBits) throw new InvalidDataException("CHD Huffman code is too long.");
            histogram[_numBits[i]]++;
        }
        uint curStart = 0;
        for (int len = 32; len > 0; len--)
        {
            uint nextStart = (curStart + histogram[len]) >> 1;
            if (len != 1 && nextStart * 2 != curStart + histogram[len])
                throw new InvalidDataException("CHD Huffman tree is inconsistent.");
            histogram[len] = curStart;
            curStart = nextStart;
        }
        for (int i = 0; i < _numCodes; i++)
            if (_numBits[i] > 0) _bits[i] = histogram[_numBits[i]]++;

        // Lookup table indexed by the next maxBits bits.
        _lookup = new ushort[1 << _maxBits];
        for (int i = 0; i < _numCodes; i++)
        {
            int nb = _numBits[i];
            if (nb == 0) continue;
            ushort value = (ushort)((i << 5) | nb);
            int shift = _maxBits - nb;
            int first = (int)(_bits[i] << shift);
            int last = first + (1 << shift);
            for (int j = first; j < last; j++) _lookup[j] = value;
        }
    }
}
