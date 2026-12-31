namespace GalForge.Engines.Classic;

// Mirai / NonColor ACV1 archive reader (index & payload decryption, NCFileMap.idx/dat & optional filename list).
// Reference: MIT GARbro-Mod (ArcFormats/NonColor/ArcACV.cs, ArcDAT.cs, ArcMinato.cs, Crc64.cs).
public sealed class MiraiAcvArchiveFormat()
    : ClassicFormat("archive.mirai.acv", "Mirai ACV1", "Mirai", ".dat", ".acv"), IArchiveFormat
{
    private const ulong Crc64Poly = 0x42F0E1EBA9EA3693ul;
    private static readonly ulong[] Crc64Table = BuildCrc64Table();

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ACV1"u8);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 4 && source.Length >= 8 && Magic(source, "ACV1"u8);

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid archive signature or index.");
            string? fileList = Key(context, "acv_filelist") ?? Key(context, "noncolor_filelist");
            string? masterKey = Key(context, "acv_key") ?? Key(context, "noncolor_key");
            var session = await NonColorFileMap.BuildSessionAsync(
                this,
                virtualName,
                source,
                headerOffset: 8,
                offsetXorKey: NonColorFileMap.AcvSignatureKey,
                fileListKeyName: "acv_filelist",
                masterKeyName: "acv_key",
                fileList,
                masterKey,
                context).ConfigureAwait(false);
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static ulong[] BuildCrc64Table()
    {
        var table = new ulong[256];
        for (uint i = 0; i < 256; i++)
        {
            ulong crc = (ulong)i << 56;
            for (int j = 0; j < 8; j++)
                crc = (crc >> 63) != 0 ? (crc << 1) ^ Crc64Poly : crc << 1;
            table[i] = crc;
        }
        return table;
    }

    internal static ulong ComputeCrc64(ReadOnlySpan<byte> data)
    {
        ulong crc = ~0ul;
        foreach (byte b in data)
            crc = Crc64Table[((crc >> 56) ^ b) & 0xFF] ^ (crc << 8);
        return ~crc;
    }
}
