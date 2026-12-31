// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Noesis IGA0
public sealed class NoesisIgaArchiveFormat() : ClassicArchive("archive.noesis.iga", "Noesis IGA", "Noesis", ".iga")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IGA0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x18 && l.MaxProbeBytes >= 4 && Magic(s, "IGA0"u8);

    private static uint ReadPackedUInt(IBinarySource s, ref long pos)
    {
        uint val = 0;
        for (int i = 0; i < 5; i++)
        {
            Require(pos < s.Length, "Truncated IGA0 packed integer.");
            byte b = s.ReadUInt8(pos++);
            val = (val << 7) | b;
            if ((val & 1) != 0) return val >> 1;
        }
        throw new InvalidDataException("Oversized IGA0 packed integer.");
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 0x10;
        uint indexLen = ReadPackedUInt(s, ref pos);
        long endPos = checked(pos + indexLen);
        Require(endPos <= s.Length, "IGA0 index exceeds archive length.");
        var rawEntries = new List<(uint NameOff, uint RelOff, uint Size)>();
        while (pos < endPos)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint nameOff = ReadPackedUInt(s, ref pos);
            uint relOff = ReadPackedUInt(s, ref pos);
            uint size = ReadPackedUInt(s, ref pos);
            rawEntries.Add((nameOff, relOff, size));
            Size(rawEntries.Count, c.Limits.MaxEntryCount);
        }
        uint namesLen = ReadPackedUInt(s, ref pos);
        long dataOff = checked(pos + namesLen);
        Require(dataOff <= s.Length, "IGA0 name table exceeds archive length.");
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i];
            uint nameLen = i + 1 < rawEntries.Count ? rawEntries[i + 1].NameOff - e.NameOff : namesLen - e.NameOff;
            Require(nameLen > 0 && nameLen <= 512, "Invalid IGA0 name length.");
            byte[] nameBytes = new byte[nameLen];
            for (int k = 0; k < nameBytes.Length; k++)
                nameBytes[k] = (byte)ReadPackedUInt(s, ref pos);
            string entryName = NameLenient(nameBytes);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid IGA0 entry name.");
            long abs = checked(dataOff + e.RelOff);
            Bounds(abs, e.Size, s.Length);
            byte scriptKey = entryName.EndsWith(".s", StringComparison.OrdinalIgnoreCase) ? (byte)0xFF : (byte)0;
            long capturedAbs = abs, capturedSize = e.Size;
            yield return new(entryName, capturedAbs, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedAbs, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int k = 0; k < data.Length; k++)
                    data[k] ^= unchecked((byte)((k + 2) ^ scriptKey));
                return data;
            });
        }
    }
}
