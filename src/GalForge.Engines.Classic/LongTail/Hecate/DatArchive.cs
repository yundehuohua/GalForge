// Format references (MIT): GARbro-Mod ArcFormats/Hecate/ArcDAT.cs (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

internal sealed class HecateDatArchive()
    : ClassicFormat("archive.hecate.dat", "Hecate DAT", "Hecate", ".dat", ".lib"), IArchiveFormat
{
    private static readonly byte[] DefaultKey = Encoding.UTF8.GetBytes("プッチンプリン食べたいなー");

    private static readonly HashSet<string> KnownStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "bgimage", "ev", "fgimage", "image", "bgm", "se", "voice", "script"
    };

    private const int EntryRecordSize = 0x228;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        ((IFormatProbe)this).Probe(name, s, l).IsMatch;

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length <= 0 || limits.MaxProbeBytes <= 0 || !Extension(virtualName))
                return FormatProbeResult.NoMatch(FormatId);
            if (!LongTailProbe.Possible(source, limits, 16) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(source, limits))
                return FormatProbeResult.NoMatch(FormatId);

            string ext = Path.GetExtension(virtualName);
            if (ext.Equals(".lib", StringComparison.OrdinalIgnoreCase))
            {
                if (source.Length > limits.MaxIndexBytes || (source.Length & 15) != 0)
                    return FormatProbeResult.NoMatch(FormatId);
                if (source.Length <= limits.MaxProbeBytes)
                {
                    byte[] enc = source.ReadBytesAt(0, (int)source.Length);
                    if (TryDecryptLib(enc, DefaultKey, limits, out byte[] plain) &&
                        TryValidateLibLayout(plain, limits))
                        return new FormatProbeResult(FormatId, 0.95, ["Hecate encrypted .lib index"]);
                    return FormatProbeResult.NoMatch(FormatId);
                }
                return new FormatProbeResult(FormatId, 0.33, ["Hecate encrypted .lib candidate"]);
            }

            string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(virtualName));
            double confidence = KnownStems.Contains(stem) ? 0.34 : 0.32;
            return new FormatProbeResult(FormatId, confidence, ["Hecate .dat companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Matches(virtualName, source, context.Limits))
                throw new FormatFailure(DiagnosticCode.MalformedData, "Invalid Hecate archive candidate.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Hecate DAT requires a companion .lib/.dat file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedLib = Path.GetExtension(baseName).Equals(".lib", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseName, openedLib ? ".dat" : ".lib");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Hecate companion '{compName}'.");

            IBinarySource libSrc = openedLib ? source : companion;
            IBinarySource datSrc = openedLib ? companion : source;
            Require(libSrc.Length >= 16 && (libSrc.Length & 15) == 0, "Invalid Hecate .lib size.");

            byte[] rawKey = ResolveKey(context);
            byte[] encLib = Bytes(libSrc, 0, libSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            if (!TryDecryptLib(encLib, rawKey, context.Limits, out byte[] plainLib))
                throw Protected(missing: string.IsNullOrWhiteSpace(Key(context, "hecate_key")), "hecate_key");

            Require(plainLib.Length >= 8, "Truncated Hecate .lib header.");
            long countLong = Wave2.I64(plainLib, 0);
            Require(countLong > 0, "Empty Hecate archive.");
            int count = Size(countLong, context.Limits.MaxEntryCount);
            Require(plainLib.Length >= 8L + (long)count * EntryRecordSize, "Truncated Hecate .lib entry table.");

            string stem = Path.GetFileNameWithoutExtension(baseName);
            bool isScript = stem.Equals("script", StringComparison.OrdinalIgnoreCase);
            byte[] aesKey = ResizeKey(rawKey, 32);
            byte[] aesIv = ResizeKey(rawKey, 16);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 63) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = 8 + i * EntryRecordSize;
                int nameEnd = plainLib.AsSpan(p, 0x200).IndexOf((byte)0);
                ReadOnlySpan<byte> rawNameBytes = nameEnd < 0 ? plainLib.AsSpan(p, 0x200) : plainLib.AsSpan(p, nameEnd);
                string rawName = Utf8.GetString(rawNameBytes);
                if (isScript && !rawName.EndsWith(".ks", StringComparison.OrdinalIgnoreCase))
                    rawName += ".ks";
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                    "Invalid Hecate entry name.");

                long size = Wave2.I64(plainLib, p + 0x200);
                long encSize = Wave2.I64(plainLib, p + 0x208);
                long remSize = Wave2.I64(plainLib, p + 0x210);
                long offset = Wave2.I64(plainLib, p + 0x218);
                Require(size >= 0 && encSize >= 0 && remSize >= 0 && offset >= 0, "Negative Hecate entry field.");
                long totalPacked = checked(encSize + remSize);
                Bounds(offset, totalPacked, datSrc.Length);
                Require(remSize <= size, "Hecate remainder size exceeds entry size.");

                byte[] capKey = aesKey;
                byte[] capIv = aesIv;
                long capOff = offset, capSize = size, capEnc = encSize, capRem = remSize;
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, capOff, totalPacked, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(capSize, max);
                    byte[] buffer = new byte[outLen];
                    int written = 0;
                    if (capEnc > 0)
                    {
                        byte[] encData = Bytes(datSrc, capOff, capEnc, max, ctx.CancellationToken);
                        byte[] decData = DecryptAesCbc(encData, capKey, capIv);
                        Require(decData.Length <= outLen, "Decrypted Hecate block exceeds declared size.");
                        Buffer.BlockCopy(decData, 0, buffer, 0, decData.Length);
                        written = decData.Length;
                    }
                    if (capRem > 0)
                    {
                        int remLen = Size(capRem, outLen - written);
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        datSrc.ReadExactlyAt(capOff + capEnc, buffer.AsSpan(written, remLen));
                        written += remLen;
                    }
                    return written == outLen ? buffer : buffer[..written];
                }));
            }

            IBinarySource? ownedCompanion = openedLib ? companion : null;
            if (ownedCompanion is null)
                await companion.DisposeAsync().ConfigureAwait(false);
            companion = null;
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, ownedCompanion));
        }
        catch (OperationCanceledException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException or CryptographicException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private byte[] ResolveKey(OperationContext context)
    {
        string? explicitKey = Key(context, "hecate_key");
        if (string.IsNullOrWhiteSpace(explicitKey))
            return DefaultKey;
        if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex))
            return hex;
        return Encoding.UTF8.GetBytes(explicitKey);
    }

    private static bool TryDecryptLib(byte[] enc, byte[] rawKey, ResourceLimits limits, out byte[] plain)
    {
        plain = [];
        try
        {
            if (enc.Length < 16 || (enc.Length & 15) != 0 || enc.Length > limits.MaxIndexBytes)
                return false;
            plain = DecryptAesCbc(enc, ResizeKey(rawKey, 32), ResizeKey(rawKey, 16));
            return plain.Length <= limits.MaxIndexBytes;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TryValidateLibLayout(byte[] plain, ResourceLimits limits)
    {
        if (plain.Length < 8) return false;
        long count = Wave2.I64(plain, 0);
        return count > 0 && count <= limits.MaxEntryCount &&
               plain.Length == 8L + count * EntryRecordSize;
    }

    private static byte[] DecryptAesCbc(byte[] input, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(input, 0, input.Length);
    }

    private static byte[] ResizeKey(byte[] key, int size)
    {
        byte[] output = new byte[size];
        for (int i = 0; i < key.Length; i++)
            output[i % output.Length] ^= key[i];
        return output;
    }
}
