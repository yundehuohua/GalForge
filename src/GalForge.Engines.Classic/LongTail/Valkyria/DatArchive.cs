// Format references (MIT): GARbro-Mod ArcFormats/Valkyria/ArcDAT.cs (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

internal static class ValkyriaCrypto
{
    internal static void DecryptIndex(byte[] index, uint oddK1, int oddK2, uint evenK1, int evenK2, uint length)
    {
        bool branch = false;
        for (int i = 0; i <= index.Length - 4; i++)
        {
            uint val = U32(index, i);
            uint k1 = branch ? oddK1 : evenK1;
            int k2 = branch ? oddK2 : evenK2;
            uint dec = BitOperations.RotateRight(unchecked(val - k1), k2) ^ length;
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(i, 4), dec);
            branch = !branch;
        }
    }

    internal static void DecryptHeader2(byte[] data, long length)
    {
        Span<byte> v0 = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(v0, length);
        byte v1 = unchecked((byte)(v0[1] + v0[3]));
        byte v2 = unchecked((byte)(v0[0] + v0[2]));
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= v1;
            v1 = unchecked((byte)(v1 + v2));
        }
    }

    internal static byte[] ComputeNameKey(ReadOnlySpan<byte> info)
    {
        byte[] key = new byte[4];
        int len = info.IndexOf((byte)0);
        if (len < 0) len = info.Length;
        int start = Math.Min(len, info.Length - 1);
        for (int i = start, j = 0; i > 0; i--)
        {
            key[j] = unchecked((byte)(key[j] + info[i]));
            if (++j == 4) j = 0;
        }
        return key;
    }

    internal static uint GetEntryKey(byte[] arcKey, ReadOnlySpan<byte> nameBuf)
    {
        byte[] key = ComputeNameKey(nameBuf);
        key[0] = unchecked((byte)(key[0] + arcKey[3]));
        key[1] = unchecked((byte)(key[1] + arcKey[2]));
        key[2] = unchecked((byte)(key[2] + arcKey[1]));
        key[3] = unchecked((byte)(key[3] + arcKey[0]));
        return U32(key, 0);
    }
}

internal sealed class ValkyriaDatArchive()
    : ClassicFormat("archive.valkyria.dat", "Valkyria DAT", "Valkyria", ".dat"), IArchiveFormat
{
    private const int RecordSize = 0x10C;
    private const int NameFieldSize = 0x104;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 4 + RecordSize)) return false;
        uint first = s.ReadUInt32LE(0);
        if (first is 0 or 1)
            return TryValidateV1(s, l, encrypted: first == 1, out _);
        return TryReadV0(s, l, CancellationToken.None, out _);
    }

    private static bool TryReadV0(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Wave6Batch4Helper.SessionEntry> entries)
    {
        entries = [];
        uint indexSize = s.ReadUInt32LE(0);
        if (indexSize < RecordSize || indexSize >= s.Length || indexSize > l.MaxIndexBytes || indexSize % RecordSize != 0)
            return false;
        int count = (int)(indexSize / RecordSize);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long baseOffset = 4L + indexSize;
        byte[] index = Bytes(s, 4, indexSize, l.MaxIndexBytes, ct);
        var list = new List<Wave6Batch4Helper.SessionEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(p, NameFieldSize));
            if (!Wave7Batch1Helper.IsStrictFileName(rawName)) return false;
            long offset = baseOffset + U32(index, p + NameFieldSize);
            long size = U32(index, p + NameFieldSize + 4);
            if (offset + size > s.Length) return false;
            list.Add(new Wave6Batch4Helper.SessionEntry(rawName, offset, size, size));
        }
        entries = list;
        return list.Count > 0;
    }

    private static bool TryValidateV1(IBinarySource s, ResourceLimits l, bool encrypted, out uint indexSize)
    {
        indexSize = 0;
        if (s.Length < 8 + RecordSize) return false;
        uint sz = s.ReadUInt32LE(4);
        if (sz < RecordSize || sz >= s.Length - 8 || sz > l.MaxIndexBytes || sz % RecordSize != 0) return false;
        int count = (int)(sz / RecordSize);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] index = Bytes(s, 8, sz, l.MaxIndexBytes);
        if (encrypted)
        {
            ValkyriaCrypto.DecryptIndex(index, 0x627e907b, 7, 0xe1da85e3, 3, sz);
            long baseOffset = 8L + sz;
            for (int i = 0; i < count; i++)
            {
                int p = i * RecordSize;
                string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(p, NameFieldSize));
                if (!Wave7Batch1Helper.IsStrictFileName(rawName)) return false;
                long off = baseOffset + U32(index, p + NameFieldSize);
                long len = U32(index, p + NameFieldSize + 4);
                if (off + len > s.Length) return false;
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                int p = i * RecordSize;
                ReadOnlySpan<byte> nameSpan = index.AsSpan(p, NameFieldSize);
                int nul = nameSpan.IndexOf((byte)0);
                if (nul <= 0) return false;
                for (int z = nul; z < NameFieldSize; z++)
                    if (nameSpan[z] != 0) return false;
                string rawName = Wave7Batch4Helper.ReadCString(nameSpan[..nul]);
                if (!Wave7Batch1Helper.IsLikelyFileName(rawName)) return false;
            }
        }
        indexSize = sz;
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            uint first = source.ReadUInt32LE(0);
            if (first > 1)
            {
                Require(TryReadV0(source, context.Limits, context.CancellationToken, out var v0Entries),
                    "Invalid Valkyria DAT v0 archive.");
                return Result<IArchiveSession>.Ok(
                    new Wave6Batch4Helper.Batch4Session(this, virtualName, source, v0Entries));
            }

            bool encrypted = first == 1;
            Require(TryValidateV1(source, context.Limits, encrypted, out uint indexSize),
                "Invalid Valkyria DAT v1 archive.");
            int count = Size(indexSize / RecordSize, context.Limits.MaxEntryCount);
            byte[] index = Bytes(source, 8, indexSize, context.Limits.MaxIndexBytes, context.CancellationToken);
            long baseOffset = 8L + indexSize;

            byte[]? arcKey = null;
            if (encrypted)
            {
                ValkyriaCrypto.DecryptIndex(index, 0x627e907b, 7, 0xe1da85e3, 3, indexSize);
            }
            else
            {
                arcKey = await ResolveArcKeyAsync(context).ConfigureAwait(false);
                if (arcKey is null)
                    throw Protected(missing: true, "valkyria_arc_key");
            }

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * RecordSize;
                ReadOnlySpan<byte> nameSpan = index.AsSpan(p, NameFieldSize);
                string rawName = Wave7Batch4Helper.ReadCString(nameSpan);
                Require(Wave7Batch1Helper.IsStrictFileName(rawName), "Invalid Valkyria entry name.");
                uint offset = U32(index, p + NameFieldSize);
                uint size = U32(index, p + NameFieldSize + 4);
                if (!encrypted)
                {
                    uint entryKey = ValkyriaCrypto.GetEntryKey(arcKey!, nameSpan);
                    offset ^= entryKey;
                    size ^= entryKey;
                }
                long absOffset = checked(baseOffset + offset);
                Bounds(absOffset, size, source.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(rawName, absOffset, size, size));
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

    private async ValueTask<byte[]?> ResolveArcKeyAsync(OperationContext c)
    {
        string? explicitKey = Key(c, "valkyria_arc_key");
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex) && hex.Length == 4)
                return hex;
            byte[] raw = Sjis.GetBytes(explicitKey);
            return ValkyriaCrypto.ComputeNameKey(raw);
        }
        if (c.CompanionResolver is not null)
        {
            using var sys = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(c.CompanionResolver, "system.dat", c)
                .ConfigureAwait(false);
            if (sys is not null && sys.Length >= 0x10E + 260)
            {
                byte[] info = Bytes(sys, 0x10E, 260, 260);
                return ValkyriaCrypto.ComputeNameKey(info);
            }
        }
        return null;
    }
}
