using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class Xp3ArchiveWriter() : ArchiveWriterBase("archive.xp3", "Kirikiri XP3", "Kirikiri", ".xp3", true)
{
    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["xp3_xor_key", "xp3_cxdec_scheme"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        IXp3Transform? transform = ResolveTransform(options, session);
        if (transform is Hxv4SchemeTransform)
            throw new ArchiveWriteException(DiagnosticCode.UnsupportedVariant,
                "XP3 HXV4 index-encrypted repack is not supported.");

        using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        writer.Write("XP3\r\n \n\x1a"u8);
        writer.Write(new byte[] { 0x8b, 0x67, 1 });
        writer.Write(23L);
        writer.Write(1);
        writer.Write((byte)0x80); // v2 empty continuation block
        writer.Write(0L);
        long pointer = output.Position;
        writer.Write(0L);

        bool hashAfterCrypt = transform is IXp3HashAfterCrypt { HashAfterCrypt: true };
        var records = new List<(long Offset, long Packed, bool Compressed, bool Protected, uint Adler)>(entries.Count);
        long indexSize = 0;
        foreach (var entry in entries)
        {
            if (!Xp3ArchiveFormat.TryValidateRelativePath(entry.RelativePath, out _))
                throw new InvalidDataException($"Invalid XP3 path (maximum 512 characters): {entry.RelativePath}");
            if (entry.Length >= uint.MaxValue)
                throw new OverflowException($"XP3 file too large: {entry.RelativePath}");
            indexSize += 102 + Wide.GetByteCount(entry.RelativePath);
            session.CheckIndex(indexSize);
            if (indexSize > session.Limits.MaxMemoryCacheBytes)
                throw new OverflowException("XP3 index exceeds the reader's memory budget.");

            long offset = output.Position;
            bool isPlaintext = transform is null ||
                               transform is Xp3CryptoScheme.NoCryptTransform ||
                               (transform is IXp3NamedTransform named && named.IsPlaintextEntry(entry.RelativePath));
            // The reader holds both the packed segment and the decoded file in memory.
            bool compress = options.Compress && entry.Length > 0 &&
                2 * entry.Length + entry.Length / 1000 + 64 <= session.Limits.MaxMemoryCacheBytes;
            uint adlerValue;
            if (isPlaintext)
            {
                var adler = new Adler32();
                if (compress)
                {
                    await using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
                    await session.CopyAsync(entry, zlib, adler.Update);
                }
                else
                {
                    await session.CopyAsync(entry, output, adler.Update);
                }
                adlerValue = adler.Value;
            }
            else
            {
                byte[] data = await session.ReadAllBytesAsync(entry, session.Limits.MaxMemoryCacheBytes);
                if (hashAfterCrypt)
                {
                    ApplyEncrypt(transform!, data, 0u, entry.RelativePath);
                    adlerValue = Adler(data);
                }
                else
                {
                    adlerValue = Adler(data);
                    ApplyEncrypt(transform!, data, adlerValue, entry.RelativePath);
                }

                if (compress)
                {
                    await using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
                    await zlib.WriteAsync(data, session.Token);
                }
                else
                {
                    await output.WriteAsync(data, session.Token);
                }
            }
            records.Add((offset, output.Position - offset, compress, !isPlaintext, adlerValue));
        }

        long indexOffset = output.Position;
        output.Position = pointer;
        writer.Write(indexOffset);
        output.Position = indexOffset;
        writer.Write((byte)0);
        writer.Write(indexSize);
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var record = records[i];
            byte[] name = Wide.GetBytes(entry.RelativePath);
            writer.Write("File"u8);
            writer.Write(90L + name.Length);
            writer.Write("info"u8);
            writer.Write(22L + name.Length);
            writer.Write(record.Protected ? unchecked((int)0x80000000) : 0);
            writer.Write(entry.Length);
            writer.Write(record.Packed);
            writer.Write((ushort)entry.RelativePath.Length);
            writer.Write(name);
            writer.Write("segm"u8);
            writer.Write(28L);
            writer.Write(record.Compressed ? 1 : 0);
            writer.Write(record.Offset);
            writer.Write(entry.Length);
            writer.Write(record.Packed);
            writer.Write("adlr"u8);
            writer.Write(4L);
            writer.Write(record.Adler);
        }
    }

    private static IXp3Transform? ResolveTransform(ArchiveWriteOptions options, WriteSession session)
    {
        string? xor = session.TryGetKey("xp3_xor_key", options);
        string? json = session.TryGetKey("xp3_cxdec_scheme", options);
        if (xor is null && json is null) return null;
        try
        {
            return Xp3ArchiveFormat.ResolveKeyTransform(xor, json, session.Limits);
        }
        catch (FormatFailure ex)
        {
            throw new ArchiveWriteException(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException
                                       or InvalidDataException or JsonException or KeyNotFoundException)
        {
            throw new InvalidDataException($"Invalid XP3 encryption key or scheme: {ex.Message}", ex);
        }
    }

    private static void ApplyEncrypt(IXp3Transform transform, Span<byte> data, uint checksum, string name)
    {
        if (data.IsEmpty) return;
        if (transform is IXp3EncryptTransform encryptTransform)
            encryptTransform.ApplyEncrypt(data, checksum);
        else if (transform is IXp3FileAwareTransform fileAware)
            fileAware.ApplyFile(data, checksum, name);
        else
            transform.Apply(data, checksum);
    }

    private sealed class Adler32
    {
        private uint _a = 1, _b;
        public uint Value => (_b << 16) | _a;

        public ReadOnlyMemory<byte> Update(Memory<byte> buffer, long offset)
        {
            ReadOnlySpan<byte> remaining = buffer.Span;
            while (!remaining.IsEmpty)
            {
                int count = Math.Min(5552, remaining.Length); // largest safe block for uint sums
                foreach (byte b in remaining[..count])
                {
                    _a += b;
                    _b += _a;
                }
                _a %= 65521;
                _b %= 65521;
                remaining = remaining[count..];
            }
            return buffer;
        }
    }
}
