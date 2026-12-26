namespace RetroImage.Core.Optical.Chd;

/// <summary>
/// Raw LZMA decoder (no header), following the LZMA specification's reference
/// decoder. The output buffer doubles as the dictionary, which is enough for
/// CHD hunks: each hunk is a separate stream no larger than the output.
/// </summary>
internal sealed class LzmaDecoder
{
    private const int NumStates = 12;
    private const int PosBitsMax = 4;
    private const int EndPosModelIndex = 14;
    private const int NumFullDistances = 1 << (EndPosModelIndex >> 1);
    private const int NumAlignBits = 4;
    private const int MatchMinLen = 2;

    private readonly int _lc, _lp, _pb;

    private byte[] _in = [];
    private int _inPos, _inEnd;
    private uint _range, _code;

    private ushort[] _literal = [];
    private readonly ushort[] _isMatch = new ushort[NumStates << PosBitsMax];
    private readonly ushort[] _isRep = new ushort[NumStates];
    private readonly ushort[] _isRepG0 = new ushort[NumStates];
    private readonly ushort[] _isRepG1 = new ushort[NumStates];
    private readonly ushort[] _isRepG2 = new ushort[NumStates];
    private readonly ushort[] _isRep0Long = new ushort[NumStates << PosBitsMax];
    private readonly ushort[][] _posSlot = new ushort[4][];
    private readonly ushort[] _posDecoders = new ushort[1 + NumFullDistances - EndPosModelIndex];
    private readonly ushort[] _align = new ushort[1 << NumAlignBits];
    private readonly LenDecoder _lenDecoder = new();
    private readonly LenDecoder _repLenDecoder = new();

    public LzmaDecoder(int lc = 3, int lp = 0, int pb = 2)
    {
        _lc = lc;
        _lp = lp;
        _pb = pb;
        for (int i = 0; i < 4; i++) _posSlot[i] = new ushort[1 << 6];
    }

    private static void Init(ushort[] probs) => Array.Fill(probs, (ushort)1024);

    /// <summary>Decodes exactly <paramref name="output"/>.Length bytes.</summary>
    public void Decode(byte[] input, int offset, int length, byte[] output, int outputLength)
    {
        _in = input;
        _inPos = offset;
        _inEnd = offset + length;
        _literal = new ushort[0x300 << (_lc + _lp)];
        Init(_literal); Init(_isMatch); Init(_isRep); Init(_isRepG0); Init(_isRepG1); Init(_isRepG2); Init(_isRep0Long);
        foreach (var p in _posSlot) Init(p);
        Init(_posDecoders); Init(_align);
        _lenDecoder.Init(); _repLenDecoder.Init();

        // Range coder init: first byte is always 0, then 4 bytes of code.
        if (NextByte() != 0) throw new InvalidDataException("Corrupt LZMA stream.");
        _range = 0xFFFFFFFF;
        _code = 0;
        for (int i = 0; i < 4; i++) _code = (_code << 8) | NextByte();

        uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
        int state = 0;
        int outPos = 0;
        int pbMask = (1 << _pb) - 1, lpMask = (1 << _lp) - 1;

        while (outPos < outputLength)
        {
            int posState = outPos & pbMask;
            if (DecodeBit(ref _isMatch[(state << PosBitsMax) + posState]) == 0)
            {
                int prevByte = outPos > 0 ? output[outPos - 1] : 0;
                int litState = ((outPos & lpMask) << _lc) + (prevByte >> (8 - _lc));
                int baseIndex = 0x300 * litState;
                uint symbol = 1;
                if (state >= 7)
                {
                    uint matchByte = output[outPos - (int)rep0 - 1];
                    do
                    {
                        uint matchBit = (matchByte >> 7) & 1;
                        matchByte <<= 1;
                        uint bit = DecodeBit(ref _literal[baseIndex + (int)(((1 + matchBit) << 8) + symbol)]);
                        symbol = (symbol << 1) | bit;
                        if (matchBit != bit) break;
                    } while (symbol < 0x100);
                }
                while (symbol < 0x100) symbol = (symbol << 1) | DecodeBit(ref _literal[baseIndex + (int)symbol]);
                output[outPos++] = (byte)symbol;
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                continue;
            }

            int len;
            if (DecodeBit(ref _isRep[state]) != 0)
            {
                if (outPos == 0) throw new InvalidDataException("Corrupt LZMA stream (repeat at start).");
                if (DecodeBit(ref _isRepG0[state]) == 0)
                {
                    if (DecodeBit(ref _isRep0Long[(state << PosBitsMax) + posState]) == 0)
                    {
                        state = state < 7 ? 9 : 11;
                        output[outPos] = output[outPos - (int)rep0 - 1];
                        outPos++;
                        continue;
                    }
                }
                else
                {
                    uint dist;
                    if (DecodeBit(ref _isRepG1[state]) == 0)
                    {
                        dist = rep1;
                    }
                    else
                    {
                        if (DecodeBit(ref _isRepG2[state]) == 0) dist = rep2;
                        else { dist = rep3; rep3 = rep2; }
                        rep2 = rep1;
                    }
                    rep1 = rep0;
                    rep0 = dist;
                }
                len = _repLenDecoder.Decode(this, posState);
                state = state < 7 ? 8 : 11;
            }
            else
            {
                rep3 = rep2; rep2 = rep1; rep1 = rep0;
                len = _lenDecoder.Decode(this, posState);
                state = state < 7 ? 7 : 10;
                rep0 = DecodeDistance(len);
                if (rep0 == 0xFFFFFFFF) break; // end marker
            }

            len += MatchMinLen;
            if (rep0 >= outPos) throw new InvalidDataException("Corrupt LZMA stream (distance beyond start).");
            int src = outPos - (int)rep0 - 1;
            for (int i = 0; i < len && outPos < outputLength; i++) output[outPos++] = output[src + i];
        }
    }

    private uint DecodeDistance(int len)
    {
        int lenState = Math.Min(len, 3);
        uint posSlot = BitTree(_posSlot[lenState], 6);
        if (posSlot < 4) return posSlot;
        int numDirectBits = (int)(posSlot >> 1) - 1;
        uint dist = (2 | (posSlot & 1)) << numDirectBits;
        if (posSlot < EndPosModelIndex)
            return dist + ReverseBitTree(_posDecoders, (int)(dist - posSlot), numDirectBits);
        dist += DirectBits(numDirectBits - NumAlignBits) << NumAlignBits;
        return dist + ReverseBitTree(_align, 0, NumAlignBits);
    }

    private byte NextByte() => _inPos < _inEnd ? _in[_inPos++] : (byte)0;

    private void Normalize()
    {
        if (_range < 1u << 24)
        {
            _range <<= 8;
            _code = (_code << 8) | NextByte();
        }
    }

    private uint DecodeBit(ref ushort prob)
    {
        uint bound = (_range >> 11) * prob;
        uint bit;
        if (_code < bound)
        {
            prob += (ushort)((2048 - prob) >> 5);
            _range = bound;
            bit = 0;
        }
        else
        {
            prob -= (ushort)(prob >> 5);
            _code -= bound;
            _range -= bound;
            bit = 1;
        }
        Normalize();
        return bit;
    }

    private uint DirectBits(int count)
    {
        uint result = 0;
        while (count-- > 0)
        {
            _range >>= 1;
            _code -= _range;
            uint t = 0u - (_code >> 31);
            _code += _range & t;
            Normalize();
            result = (result << 1) + (t + 1);
        }
        return result;
    }

    private uint BitTree(ushort[] probs, int numBits, int baseIndex = 0)
    {
        uint m = 1;
        for (int i = 0; i < numBits; i++) m = (m << 1) + DecodeBit(ref probs[baseIndex + (int)m]);
        return m - (1u << numBits);
    }

    private uint ReverseBitTree(ushort[] probs, int baseIndex, int numBits)
    {
        uint m = 1, symbol = 0;
        for (int i = 0; i < numBits; i++)
        {
            uint bit = DecodeBit(ref probs[baseIndex + (int)m]);
            m = (m << 1) + bit;
            symbol |= bit << i;
        }
        return symbol;
    }

    private sealed class LenDecoder
    {
        private ushort _choice, _choice2;
        private readonly ushort[][] _low = new ushort[1 << PosBitsMax][];
        private readonly ushort[][] _mid = new ushort[1 << PosBitsMax][];
        private readonly ushort[] _high = new ushort[1 << 8];

        public LenDecoder()
        {
            for (int i = 0; i < _low.Length; i++) { _low[i] = new ushort[1 << 3]; _mid[i] = new ushort[1 << 3]; }
        }

        public void Init()
        {
            _choice = _choice2 = 1024;
            foreach (var p in _low) Array.Fill(p, (ushort)1024);
            foreach (var p in _mid) Array.Fill(p, (ushort)1024);
            Array.Fill(_high, (ushort)1024);
        }

        public int Decode(LzmaDecoder d, int posState)
        {
            if (d.DecodeBit(ref _choice) == 0) return (int)d.BitTree(_low[posState], 3);
            if (d.DecodeBit(ref _choice2) == 0) return 8 + (int)d.BitTree(_mid[posState], 3);
            return 16 + (int)d.BitTree(_high, 8);
        }
    }
}
