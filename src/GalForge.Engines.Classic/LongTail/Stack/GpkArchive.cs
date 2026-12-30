// Format references (MIT): GARbro-Mod ArcFormats/Stack/ArcGPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class StackGpkArchive()
    : ClassicFormat("archive.stack.gpk", "Stack GPK Archive", "Stack", ".gpk"), IArchiveFormat
{
    private const int MaxExeBytes = 64 * 1024 * 1024;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 36 || l.MaxProbeBytes < 4) return false;
        long trailer = s.Length - 32;
        if (!Magic(s, "STKFile0PIDX"u8, trailer) || !Magic(s, "STKFile0PACKFILE"u8, trailer + 16))
            return false;
        uint idxSize = s.ReadUInt32LE(trailer + 12);
        return idxSize >= 8 && idxSize <= trailer && idxSize <= l.MaxIndexBytes;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Stack GPK trailer.");
            byte[]? key = await ResolveKeyAsync(context).ConfigureAwait(false);
            if (key is null || key.Length == 0)
                throw Protected(missing: true, "stack_gpk_key");

            long trailer = source.Length - 32;
            uint idxSize = source.ReadUInt32LE(trailer + 12);
            long idxOffset = trailer - idxSize;
            byte[] packed = Bytes(source, idxOffset, idxSize, context.Limits.MaxIndexBytes, context.CancellationToken);
            for (int i = 0; i < packed.Length; i++)
                packed[i] ^= key[i % key.Length];

            Require(packed.Length > 4, "Truncated Stack GPK index.");
            byte[] index = Wave7Batch4Helper.UnpackZlibBounded(packed.AsSpan(4), context.Limits.MaxIndexBytes, context.CancellationToken);
            var entries = ParseEntries(source, index, context);
            Require(entries.Count > 0, "Empty Stack GPK archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static List<Wave6Batch4Helper.SessionEntry> ParseEntries(IBinarySource s, byte[] index, OperationContext c)
    {
        var entries = new List<Wave6Batch4Helper.SessionEntry>();
        int pos = 0;
        while (pos + 2 <= index.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int nameBytes = U16(index, pos) * 2;
            pos += 2;
            if (nameBytes == 0) break;
            Bounds(pos, nameBytes + 23L, index.Length);
            string rawName = Wide.GetString(index, pos, nameBytes);
            pos += nameBytes;
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid Stack GPK entry name.");

            pos += 6; // int32 + int16
            long offset = U32(index, pos);
            long size = U32(index, pos + 4);
            pos += 12; // offset(4) + size(4) + reserved(4)
            long unpacked = U32(index, pos);
            pos += 4;
            int headerLen = index[pos++];
            byte[]? header = null;
            if (headerLen > 0)
            {
                Bounds(pos, headerLen, index.Length);
                header = index.AsSpan(pos, headerLen).ToArray();
                pos += headerLen;
            }
            Bounds(offset, size, s.Length);
            bool packed = unpacked != 0;
            byte[]? capHeader = header;
            long capOff = offset, capSize = size, capUnpacked = unpacked;
            Func<OperationContext, byte[]>? decode = capHeader is null && !packed
                ? null
                : ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    byte[] combined;
                    if (capHeader is { Length: > 0 })
                    {
                        combined = new byte[Size(checked((long)capHeader.Length + raw.Length), max)];
                        Buffer.BlockCopy(capHeader, 0, combined, 0, capHeader.Length);
                        Buffer.BlockCopy(raw, 0, combined, capHeader.Length, raw.Length);
                    }
                    else
                    {
                        combined = raw;
                    }
                    if (!packed) return combined;
                    return Wave7Batch4Helper.UnpackZlibBounded(combined, Math.Min(capUnpacked, max), ctx.CancellationToken);
                };
            entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, capOff, capSize, packed ? capUnpacked : capSize, decode));
            Size(entries.Count, c.Limits.MaxEntryCount);
        }
        return entries;
    }

    private async ValueTask<byte[]?> ResolveKeyAsync(OperationContext context)
    {
        string? explicitKey = Key(context, "stack_gpk_key");
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex))
                return NormalizeKey(hex);
            try { return NormalizeKey(Convert.FromBase64String(explicitKey.Trim())); }
            catch (FormatException) { }
            return NormalizeKey(Encoding.ASCII.GetBytes(explicitKey.Trim()));
        }

        if (context.CompanionResolver is null) return null;
        IReadOnlyList<string> siblings;
        try { siblings = await context.CompanionResolver.ListSiblingsAsync("", context.CancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        foreach (string sibling in siblings)
        {
            if (!sibling.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            context.CancellationToken.ThrowIfCancellationRequested();
            var opened = await context.CompanionResolver.TryOpenCompanionAsync(sibling, context).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;
            await using var exe = opened.Value;
            if (exe.Length <= 0x40 || exe.Length > MaxExeBytes) continue;
            byte[]? code = TryReadPeResource(exe, "CIPHERCODE", "CODE");
            if (code is { Length: > 0 })
                return NormalizeKey(code);
        }
        return null;
    }

    private static byte[] NormalizeKey(byte[] code) =>
        code.Length == 20 ? code.AsSpan(4, 16).ToArray() : code;

    internal static byte[]? TryReadPeResource(IBinarySource exe, string typeName, string resName)
    {
        try
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(exe, out _, out var sections)) return null;
            uint peOff = exe.ReadUInt32LE(0x3C);
            ushort magic = exe.ReadUInt16LE(peOff + 24);
            long dataDirOff = magic switch
            {
                0x10B => peOff + 24L + 96 + 2 * 8,  // PE32 resource data directory
                0x20B => peOff + 24L + 112 + 2 * 8, // PE32+ resource data directory
                _ => -1
            };
            if (dataDirOff < 0 || dataDirOff + 8 > exe.Length) return null;
            uint rsrcRva = exe.ReadUInt32LE(dataDirOff);
            uint rsrcSize = exe.ReadUInt32LE(dataDirOff + 4);
            if (rsrcRva == 0 || rsrcSize < 16) return null;

            long optOff = peOff + 24L;
            int numSections = exe.ReadUInt16LE(peOff + 6);
            int optSize = exe.ReadUInt16LE(peOff + 20);
            long secTable = optOff + optSize;
            var maps = new List<(uint VirtualAddress, uint VirtualSize, uint RawPtr, uint RawSize)>(numSections);
            for (int i = 0; i < numSections; i++)
            {
                long sp = secTable + i * 40L;
                if (sp + 40 > exe.Length) return null;
                maps.Add((exe.ReadUInt32LE(sp + 12), exe.ReadUInt32LE(sp + 8),
                    exe.ReadUInt32LE(sp + 20), exe.ReadUInt32LE(sp + 16)));
            }

            long RvaToOffset(uint rva)
            {
                foreach (var m in maps)
                {
                    uint span = Math.Max(m.VirtualSize, m.RawSize);
                    if (rva >= m.VirtualAddress && rva - m.VirtualAddress < span)
                    {
                        long off = (long)m.RawPtr + (rva - m.VirtualAddress);
                        return off >= 0 && off < exe.Length ? off : -1;
                    }
                }
                return -1;
            }

            long rsrcBase = RvaToOffset(rsrcRva);
            if (rsrcBase < 0 || rsrcBase + 16 > exe.Length) return null;
            _ = sections;

            long FindNamedSubdir(long dirOff, string target)
            {
                if (dirOff < rsrcBase || dirOff + 16 > exe.Length) return -1;
                int named = exe.ReadUInt16LE(dirOff + 12);
                int idCount = exe.ReadUInt16LE(dirOff + 14);
                int total = Math.Min(named + idCount, 256);
                for (int i = 0; i < named && i < total; i++)
                {
                    long ep = dirOff + 16 + i * 8L;
                    if (ep + 8 > exe.Length) return -1;
                    uint nameId = exe.ReadUInt32LE(ep);
                    uint offsetToData = exe.ReadUInt32LE(ep + 4);
                    if ((nameId & 0x80000000u) == 0 || (offsetToData & 0x80000000u) == 0) continue;
                    long strOff = rsrcBase + (nameId & 0x7FFFFFFFu);
                    if (strOff + 2 > exe.Length) continue;
                    int chars = exe.ReadUInt16LE(strOff);
                    if (chars <= 0 || chars > 64 || strOff + 2 + chars * 2L > exe.Length) continue;
                    string entryName = Wide.GetString(exe.ReadBytesAt(strOff + 2, chars * 2));
                    if (string.Equals(entryName, target, StringComparison.OrdinalIgnoreCase))
                        return rsrcBase + (offsetToData & 0x7FFFFFFFu);
                }
                return -1;
            }

            long typeDir = FindNamedSubdir(rsrcBase, typeName);
            if (typeDir < 0) return null;
            long nameDir = FindNamedSubdir(typeDir, resName);
            if (nameDir < 0 || nameDir + 24 > exe.Length) return null;
            uint firstData = exe.ReadUInt32LE(nameDir + 20);
            if ((firstData & 0x80000000u) != 0) return null;
            long dataEntryOff = rsrcBase + firstData;
            if (dataEntryOff + 16 > exe.Length) return null;
            uint dataRva = exe.ReadUInt32LE(dataEntryOff);
            uint dataLen = exe.ReadUInt32LE(dataEntryOff + 4);
            long rawDataOff = RvaToOffset(dataRva);
            if (rawDataOff < 0 || dataLen == 0 || dataLen > 4096 || rawDataOff + dataLen > exe.Length)
                return null;
            return exe.ReadBytesAt(rawDataOff, (int)dataLen);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }
}
