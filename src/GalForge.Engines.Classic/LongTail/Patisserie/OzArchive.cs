// Format references (MIT): GARbro-Mod ArcFormats/Patisserie/ArcBIN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class PatisserieOzArchive()
    : ClassicFormat("archive.patisserie.oz", "Patisserie OZ BIN", "Patisserie", ".bin"), IArchiveFormat
{
    private static ReadOnlySpan<byte> OzMagic => [0x4F, 0x5A, 0x00, 0x01, 0x4F, 0x46, 0x53, 0x54]; // "OZ\0\x01OFST"

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(OzMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, OzMagic))
            return false;
        int indexSize = s.ReadInt32LE(8);
        if (indexSize < 4 || (indexSize & 3) != 0 || indexSize > l.MaxIndexBytes)
            return false;
        int count = indexSize / 4;
        if (count <= 0 || count > l.MaxEntryCount || 0x0CL + indexSize > s.Length)
            return false;

        long first = s.ReadUInt32LE(0x0C);
        return first >= 0x0CL + indexSize && first <= s.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Patisserie OZ header.");

            int indexSize = Size(source.ReadInt32LE(8), context.Limits.MaxIndexBytes);
            Require((indexSize & 3) == 0, "Invalid Patisserie OZ index size.");
            int count = Size(indexSize / 4, context.Limits.MaxEntryCount);
            byte[] table = Bytes(source, 0x0C, indexSize, context.Limits.MaxIndexBytes, context.CancellationToken);

            string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(virtualName));
            string contentExt = string.Empty;
            if (baseName.EndsWith("flac", StringComparison.OrdinalIgnoreCase))
            {
                contentExt = ".flac";
                baseName = baseName[..^4];
            }
            else if (baseName.EndsWith("ogg", StringComparison.OrdinalIgnoreCase))
            {
                contentExt = ".ogg";
                baseName = baseName[..^3];
            }

            List<string>? names = context.CompanionResolver is not null
                ? await TryLoadFileNamesAsync(context.CompanionResolver, virtualName, context).ConfigureAwait(false)
                : null;

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            long curOffset = U32(table, 0);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                long nextOffset = i + 1 < count ? U32(table, (i + 1) * 4) : source.Length;
                Require(curOffset >= 0x0CL + indexSize && nextOffset >= curOffset && nextOffset <= source.Length,
                    "Invalid Patisserie OZ entry range.");

                long entryOffset = curOffset;
                long entrySize = nextOffset - curOffset;
                string entryName = names is not null && i < names.Count &&
                                   Wave6Batch4Helper.TryNormalizeRelativePath(names[i], out string safe)
                    ? safe
                    : $"{baseName}#{i:D5}";
                if (!string.IsNullOrEmpty(contentExt))
                    entryName = Path.ChangeExtension(entryName, contentExt);

                curOffset = nextOffset;
                if (entrySize > 4 && Magic(source, "DFLT"u8, entryOffset))
                {
                    Bounds(entryOffset, 12, source.Length);
                    long packed = source.ReadUInt32LE(entryOffset + 4);
                    long unpacked = source.ReadUInt32LE(entryOffset + 8);
                    long dataOff = entryOffset + 12;
                    Bounds(dataOff, packed, source.Length);
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, dataOff, packed, unpacked, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] raw = Bytes(source, dataOff, packed, max, ctx.CancellationToken);
                        byte[] dec = Wave7Batch4Helper.UnpackZlibBounded(raw, Math.Min(unpacked, max), ctx.CancellationToken);
                        Require(dec.Length == unpacked, "Patisserie OZ DFLT size mismatch.");
                        return dec;
                    }));
                }
                else if (entrySize > 4 && Magic(source, "DATA"u8, entryOffset))
                {
                    Bounds(entryOffset, 8, source.Length);
                    long dataSize = source.ReadUInt32LE(entryOffset + 4);
                    long dataOff = entryOffset + 8;
                    Bounds(dataOff, dataSize, source.Length);
                    if (string.IsNullOrEmpty(contentExt) && dataSize >= 4)
                    {
                        byte[] head = source.ReadBytesAt(dataOff, (int)Math.Min(12, dataSize));
                        string detected = head.AsSpan().StartsWith("fLaC"u8) ? ".flac" : Wave2.DetectExt(head);
                        if (detected != ".bin" && string.IsNullOrEmpty(Path.GetExtension(entryName)))
                            entryName += detected;
                    }
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, dataOff, dataSize, dataSize));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, entryOffset, entrySize, entrySize));
                }
            }

            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static async ValueTask<List<string>?> TryLoadFileNamesAsync(
        ICompanionResolver resolver, string virtualName, OperationContext context)
    {
        try
        {
            string baseFile = Wave7Batch1Helper.BaseFileName(virtualName);
            string lstName = Path.ChangeExtension(baseFile, ".lst");
            using var lst = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, lstName, context)
                .ConfigureAwait(false);
            if (lst is not null && lst.Length > 0 && lst.Length <= context.Limits.MaxMetadataBytes)
                return ReadLines(Bytes(lst, 0, lst.Length, context.Limits.MaxMetadataBytes, context.CancellationToken));

            using var listsLst = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, "lists.lst", context)
                .ConfigureAwait(false);
            if (listsLst is null || listsLst.Length <= 0 || listsLst.Length > context.Limits.MaxMetadataBytes)
                return null;
            var arcs = ReadLines(Bytes(listsLst, 0, listsLst.Length, context.Limits.MaxMetadataBytes, context.CancellationToken));
            string stem = Path.GetFileNameWithoutExtension(baseFile);
            int arcNo = arcs.FindIndex(a => a.Equals(stem, StringComparison.OrdinalIgnoreCase));
            if (arcNo < 0) return null;

            using var listsBin = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, "lists.bin", context)
                .ConfigureAwait(false);
            if (listsBin is null || listsBin.Length < 12 || !Magic(listsBin, OzMagic))
                return null;
            int idxSize = listsBin.ReadInt32LE(8);
            if (idxSize < 4 || (idxSize & 3) != 0 || idxSize > context.Limits.MaxIndexBytes) return null;
            int arcCount = idxSize / 4;
            if (arcNo >= arcCount || 0x0CL + idxSize > listsBin.Length) return null;
            long off = listsBin.ReadUInt32LE(0x0C + arcNo * 4L);
            if (off + 8 > listsBin.Length) return null;

            byte[]? payload = null;
            if (Magic(listsBin, "DFLT"u8, off) && off + 12 <= listsBin.Length)
            {
                long packed = listsBin.ReadUInt32LE(off + 4);
                long unpacked = listsBin.ReadUInt32LE(off + 8);
                if (off + 12 + packed <= listsBin.Length && unpacked <= context.Limits.MaxMetadataBytes)
                {
                    byte[] raw = Bytes(listsBin, off + 12, packed, context.Limits.MaxMetadataBytes, context.CancellationToken);
                    payload = Wave7Batch4Helper.UnpackZlibBounded(raw, unpacked, context.CancellationToken);
                }
            }
            else if (Magic(listsBin, "DATA"u8, off))
            {
                long dataSize = listsBin.ReadUInt32LE(off + 4);
                if (off + 8 + dataSize <= listsBin.Length && dataSize <= context.Limits.MaxMetadataBytes)
                    payload = Bytes(listsBin, off + 8, dataSize, context.Limits.MaxMetadataBytes, context.CancellationToken);
            }
            return payload is null ? null : ReadLines(payload);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private static List<string> ReadLines(byte[] bytes)
    {
        var list = new List<string>();
        using var reader = new StreamReader(new MemoryStream(bytes, false), Sjis);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            list.Add(line.Trim());
        return list;
    }
}
