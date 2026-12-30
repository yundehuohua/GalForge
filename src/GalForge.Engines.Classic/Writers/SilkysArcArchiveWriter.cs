namespace GalForge.Engines.Classic;

public sealed class SilkysArcArchiveWriter() : ArchiveWriterBase(
    "archive.silkys.arc", "Silky's ARC", "Silky's", ".arc", true)
{
    private const int RingSize = 0x1000;
    private const int RingMask = RingSize - 1;
    private const int RingInitPos = 0x0FEE;
    private const int HashSize = 1 << 15;
    private const int HashMask = HashSize - 1;
    private const int MaxChain = 64;
    private static readonly char[] InvalidNameChars = [':', '*', '?', '"', '<', '>', '|'];

    public override IReadOnlyList<string> SupportedExtensions { get; } = [".arc", ".chs"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        var encodedNames = new byte[entries.Count][];
        long indexSize = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            string path = entries[i].RelativePath;
            foreach (char ch in path)
            {
                if (char.IsControl(ch) || InvalidNameChars.Contains(ch))
                    throw new InvalidDataException($"Invalid character in Silky's path: {path}");
            }
            byte[] plain = LegacyArchivePath.Encode(path, 255);
            if (plain.Length == 0)
                throw new InvalidDataException("Silky's entry path cannot be empty.");
            byte[] obfuscated = new byte[plain.Length];
            for (int j = 0; j < plain.Length; j++)
                obfuscated[j] = unchecked((byte)(plain[j] - (plain.Length - j)));
            encodedNames[i] = obfuscated;
            indexSize = checked(indexSize + 1 + obfuscated.Length + 12);
            session.CheckIndex(indexSize);
        }

        long dataStart = checked(4L + indexSize);
        output.SetLength(dataStart);
        output.Position = dataStart;

        var records = new (uint Packed, uint Unpacked, uint Offset)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            long offset = output.Position;
            if (offset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"Silky's entry exceeds 32-bit range: {entry.RelativePath}");

            bool tryCompress = options.Compress && entry.Length > 0 &&
                2 * entry.Length + 64 <= session.Limits.MaxMemoryCacheBytes;
            if (tryCompress)
            {
                byte[] raw = await session.ReadAllBytesAsync(entry, session.Limits.MaxMemoryCacheBytes).ConfigureAwait(false);
                byte[] compressed = CompressLzss(raw, session.Token);
                if (compressed.Length < raw.Length)
                {
                    await output.WriteAsync(compressed, session.Token).ConfigureAwait(false);
                    records[i] = ((uint)compressed.Length, (uint)raw.Length, (uint)offset);
                }
                else
                {
                    await output.WriteAsync(raw, session.Token).ConfigureAwait(false);
                    records[i] = ((uint)raw.Length, (uint)raw.Length, (uint)offset);
                }
            }
            else
            {
                await session.CopyAsync(entry, output).ConfigureAwait(false);
                records[i] = ((uint)entry.Length, (uint)entry.Length, (uint)offset);
            }
        }

        long end = output.Position;
        output.Position = 0;
        Span<byte> intBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(intBuf, checked((uint)indexSize));
        output.Write(intBuf);
        for (int i = 0; i < entries.Count; i++)
        {
            byte[] name = encodedNames[i];
            output.WriteByte((byte)name.Length);
            output.Write(name);
            BinaryPrimitives.WriteUInt32BigEndian(intBuf, records[i].Packed);
            output.Write(intBuf);
            BinaryPrimitives.WriteUInt32BigEndian(intBuf, records[i].Unpacked);
            output.Write(intBuf);
            BinaryPrimitives.WriteUInt32BigEndian(intBuf, records[i].Offset);
            output.Write(intBuf);
        }
        output.Position = end;
    }

    private static byte[] CompressLzss(ReadOnlySpan<byte> input, CancellationToken token)
    {
        if (input.IsEmpty) return [];
        int[] head = new int[HashSize];
        Array.Fill(head, -1);
        int[] prev = new int[input.Length];
        Array.Fill(prev, -1);

        using var output = new MemoryStream(input.Length);
        Span<byte> group = stackalloc byte[16];
        int pos = 0;
        while (pos < input.Length)
        {
            if ((pos & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
            byte flags = 0;
            int groupLen = 0;
            for (int bit = 0; bit < 8 && pos < input.Length; bit++)
            {
                int bestLen = 0;
                int bestMatchInputPos = 0;
                int maxLen = Math.Min(18, input.Length - pos);
                if (maxLen >= 3)
                {
                    int hash = Hash3(input, pos);
                    int candidate = head[hash];
                    int steps = 0;
                    while (candidate >= 0 && pos - candidate < RingSize && steps < MaxChain)
                    {
                        int len = 0;
                        while (len < maxLen && input[candidate + len] == input[pos + len])
                            len++;
                        if (len >= 3 && len > bestLen)
                        {
                            bestLen = len;
                            bestMatchInputPos = candidate;
                            if (len == maxLen) break;
                        }
                        candidate = prev[candidate];
                        steps++;
                    }
                }

                if (bestLen >= 3)
                {
                    int backOffset = (RingInitPos + bestMatchInputPos) & RingMask;
                    group[groupLen++] = (byte)(backOffset & 0xFF);
                    group[groupLen++] = (byte)(((backOffset >> 4) & 0xF0) | ((bestLen - 3) & 0x0F));
                    for (int k = 0; k < bestLen; k++)
                        InsertHash(input, pos + k, head, prev);
                    pos += bestLen;
                }
                else
                {
                    flags |= (byte)(1 << bit);
                    group[groupLen++] = input[pos];
                    InsertHash(input, pos, head, prev);
                    pos++;
                }
            }

            output.WriteByte(flags);
            output.Write(group[..groupLen]);
        }

        return output.ToArray();
    }

    private static int Hash3(ReadOnlySpan<byte> data, int pos) =>
        ((data[pos] << 10) ^ (data[pos + 1] << 5) ^ data[pos + 2]) & HashMask;

    private static void InsertHash(ReadOnlySpan<byte> data, int pos, int[] head, int[] prev)
    {
        if (pos + 2 >= data.Length) return;
        int hash = Hash3(data, pos);
        prev[pos] = head[hash];
        head[hash] = pos;
    }
}
