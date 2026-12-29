using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class ZipArchiveWriter() : ArchiveWriterBase("archive.zip", "ZIP", "ZIP", ".zip", true)
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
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
    }
}
