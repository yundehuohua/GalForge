namespace GalForge.Engines.Classic;

public sealed partial class ZipGameArchiveFormat
{
    private const uint Locator = 0x07064b50;
    private const int MaxVolumes = 1024;
    private static bool IsNumbered(string name) => name.EndsWith(".zip.001", StringComparison.OrdinalIgnoreCase);
    private static bool IsFirstDisk(string name) => name.EndsWith(".z01", StringComparison.OrdinalIgnoreCase);
    private static bool IsLastDisk(string name) => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool HasLocator(IBinarySource s, long end)
    {
        if (end < 20 || s.ReadUInt32LE(end - 20) != Locator) return false;
        // A 20-byte file comment can start with PK 06 07. A complete legacy
        // central directory extending to this footer leaves no room for a locator.
        return s.ReadUInt16LE(end + 4) != s.ReadUInt16LE(end + 6) ||
            (long)s.ReadUInt32LE(end + 16) + s.ReadUInt32LE(end + 12) != end;
    }

    private static long Absolute(IBinarySource source, long disk, long offset)
    {
        Require(offset >= 0 && disk >= 0);
        if (source is ZipParts { IsSpanned: true } parts)
            return parts.Absolute(disk, offset);
        Require(disk == 0, "ZIP references an absent disk.");
        return offset;
    }

    private static (long Start, long Length, int Count) ReadDirectory(IBinarySource s, ResourceLimits limits)
    {
        long end = DirectoryEnd(s, limits);
        Require(end >= 0, "Missing ZIP directory footer.");
        long disk = s.ReadUInt16LE(end + 4), startDisk = s.ReadUInt16LE(end + 6);
        long localCount = s.ReadUInt16LE(end + 8), count = s.ReadUInt16LE(end + 10);
        long size = s.ReadUInt32LE(end + 12), start = s.ReadUInt32LE(end + 16);
        int volumes = s is ZipParts { IsSpanned: true } parts ? parts.Count : 1;
        if (HasLocator(s, end))
        {
            // The locator is relative to the disk containing the ZIP64 end record.
            long disk64 = s.ReadUInt32LE(end - 16);
            Require(s.ReadUInt32LE(end - 4) == volumes);
            long record = Absolute(s, disk64, s.ReadInt64LE(end - 12));
            Bounds(record, 56, end - 20);
            Require(s.ReadUInt32LE(record) == 0x06064b50 && s.ReadInt64LE(record + 4) == end - record - 32);
            Require(s.ReadUInt32LE(record + 16) == disk64);
            long cdDisk = s.ReadUInt32LE(record + 20), entries = s.ReadInt64LE(record + 32);
            long bytes = s.ReadInt64LE(record + 40), offset = s.ReadInt64LE(record + 48);
            Require((disk == ushort.MaxValue || disk == volumes - 1) &&
                (startDisk == ushort.MaxValue || startDisk == cdDisk) &&
                (count == ushort.MaxValue || count == entries) &&
                (size == uint.MaxValue || size == bytes) && (start == uint.MaxValue || start == offset),
                "Conflicting ZIP64 and legacy directory fields.");
            disk = disk64;
            startDisk = cdDisk;
            count = entries;
            localCount = s.ReadInt64LE(record + 24);
            size = bytes;
            start = offset;
            end = record;
        }
        else Require(disk == volumes - 1);
        Require(startDisk <= disk && localCount >= 0 && localCount <= count &&
            (startDisk != disk || localCount == count), "Invalid ZIP directory counts.");
        start = Absolute(s, startDisk, start);
        Require(start <= end && size == end - start, "Invalid ZIP central directory range.");
        return (start, size, Size(count, limits.MaxEntryCount));
    }

    private static void ReadExtendedFields(ReadOnlySpan<byte> fields, ref long unpacked, ref long size,
        ref long offset, ref long disk)
    {
        // Only saturated fields have a corresponding value in the ZIP64 extra record.
        while (fields.Length >= 4)
        {
            int length = U16(fields, 2);
            var data = fields.Slice(4, length);
            if (U16(fields, 0) == 1)
            {
                if (unpacked == uint.MaxValue) unpacked = Next64(ref data);
                if (size == uint.MaxValue) size = Next64(ref data);
                if (offset == uint.MaxValue) offset = Next64(ref data);
                if (disk == ushort.MaxValue) disk = U32(data, 0);
                return;
            }
            fields = fields[(length + 4)..];
        }
        throw new InvalidDataException("Missing ZIP64 extra record.");

        static long Next64(ref ReadOnlySpan<byte> data)
        {
            long value = BinaryPrimitives.ReadInt64LittleEndian(data);
            Require(value >= 0, "ZIP64 size or offset exceeds Int64.");
            data = data[8..];
            return value;
        }
    }

    public override async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source,
        OperationContext context)
    {
        string leaf = Path.GetFileName(virtualName);
        bool numbered = IsNumbered(leaf), first = IsFirstDisk(leaf);
        if (!numbered && !first && !IsLastDisk(leaf))
            return await base.OpenAsync(virtualName, source, context).ConfigureAwait(false);

        // The caller owns source on failure. Each piece in the working set has its own lease.
        var leases = new List<IBinarySource>();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var ordered = new List<IBinarySource>();
            var resolver = context.CompanionResolver;
            async ValueTask<IBinarySource> OpenPart(string file)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (leases.Count >= MaxVolumes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Too many ZIP volumes.");
                IBinarySource part;
                if (file.Equals(leaf, StringComparison.OrdinalIgnoreCase))
                    part = source.Slice(0, source.Length);
                else
                {
                    if (resolver == null) throw Missing(file);
                    var opened = await resolver.TryOpenCompanionAsync(file, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) throw new FormatFailure(opened.Error!.Code, opened.Error.Message);
                    part = opened.Value;
                }
                leases.Add(part);
                Require(part.Length > 0, "Empty ZIP volume.");
                return part;
            }

            if (numbered)
            {
                if (DirectoryEnd(source, context.Limits) >= 0)
                    return await base.OpenAsync(virtualName, source, context).ConfigureAwait(false);
                if (resolver == null) throw Missing(leaf[..^3] + "002");
                string prefix = leaf[..^3];
                var siblings = await resolver.ListSiblingsAsync("", context.CancellationToken).ConfigureAwait(false);
                int last = 1;
                foreach (string sibling in siblings)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (sibling.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        sibling.Length == prefix.Length + 3 && sibling.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0)
                        last = Math.Max(last, int.Parse(sibling.AsSpan(prefix.Length), System.Globalization.CultureInfo.InvariantCulture));
                }
                if (last == 1) throw Missing(prefix + "002");
                for (int i = 1; i <= last; i++)
                    ordered.Add(await OpenPart(prefix + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false));
            }
            else
            {
                string stem = leaf[..^4];
                IBinarySource final = first ? await OpenPart(stem + ".zip").ConfigureAwait(false) : source;
                long end = DirectoryEnd(final, context.Limits);
                Require(end >= 0, "Missing ZIP directory footer.");
                long volumes = HasLocator(final, end)
                    ? final.ReadUInt32LE(end - 4) : final.ReadUInt16LE(end + 4) + 1L;
                if (volumes == 1 && !first)
                    return await base.OpenAsync(virtualName, source, context).ConfigureAwait(false);
                Require(volumes > 1);
                Size(volumes, MaxVolumes);
                for (int i = 1; i < volumes; i++)
                    ordered.Add(await OpenPart(stem + ".z" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false));
                ordered.Add(first ? final : await OpenPart(leaf).ConfigureAwait(false));
            }
            var joined = new ZipParts(ordered.ToArray(), !numbered);
            var result = await base.OpenAsync(virtualName, joined, context).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                leases.Clear();
                source.Dispose();
            }
            return result;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return Failure<IArchiveSession>(e, virtualName); }
        finally { foreach (var part in leases) part.Dispose(); }

        static FormatFailure Missing(string file) => new(DiagnosticCode.MissingCompanion, $"Missing ZIP volume: {file}");
    }
}
