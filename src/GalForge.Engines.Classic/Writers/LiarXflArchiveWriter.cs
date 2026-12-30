namespace GalForge.Engines.Classic;

public sealed class LiarXflArchiveWriter() : ArchiveWriterBase(
    "archive.liar.xfl", "Liar-soft XFL", "Liar-soft", ".xfl")
{
    private const int HeaderSize = 12;
    private const int RecordSize = 40;
    private const int MaxNestingDepth = 8;
    private const int MaxDirectories = 4096;

    private sealed class DirNode(string name)
    {
        public string Name { get; } = name;
        public byte[] EncodedName { get; set; } = [];
        public List<Node> Children { get; } = [];
        public Dictionary<string, DirNode> SubDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long TotalSize { get; set; }
    }

    private sealed class Node(string name, byte[] encodedName, ArchiveWriteEntry? file, DirNode? directory)
    {
        public string Name { get; } = name;
        public byte[] EncodedName { get; } = encodedName;
        public ArchiveWriteEntry? File { get; } = file;
        public DirNode? Directory { get; } = directory;
        public long Size => Directory?.TotalSize ?? File!.Length;
    }

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        var root = new DirNode(string.Empty);
        int directoryCount = 1;
        long totalIndexBytes = 0;

        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            string[] segments = entry.RelativePath.Split('/');
            if (segments.Length - 1 > MaxNestingDepth)
                throw new InvalidDataException($"XFL nesting depth exceeds maximum ({MaxNestingDepth}): {entry.RelativePath}");

            DirNode current = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                string rawSegment = segments[i];
                string dirRecordName = rawSegment.EndsWith(".xfl", StringComparison.OrdinalIgnoreCase)
                    ? rawSegment
                    : rawSegment + ".xfl";
                if (!current.SubDirs.TryGetValue(dirRecordName, out DirNode? next))
                {
                    if (!current.Names.Add(dirRecordName))
                        throw new InvalidDataException($"Duplicate XFL entry name '{dirRecordName}' in '{current.Name}'.");
                    if (++directoryCount > MaxDirectories)
                        throw new OverflowException($"XFL directory count exceeds maximum ({MaxDirectories}).");
                    byte[] dirEncoded = LegacyArchivePath.Encode(dirRecordName, 32);
                    next = new DirNode(dirRecordName) { EncodedName = dirEncoded };
                    current.SubDirs[dirRecordName] = next;
                    current.Children.Add(new Node(dirRecordName, dirEncoded, null, next));
                    totalIndexBytes = checked(totalIndexBytes + RecordSize);
                    session.CheckIndex(totalIndexBytes);
                }
                current = next;
            }

            string fileName = segments[^1];
            if (!current.Names.Add(fileName))
                throw new InvalidDataException($"Duplicate XFL entry name '{fileName}' in '{current.Name}'.");
            byte[] fileEncoded = LegacyArchivePath.Encode(fileName, 32);
            current.Children.Add(new Node(fileName, fileEncoded, entry, null));
            totalIndexBytes = checked(totalIndexBytes + RecordSize);
            session.CheckIndex(totalIndexBytes);
        }

        ComputeSizes(root);
        await WriteDirectoryAsync(root, output, session).ConfigureAwait(false);
    }

    private static long ComputeSizes(DirNode dir)
    {
        dir.Children.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        long dirSize = checked((long)dir.Children.Count * RecordSize);
        long payloadSize = 0;
        foreach (var child in dir.Children)
        {
            long childSize = child.Directory is not null ? ComputeSizes(child.Directory) : child.File!.Length;
            if (payloadSize > uint.MaxValue || childSize > uint.MaxValue)
                throw new OverflowException($"XFL entry exceeds 32-bit range: {child.Name}");
            payloadSize = checked(payloadSize + childSize);
        }
        dir.TotalSize = checked(HeaderSize + dirSize + payloadSize);
        if (dir.TotalSize > uint.MaxValue)
            throw new OverflowException($"XFL archive size exceeds 32-bit range.");
        return dir.TotalSize;
    }

    private static async ValueTask WriteDirectoryAsync(DirNode dir, Stream output, WriteSession session)
    {
        session.Token.ThrowIfCancellationRequested();
        uint dirSize = checked((uint)((long)dir.Children.Count * RecordSize));
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("LB\x01\0"u8);
        writer.Write(dirSize);
        writer.Write(checked((uint)dir.Children.Count));

        byte[] nameBuffer = new byte[32];
        long relOffset = 0;
        foreach (var child in dir.Children)
        {
            Array.Clear(nameBuffer);
            child.EncodedName.CopyTo(nameBuffer, 0);
            writer.Write(nameBuffer);
            writer.Write(checked((uint)relOffset));
            writer.Write(checked((uint)child.Size));
            relOffset += child.Size;
        }

        foreach (var child in dir.Children)
        {
            if (child.Directory is not null)
                await WriteDirectoryAsync(child.Directory, output, session).ConfigureAwait(false);
            else
                await session.CopyAsync(child.File!, output).ConfigureAwait(false);
        }
    }
}
