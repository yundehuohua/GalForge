using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

public sealed class ZipArchiveWriter() : ArchiveWriterBase("archive.zip", "ZIP", "ZIP", ".zip", true)
{
    private static readonly uint[] CrcTable = Wave2.MakeCrc32Table();

    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["zip_password"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        string? password = session.TryGetKey("zip_password", options);
        if (password is null)
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Utf8);
            var level = options.Compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
            long directoryBytes = 0;
            foreach (var entry in entries)
            {
                directoryBytes += 46 + Utf8.GetByteCount(entry.RelativePath);
                session.CheckIndex(directoryBytes);
                var item = zip.CreateEntry(entry.RelativePath, level);
                item.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                await using var stream = item.Open();
                await session.CopyAsync(entry, stream);
            }
            return;
        }

        if (entries.Count >= ushort.MaxValue)
            throw new OverflowException("Encrypted ZIP32 supports at most 65,534 entries.");

        byte[] passwordBytes = Utf8.GetBytes(password);
        const ushort flags = 0x0801; // UTF-8 filename + traditional PKZIP encryption
        ushort method = (ushort)(options.Compress ? 8 : 0);
        const ushort modTime = 0;
        const ushort modDate = 0x0021; // 1980-01-01

        using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        var records = new List<(byte[] Name, uint Crc, uint CompressedSize, uint UncompressedSize, uint LocalOffset)>(entries.Count);
        long cdBytes = 0;
        byte[] encHeader = new byte[12];
        byte[] crcBuffer = new byte[64 * 1024];

        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            if (entry.Length >= uint.MaxValue)
                throw new OverflowException($"Encrypted ZIP32 entry too large: {entry.RelativePath}");
            byte[] nameBytes = Utf8.GetBytes(entry.RelativePath);
            if (nameBytes.Length > ushort.MaxValue)
                throw new InvalidDataException($"ZIP entry path exceeds 65,535 UTF-8 bytes: {entry.RelativePath}");
            cdBytes += 46 + nameBytes.Length;
            session.CheckIndex(cdBytes);

            uint crc = await ComputeCrc32Async(entry, crcBuffer, session.Token).ConfigureAwait(false);
            long localHeaderOffset = output.Position;
            if (localHeaderOffset >= uint.MaxValue)
                throw new OverflowException("Encrypted ZIP32 archive exceeds 4 GiB.");

            writer.Write(0x04034b50u);
            writer.Write((ushort)20);
            writer.Write(flags);
            writer.Write(method);
            writer.Write(modTime);
            writer.Write(modDate);
            writer.Write(crc);
            writer.Write(0u); // compressed size placeholder
            writer.Write((uint)entry.Length);
            writer.Write((ushort)nameBytes.Length);
            writer.Write((ushort)0);
            writer.Write(nameBytes);

            long dataStart = output.Position;
            uint k0 = 0x12345678u, k1 = 0x23456789u, k2 = 0x34567890u;
            foreach (byte b in passwordBytes)
                UpdateKeys(b, ref k0, ref k1, ref k2);

            RandomNumberGenerator.Fill(encHeader.AsSpan(0, 11));
            encHeader[11] = (byte)(crc >> 24);
            for (int i = 0; i < encHeader.Length; i++)
                encHeader[i] = EncryptByte(encHeader[i], ref k0, ref k1, ref k2);
            output.Write(encHeader);

            using (var crypto = new ZipCryptoWriteStream(output, k0, k1, k2))
            {
                if (method == 8)
                {
                    await using var deflate = new DeflateStream(crypto, CompressionLevel.Optimal, leaveOpen: true);
                    await session.CopyAsync(entry, deflate).ConfigureAwait(false);
                }
                else
                {
                    await session.CopyAsync(entry, crypto).ConfigureAwait(false);
                }
            }

            long dataEnd = output.Position;
            long compressedSize = dataEnd - dataStart;
            if (compressedSize >= uint.MaxValue)
                throw new OverflowException($"Encrypted ZIP32 compressed entry exceeds 4 GiB: {entry.RelativePath}");

            output.Position = localHeaderOffset + 18;
            writer.Write((uint)compressedSize);
            output.Position = dataEnd;
            records.Add((nameBytes, crc, (uint)compressedSize, (uint)entry.Length, (uint)localHeaderOffset));
        }

        long cdStart = output.Position;
        if (cdStart >= uint.MaxValue)
            throw new OverflowException("Encrypted ZIP32 archive exceeds 4 GiB.");

        foreach (var record in records)
        {
            session.Token.ThrowIfCancellationRequested();
            writer.Write(0x02014b50u);
            writer.Write((ushort)20); // version made by
            writer.Write((ushort)20); // version needed
            writer.Write(flags);
            writer.Write(method);
            writer.Write(modTime);
            writer.Write(modDate);
            writer.Write(record.Crc);
            writer.Write(record.CompressedSize);
            writer.Write(record.UncompressedSize);
            writer.Write((ushort)record.Name.Length);
            writer.Write((ushort)0); // extra length
            writer.Write((ushort)0); // comment length
            writer.Write((ushort)0); // disk start
            writer.Write((ushort)0); // internal attributes
            writer.Write(0u);        // external attributes
            writer.Write(record.LocalOffset);
            writer.Write(record.Name);
        }

        long cdSize = output.Position - cdStart;
        if (cdSize >= uint.MaxValue)
            throw new OverflowException("Encrypted ZIP32 central directory exceeds 4 GiB.");

        writer.Write(0x06054b50u);
        writer.Write((ushort)0); // disk number
        writer.Write((ushort)0); // cd start disk
        writer.Write((ushort)records.Count);
        writer.Write((ushort)records.Count);
        writer.Write((uint)cdSize);
        writer.Write((uint)cdStart);
        writer.Write((ushort)0); // comment length
    }

    private static async ValueTask<uint> ComputeCrc32Async(ArchiveWriteEntry entry, byte[] buffer, CancellationToken token)
    {
        var validated = SafePathValidator.ValidateRootPath(entry.SourcePath);
        if (!validated.IsSuccess) throw new IOException(validated.Error!.Message);
        await using var input = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != entry.Length)
            throw new IOException($"Source size changed: {entry.RelativePath}");

        uint crc = 0xFFFFFFFFu;
        long offset = 0;
        while (offset < entry.Length)
        {
            token.ThrowIfCancellationRequested();
            int chunk = (int)Math.Min(buffer.Length, entry.Length - offset);
            await input.ReadExactlyAsync(buffer.AsMemory(0, chunk), token).ConfigureAwait(false);
            for (int i = 0; i < chunk; i++)
                crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xFF];
            offset += chunk;
        }
        if (input.Length != entry.Length)
            throw new IOException($"Source size changed: {entry.RelativePath}");
        return ~crc;
    }

    private static void UpdateKeys(byte value, ref uint k0, ref uint k1, ref uint k2)
    {
        k0 = (k0 >> 8) ^ CrcTable[(k0 ^ value) & 0xFF];
        k1 = unchecked((k1 + (k0 & 0xFF)) * 134775813u + 1u);
        k2 = (k2 >> 8) ^ CrcTable[(k2 ^ (k1 >> 24)) & 0xFF];
    }

    private static byte EncryptByte(byte plain, ref uint k0, ref uint k1, ref uint k2)
    {
        uint temp = (k2 | 2u) & 0xFFFFu;
        byte cipher = (byte)(plain ^ ((temp * (temp ^ 1u)) >> 8));
        UpdateKeys(plain, ref k0, ref k1, ref k2);
        return cipher;
    }

    private sealed class ZipCryptoWriteStream(Stream inner, uint k0, uint k1, uint k2) : Stream
    {
        private uint _k0 = k0;
        private uint _k1 = k1;
        private uint _k2 = k2;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty) return;
            byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                for (int i = 0; i < buffer.Length; i++)
                    rented[i] = EncryptByte(buffer[i], ref _k0, ref _k1, ref _k2);
                inner.Write(rented, 0, buffer.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return;
            byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                ReadOnlySpan<byte> src = buffer.Span;
                for (int i = 0; i < src.Length; i++)
                    rented[i] = EncryptByte(src[i], ref _k0, ref _k1, ref _k2);
                await inner.WriteAsync(rented.AsMemory(0, src.Length), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
