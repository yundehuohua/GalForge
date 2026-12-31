// Format references (MIT): GARbro-Mod ArcFormats/Gss/ArcARC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class GssLsdArchive()
    : ClassicFormat("archive.gss.lsd", "GSS LSD", "GSS", ".bin", ".arc"), IArchiveFormat
{
    private static ReadOnlySpan<uint> Table8107F750 =>
    [
        0x00, 0x00, 0x01, 0x03, 0x07, 0x0F, 0x1F, 0x3F,
        0x7F, 0xFF, 0x01FF, 0x03FF, 0x07FF, 0x0FFF, 0x1FFF, 0x3FFF,
        0x7FFF, 0xFFFF, 0x01FFFF, 0x03FFFF, 0x0FFFFF, 0x00, 0x00, 0x01
    ];

    private static ReadOnlySpan<uint> Table8107F7A4 =>
    [
        0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06,
        0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E,
        0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40,
        0x80, 0x0100, 0x0200, 0x0400, 0x0800, 0x1000, 0x2000, 0x4000
    ];

    private static ReadOnlySpan<uint> Table8107F828 =>
    [
        0x00, 0x00, 0x01, 0x00, 0x03, 0x00, 0x07, 0x00,
        0x0F, 0x00, 0x1F, 0x00, 0x3F, 0x00, 0x7F, 0x00,
        0xFF, 0x00, 0x01FF, 0x00, 0x03FF, 0x00, 0x07FF, 0x00,
        0x0FFF, 0x00, 0x1FFF, 0x00, 0x3FFF, 0x00, 0x7FFF, 0x00,
        0xFFFF, 0x00, 0x01FFFF, 0x00, 0x03FFFF, 0x00, 0x07FFFF, 0x00,
        0x0FFFFF, 0x00, 0x1FFFFF, 0x00, 0x3FFFFF, 0x00, 0x7FFFFF, 0x00,
        0xFFFFFF, 0x00
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "LSDARC V.100"u8)) return false;
            int count = s.ReadInt32LE(0x0C);
            return count > 0 && count <= l.MaxEntryCount;
        }
        if (ext.Equals(".arc", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Length < 12 || l.MaxProbeBytes < 12 || !Magic(s, "LSD\x1A"u8)) return false;
            byte enc = s.ReadUInt8(4);
            byte pack = s.ReadUInt8(5);
            return enc is (byte)'N' or (byte)'B' or (byte)'W' or (byte)'S' &&
                   pack is (byte)'D' or (byte)'R' or (byte)'H' or (byte)'W' or (byte)'N' or 0;
        }
        return false;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid GSS LSD header.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "GSS LSD requires companion .BIN/.ARC file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedBin = Path.GetExtension(baseName).Equals(".bin", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseName, openedBin ? ".arc" : ".BIN");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion '{compName}' for GSS LSD.");

            IBinarySource binSrc = openedBin ? source : companion;
            IBinarySource arcSrc = openedBin ? companion : source;

            Require(binSrc.Length >= 16 && Magic(binSrc, "LSDARC V.100"u8), "Invalid GSS LSD index signature.");
            int count = Size(binSrc.ReadInt32LE(0x0C), context.Limits.MaxEntryCount);
            Require(count > 0, "Empty GSS LSD index.");
            int binLen = Size(binSrc.Length, context.Limits.MaxIndexBytes);
            byte[] index = Bytes(binSrc, 0, binLen, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            int pos = 0x10;
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                Require(pos + 17 <= index.Length, "Truncated GSS LSD index record.");
                bool isPacked = I32(index, pos) != 0;
                uint offset = U32(index, pos + 4);
                uint unpacked = U32(index, pos + 8);
                uint size = U32(index, pos + 12);
                pos += 16;
                int nul = Array.IndexOf(index, (byte)0, pos);
                Require(nul > pos, "Invalid GSS LSD entry name.");
                string entryName = Sjis.GetString(index, pos, nul - pos);
                pos = nul + 1;
                Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid GSS LSD entry name.");
                Bounds(offset, size, arcSrc.Length);

                if (isPacked && size >= 12 && Magic(arcSrc, "LSD\x1A"u8, offset))
                {
                    long capOffset = offset;
                    long capSize = size;
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, capOffset, capSize, unpacked, ctx =>
                        DecodeEntry(arcSrc, capOffset, capSize, ctx)));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
                }
            }

            IBinarySource? sessionCompanion = companion;
            companion = null;
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, sessionCompanion));
        }
        catch (OperationCanceledException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static byte[] DecodeEntry(IBinarySource arcSrc, long offset, long size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] header = Bytes(arcSrc, offset, 12, 12);
        char encMethod = (char)header[4];
        char packMethod = (char)header[5];
        int unpackedSize = Size(U32(header, 6), max);
        byte[] packedRaw = Bytes(arcSrc, offset + 12, size - 12, max, ctx.CancellationToken);
        byte[] output = new byte[unpackedSize];
        int len;
        switch (packMethod)
        {
            case 'D':
                len = UnpackD(packedRaw, output, ctx.CancellationToken);
                break;
            case 'R':
                len = UnpackR(packedRaw, output, ctx.CancellationToken);
                break;
            case 'H':
                len = UnpackH(packedRaw, output, ctx.CancellationToken);
                break;
            case 'W':
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "GSS LSD 'W' compression is not supported.");
            default:
                len = Math.Min(packedRaw.Length, output.Length);
                Buffer.BlockCopy(packedRaw, 0, output, 0, len);
                break;
        }
        len = Math.Min(len, output.Length);
        ApplyDelta(output, len, encMethod, ctx.CancellationToken);
        return output;
    }

    private static void ApplyDelta(byte[] data, int len, char encMethod, CancellationToken ct)
    {
        switch (encMethod)
        {
            case 'N':
                break;
            case 'B':
                for (int i = 0; i < len; i++)
                {
                    if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                    byte d = data[i];
                    data[i] = i == 0 ? unchecked((byte)-d) : unchecked((byte)(data[i - 1] - d));
                }
                break;
            case 'W':
                for (int i = 0; i + 1 < len; i += 2)
                {
                    if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                    int d = data[i] | (data[i + 1] << 8);
                    int v = i == 0 ? -d : (data[i - 2] | (data[i - 1] << 8)) - d;
                    data[i] = unchecked((byte)v);
                    data[i + 1] = unchecked((byte)(v >> 8));
                }
                break;
            case 'S':
                for (int i = 0; i + 1 < len; i += 2)
                {
                    if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                    int d = data[i + 1] | (data[i] << 8);
                    int v = i == 0 ? -d : (data[i - 1] | (data[i - 2] << 8)) - d;
                    data[i] = unchecked((byte)(v >> 8));
                    data[i + 1] = unchecked((byte)v);
                }
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GSS LSD delta mode '{encMethod}'.");
        }
    }

    private static int UnpackD(byte[] rawInput, byte[] output, CancellationToken ct)
    {
        byte[] input = new byte[rawInput.Length + 8];
        Buffer.BlockCopy(rawInput, 0, input, 0, rawInput.Length);

        int countWords = output.Length >> 1;
        if (countWords == 0) return 0;

        int bitPos = 0;
        int dst = 0;
        for (int i = 0; i < countWords; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            int s0 = bitPos & 0x1F;
            int w0 = (bitPos >> 3) & ~3;
            int v8;
            if (s0 < 28)
            {
                v8 = I32(input, w0);
            }
            else
            {
                v8 = I32(input, w0 + 1);
                s0 -= 8;
            }
            int v23 = v8 >> s0;
            bitPos += 5;

            int s1 = bitPos & 0x1F;
            int w1 = (bitPos >> 3) & ~3;
            int idx = v23 & 0x0F;
            int v12;
            int shift;
            if (s1 >= 24) { v12 = I32(input, w1 + 3); shift = s1 - 24; }
            else if (s1 >= 16) { v12 = I32(input, w1 + 2); shift = s1 - 16; }
            else if (s1 >= 8) { v12 = I32(input, w1 + 1); shift = s1 - 8; }
            else { v12 = I32(input, w1); shift = s1; }

            uint val = (Table8107F750[idx] & (uint)(v12 >> shift)) + Table8107F7A4[0x10 + idx];
            if ((v23 & 0x10) != 0)
                val = (val & 0xFFFF0000u) | (~val & 0xFFFFu);
            output[dst++] = unchecked((byte)val);
            output[dst++] = unchecked((byte)(val >> 8));
            bitPos += (int)Table8107F7A4[idx];
        }
        return dst;
    }

    private static int UnpackR(byte[] input, byte[] output, CancellationToken ct)
    {
        int src = 0, dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            int count;
            if ((ctl & 0xC0) == 0xC0)
            {
                count = ctl & 0x0F;
                ctl &= 0xF0;
            }
            else
            {
                count = ctl & 0x3F;
                ctl &= 0xC0;
            }
            switch (ctl)
            {
                case 0xF0:
                    return 0;
                case 0x40:
                    Require(src + count <= input.Length && dst + count <= output.Length, "GSS RLE literal overflow.");
                    Buffer.BlockCopy(input, src, output, dst, count);
                    src += count;
                    dst += count;
                    break;
                case 0xD0:
                    Require(src < input.Length, "Truncated GSS RLE long literal.");
                    count = (count << 8) | input[src++];
                    Require(src + count <= input.Length && dst + count <= output.Length, "GSS RLE long literal overflow.");
                    Buffer.BlockCopy(input, src, output, dst, count);
                    src += count;
                    dst += count;
                    break;
                case 0x80:
                {
                    Require(src < input.Length && dst + count <= output.Length, "GSS RLE fill overflow.");
                    byte v = input[src++];
                    output.AsSpan(dst, count).Fill(v);
                    dst += count;
                    break;
                }
                case 0xE0:
                {
                    Require(src + 2 <= input.Length, "Truncated GSS RLE long fill.");
                    count = (count << 8) | input[src++];
                    byte v = input[src++];
                    Require(dst + count <= output.Length, "GSS RLE long fill overflow.");
                    output.AsSpan(dst, count).Fill(v);
                    dst += count;
                    break;
                }
                case 0x00:
                    Require(dst + count <= output.Length, "GSS RLE skip overflow.");
                    dst += count;
                    break;
                case 0xC0:
                    Require(src < input.Length, "Truncated GSS RLE long skip.");
                    count = (count << 8) | input[src++];
                    Require(dst + count <= output.Length, "GSS RLE long skip overflow.");
                    dst += count;
                    break;
                default:
                    throw new InvalidDataException($"Unknown GSS RLE opcode 0x{ctl:X2}.");
            }
        }
        return dst;
    }

    private static int UnpackH(byte[] rawInput, byte[] output, CancellationToken ct)
    {
        Require(rawInput.Length >= 2, "Truncated GSS Huffman header.");
        byte[] input = new byte[rawInput.Length + 8];
        Buffer.BlockCopy(rawInput, 0, input, 0, rawInput.Length);

        byte firstBits = input[0];
        Require(firstBits is > 0 and <= 24, "Invalid GSS Huffman min code length.");

        // Short codes (1..12 bits) indexed directly by low bits; long codes (13..23 bits) bucketed by length.
        byte[] shortSym = new byte[4096];
        byte[] shortLen = new byte[4096];
        var longCodes = new List<(uint Code, byte Sym)>[25];
        for (int i = 13; i <= 24; i++) longCodes[i] = [];

        int cur = 2;
        for (int sym = 0; sym < 256; sym++)
        {
            Require(cur < rawInput.Length, "Truncated GSS Huffman table.");
            byte len = input[cur++];
            if (len == 0) continue;
            Require(len <= 23, "Invalid GSS Huffman code length.");
            if (len < 8)
            {
                Require(cur < rawInput.Length, "Truncated GSS Huffman 1-byte code.");
                uint code = input[cur++];
                shortSym[code] = (byte)sym;
                shortLen[code] = len;
            }
            else if (len < 13)
            {
                Require(cur + 2 <= rawInput.Length, "Truncated GSS Huffman 2-byte code.");
                uint code = (uint)U16(input, cur);
                cur += 2;
                shortSym[code] = (byte)sym;
                shortLen[code] = len;
            }
            else if (len < 16)
            {
                Require(cur + 2 <= rawInput.Length, "Truncated GSS Huffman 2-byte long code.");
                uint code = (uint)U16(input, cur);
                cur += 2;
                longCodes[len].Add((code, (byte)sym));
            }
            else
            {
                Require(cur + 3 <= rawInput.Length, "Truncated GSS Huffman 3-byte long code.");
                uint code = (uint)(input[cur] | (input[cur + 1] << 8) | (input[cur + 2] << 16));
                cur += 3;
                longCodes[len].Add((code, (byte)sym));
            }
        }

        int bitBase = cur;
        int bitOffset = 0;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            int bytePos = bitBase + ((bitOffset & 0x1F) >> 3) + ((bitOffset >> 3) & ~3);
            Require(bytePos >= 0 && bytePos + 4 <= input.Length, "Truncated GSS Huffman bitstream.");
            uint raw = U32(input, bytePos);
            int shift = (bitOffset & 0x1F) - (bitOffset & 0x18);
            uint window = raw >> shift;

            byte matchedSym = 0;
            int matchedLen = 0;
            for (int len = firstBits; len < 13; len++)
            {
                uint key = window & Table8107F828[len * 2];
                if (shortLen[key] == len)
                {
                    matchedSym = shortSym[key];
                    matchedLen = len;
                    break;
                }
            }
            if (matchedLen == 0)
            {
                int startLen = Math.Max((int)firstBits, 13);
                for (int len = startLen; len < 24 && matchedLen == 0; len++)
                {
                    uint key = window & Table8107F828[len * 2];
                    foreach (var (code, sym) in longCodes[len])
                    {
                        if (code == key)
                        {
                            matchedSym = sym;
                            matchedLen = len;
                            break;
                        }
                    }
                }
            }
            Require(matchedLen > 0, "Invalid GSS Huffman code in stream.");
            output[dst++] = matchedSym;
            bitOffset += matchedLen;
        }
        return dst;
    }
}
