namespace GalForge.Engines.Classic;

public sealed class SoftPalPacArchiveWriter() : ArchiveWriterBase(
    "archive.softpal.pac", "SoftPal PAC", "SoftPal", ".pac")
{
    private const int HeaderSize = 0x804;
    private const int RecordSize = 40;
    private const uint ScriptXorKey = 0x084DF873u ^ 0xFF987DEEu;

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long tableSize = checked((long)RecordSize * entries.Count);
        session.CheckIndex(tableSize);

        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("PAC \0\0\0\0"u8);
        writer.Write(checked((uint)entries.Count));
        writer.Write(new byte[HeaderSize - 12]);

        long offset = checked(HeaderSize + tableSize);
        byte[] nameBuffer = new byte[32];
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, 32);
            Array.Clear(nameBuffer);
            name.CopyTo(nameBuffer, 0);
            writer.Write(nameBuffer);
            writer.Write(checked((uint)entry.Length)); // size precedes offset in SoftPal PAC
            writer.Write(checked((uint)offset));
            offset += entry.Length;
        }

        foreach (var entry in entries)
        {
            if (ShouldCheckScript(entry))
            {
                bool encrypt = false;
                long entryLength = entry.Length;
                await session.CopyAsync(entry, output, (chunk, position) =>
                {
                    Span<byte> span = chunk.Span;
                    if (position == 0 && !span.IsEmpty)
                        encrypt = span[0] == (byte)'$';
                    if (!encrypt) return chunk;

                    int start = position < 16 ? (int)(16 - position) : 0;
                    for (int local = start; local + 4 <= span.Length; local += 4)
                    {
                        long fileOffset = position + local;
                        if (fileOffset + 4 > entryLength) break;
                        uint v = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(local, 4)) ^ ScriptXorKey;
                        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(local, 4), v);
                        int shift = (int)((4 + (fileOffset - 16) / 4) & 7);
                        span[local] = Wave2.RotR8(span[local], shift);
                    }
                    return chunk;
                }).ConfigureAwait(false);
            }
            else
            {
                await session.CopyAsync(entry, output).ConfigureAwait(false);
            }
        }

        writer.Write("EOF "u8);
    }

    private static bool ShouldCheckScript(ArchiveWriteEntry entry)
    {
        if (entry.Length <= 16) return false;
        string ext = Path.GetExtension(entry.RelativePath).ToLowerInvariant();
        return ext is not (".pgd" or ".bpic" or ".pic" or ".bmp" or ".png" or ".jpg" or ".jpeg" or ".tga"
            or ".ogg" or ".wav" or ".mp3" or ".bgm");
    }
}
