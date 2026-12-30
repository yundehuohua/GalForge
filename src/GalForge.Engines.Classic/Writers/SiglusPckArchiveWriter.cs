using System.Globalization;

namespace GalForge.Engines.Classic;

public sealed class SiglusPckArchiveWriter() : ArchiveWriterBase(
    "archive.siglus.pck", "Siglus Scene PCK / OVK", "SiglusEngine", ".pck", true, "pck", "ovk")
{
    private const int HeaderSize = 92;
    private const int HashSize = 1 << 15;
    private const int HashMask = HashSize - 1;
    private const int MaxDistance = 4095;
    private const int MaxMatchLength = 17;
    private const int MaxChain = 64;

    public override IReadOnlyList<string> SupportedExtensions { get; } = [".pck", ".ovk"];
    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["siglus_key"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool isOvk = string.Equals(options.Variant, "ovk", StringComparison.OrdinalIgnoreCase) ||
                     (string.IsNullOrWhiteSpace(options.Variant) &&
                      Destination(output, options).EndsWith(".ovk", StringComparison.OrdinalIgnoreCase));
        if (isOvk)
            await WriteOvkAsync(entries, output, session).ConfigureAwait(false);
        else
            await WritePckAsync(entries, output, options, session).ConfigureAwait(false);
    }

    private static async ValueTask WriteOvkAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, WriteSession session)
    {
        long tableSize = checked(16L * entries.Count);
        session.CheckIndex(tableSize);

        var usedIds = new HashSet<uint>();
        var voiceIds = new uint[entries.Count];
        uint nextId = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            string stem = Path.GetFileNameWithoutExtension(entries[i].RelativePath);
            if (uint.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed) &&
                usedIds.Add(parsed))
            {
                voiceIds[i] = parsed;
            }
            else
            {
                while (!usedIds.Add(nextId)) nextId++;
                voiceIds[i] = nextId++;
            }
        }

        using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        writer.Write(checked((uint)entries.Count));

        long offset = checked(4L + tableSize);
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (offset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"Siglus OVK entry exceeds 32-bit range: {entry.RelativePath}");
            writer.Write((uint)entry.Length);
            writer.Write((uint)offset);
            writer.Write(voiceIds[i]);
            writer.Write(0u);
            offset += entry.Length;
        }

        foreach (var entry in entries)
            await session.CopyAsync(entry, output).ConfigureAwait(false);
    }

    private static async ValueTask WritePckAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        string? siglusKeyHex = session.TryGetKey("siglus_key", options);
        byte[]? exeKey = null;
        if (siglusKeyHex is not null)
        {
            if (!SiglusSceneKeyValidator.TryParseKeyHex(siglusKeyHex, out byte[] parsedKey))
                throw new InvalidDataException("Siglus PCK key must be 32 hexadecimal characters (16 bytes).");
            exeKey = parsedKey;
        }

        var encodedNames = new byte[entries.Count][];
        var nameCharOffsets = new uint[entries.Count];
        var nameCharLengths = new uint[entries.Count];
        long nameByteTotal = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            string path = entries[i].RelativePath;
            if (path.EndsWith(".ss", StringComparison.OrdinalIgnoreCase))
                path = path[..^3];
            if (path.Length == 0)
                throw new InvalidDataException($"Invalid Siglus scene name: '{entries[i].RelativePath}'.");
            byte[] utf16 = Wide.GetBytes(path);
            if (utf16.Length > 65536)
                throw new InvalidDataException($"Siglus scene name exceeds 65,536 UTF-16 bytes: '{path}'.");
            nameCharOffsets[i] = checked((uint)(nameByteTotal / 2));
            nameCharLengths[i] = checked((uint)(utf16.Length / 2));
            encodedNames[i] = utf16;
            nameByteTotal = checked(nameByteTotal + utf16.Length);
        }

        long nameIndexOffset = HeaderSize;
        long namesOffset = checked(nameIndexOffset + 8L * entries.Count);
        long dataIndexOffset = checked(namesOffset + nameByteTotal);
        long dataOffset = checked(dataIndexOffset + 8L * entries.Count);
        session.CheckIndex(dataOffset);
        if (dataOffset > uint.MaxValue)
            throw new OverflowException("Siglus PCK index exceeds 32-bit range.");

        output.SetLength(dataOffset);
        output.Position = dataOffset;

        var dataRecords = new (uint RelOffset, uint Length)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            long relOffset = output.Position - dataOffset;
            if (relOffset > uint.MaxValue)
                throw new OverflowException($"Siglus PCK offset exceeds 32-bit range: {entry.RelativePath}");

            if (exeKey is not null)
            {
                if (entry.Length == 0)
                    throw new InvalidDataException($"Encrypted Siglus PCK cannot contain empty scene '{entry.RelativePath}'.");
                byte[] raw = await session.ReadAllBytesAsync(entry, session.Limits.MaxMemoryCacheBytes).ConfigureAwait(false);
                byte[] payload = EncodeLzss(raw, options.Compress, session.Token);
                SiglusCrypto.XorCycle(payload, SiglusCrypto.EasyTable);
                SiglusCrypto.XorCycle(payload, exeKey);
                await output.WriteAsync(payload, session.Token).ConfigureAwait(false);
                dataRecords[i] = ((uint)relOffset, checked((uint)payload.Length));
            }
            else
            {
                if (entry.Length > uint.MaxValue)
                    throw new OverflowException($"Siglus PCK entry exceeds 32-bit range: {entry.RelativePath}");
                await session.CopyAsync(entry, output).ConfigureAwait(false);
                dataRecords[i] = ((uint)relOffset, (uint)entry.Length);
            }
        }

        long end = output.Position;
        output.Position = 0;
        using var writer = new BinaryWriter(output, Wide, leaveOpen: true);
        uint count = checked((uint)entries.Count);
        byte[] header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52, 4), (uint)nameIndexOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60, 4), (uint)namesOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(64, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(68, 4), (uint)dataIndexOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(72, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76, 4), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84, 4), exeKey is not null ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88, 4), 0u);
        writer.Write(header);

        for (int i = 0; i < entries.Count; i++)
        {
            writer.Write(nameCharOffsets[i]);
            writer.Write(nameCharLengths[i]);
        }
        for (int i = 0; i < entries.Count; i++)
            writer.Write(encodedNames[i]);
        for (int i = 0; i < entries.Count; i++)
        {
            writer.Write(dataRecords[i].RelOffset);
            writer.Write(dataRecords[i].Length);
        }

        output.Position = end;
    }

    private static byte[] EncodeLzss(ReadOnlySpan<byte> input, bool compress, CancellationToken token)
    {
        using var output = new MemoryStream(checked(8 + input.Length + (input.Length + 7) / 8));
        Span<byte> header = stackalloc byte[8];
        output.Write(header); // placeholder for arcSize / orgSize

        if (!compress)
        {
            for (int pos = 0; pos < input.Length; pos += 8)
            {
                if ((pos & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
                int count = Math.Min(8, input.Length - pos);
                output.WriteByte((byte)((1 << count) - 1));
                output.Write(input.Slice(pos, count));
            }
        }
        else
        {
            int[] head = new int[HashSize];
            Array.Fill(head, -1);
            int[] prev = new int[input.Length];
            Array.Fill(prev, -1);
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
                    int bestDist = 0;
                    int maxLen = Math.Min(MaxMatchLength, input.Length - pos);
                    if (maxLen >= 3)
                    {
                        int hash = Hash3(input, pos);
                        int candidate = head[hash];
                        int steps = 0;
                        while (candidate >= 0 && pos - candidate <= MaxDistance && steps < MaxChain)
                        {
                            int len = 0;
                            while (len < maxLen && input[candidate + len] == input[pos + len])
                                len++;
                            if (len >= 3 && len > bestLen)
                            {
                                bestLen = len;
                                bestDist = pos - candidate;
                                if (len == maxLen) break;
                            }
                            candidate = prev[candidate];
                            steps++;
                        }
                    }

                    if (bestLen >= 3)
                    {
                        ushort tokenValue = (ushort)((bestDist << 4) | (bestLen - 2));
                        group[groupLen++] = (byte)(tokenValue & 0xFF);
                        group[groupLen++] = (byte)(tokenValue >> 8);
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
        }

        byte[] result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), checked((uint)result.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), checked((uint)input.Length));
        return result;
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
