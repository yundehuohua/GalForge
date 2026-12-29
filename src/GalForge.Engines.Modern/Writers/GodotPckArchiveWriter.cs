using System.Security.Cryptography;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Modern;

public sealed class GodotPckArchiveWriter() : ArchiveWriterBase(
    "archive.godot.pck", "Godot PCK v2", "Godot", ".pck")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long directorySize = 0;
        foreach (var entry in entries)
        {
            int length = Encoding.UTF8.GetByteCount(entry.RelativePath) + 6; // res://
            if (length > 4096) throw new InvalidDataException($"PCK path too long: {entry.RelativePath}");
            directorySize += 40 + Align(length, 4);
            session.CheckIndex(directorySize);
        }

        long fileBase = Align(100 + directorySize, 16);
        output.Position = fileBase;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var digests = new List<byte[]>(entries.Count);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        byte[] padding = new byte[16];
        foreach (var entry in entries)
        {
            await session.CopyAsync(entry, output, (chunk, _) =>
            {
                hash.AppendData(chunk.Span);
                return chunk;
            });
            digests.Add(hash.GetHashAndReset());
            writer.Write(padding, 0, (int)(Align(entry.Length, 16) - entry.Length));
        }
        long end = output.Position;
        output.Position = 0;
        writer.Write("GDPC"u8);
        writer.Write(2);
        writer.Write(4); // Godot 4.0.0
        writer.Write(0);
        writer.Write(0);
        writer.Write(0); // flags
        writer.Write(fileBase);
        writer.Write(new byte[64]);
        writer.Write(entries.Count);
        long offset = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            byte[] name = Encoding.UTF8.GetBytes("res://" + entry.RelativePath);
            int padded = (int)Align(name.Length, 4);
            writer.Write(padded);
            writer.Write(name);
            writer.Write(padding, 0, padded - name.Length);
            writer.Write(offset);
            writer.Write(entry.Length);
            writer.Write(digests[i]);
            writer.Write(0); // entry flags
            offset += Align(entry.Length, 16);
        }
        writer.Write(padding, 0, (int)(fileBase - output.Position));
        output.Position = end;
    }

    private static long Align(long length, int alignment) => checked(length + alignment - 1) & ~(alignment - 1L);
}
