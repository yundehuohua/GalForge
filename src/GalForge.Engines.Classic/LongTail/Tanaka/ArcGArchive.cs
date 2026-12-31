// Format references (MIT): GARbro-Mod ArcFormats/Tanaka/ArcARCG.cs & MersenneTwister.cs (morkt).
namespace GalForge.Engines.Classic;

// Legacy 1998 Mersenne Twister (matching GARbro-Mod ArcFormats/MersenneTwister.cs).
internal sealed class ClassicMt19937
{
    private const int N = 624;
    private const int M = 397;
    private const uint MatrixA = 0x9908B0DFu;
    private static readonly uint[] Mag01 = [0u, MatrixA];

    private readonly uint[] _mt = new uint[N];
    private int _mti = N;

    public ClassicMt19937(uint seed)
    {
        for (_mti = 0; _mti < N; _mti++)
        {
            uint upper = seed & 0xFFFF0000u;
            seed = unchecked(69069u * seed + 1u);
            _mt[_mti] = upper | ((seed & 0xFFFF0000u) >> 16);
            seed = unchecked(69069u * seed + 1u);
        }
    }

    public uint Rand()
    {
        uint y;
        if (_mti >= N)
        {
            int kk;
            for (kk = 0; kk < N - M; kk++)
            {
                y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7FFFFFFFu);
                _mt[kk] = _mt[kk + M] ^ (y >> 1) ^ Mag01[y & 1];
            }
            for (; kk < N - 1; kk++)
            {
                y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7FFFFFFFu);
                _mt[kk] = _mt[kk + M - N] ^ (y >> 1) ^ Mag01[y & 1];
            }
            y = (_mt[N - 1] & 0x80000000u) | (_mt[0] & 0x7FFFFFFFu);
            _mt[N - 1] = _mt[M - 1] ^ (y >> 1) ^ Mag01[y & 1];
            _mti = 0;
        }
        y = _mt[_mti++];
        y ^= y >> 11;
        y ^= (y << 7) & 0x9D2C5680u;
        y ^= (y << 15) & 0xEFC60000u;
        y ^= y >> 18;
        return y;
    }
}

internal sealed class TanakaArcGArchive()
    : ClassicFormat("archive.tanaka.arcg", "Tanaka Tatsuhiro ARCG", "Tanaka", ".arc", ".bmx", ".scb", ".vpk"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARCG"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x16 || l.MaxProbeBytes < 0x16) return false;
        if (!Magic(s, "ARCG"u8) || s.ReadUInt32LE(4) != 0x10000u) return false;
        int indexOffset = s.ReadInt32LE(8);
        if (indexOffset == 0)
            return Path.GetExtension(name).Equals(".bmx", StringComparison.OrdinalIgnoreCase);
        int indexSize = s.ReadInt32LE(0x0C);
        int count = s.ReadInt32LE(0x12);
        return indexOffset >= 0x16 && indexOffset < s.Length && indexSize > 0 &&
               indexSize <= l.MaxIndexBytes && indexOffset + (long)indexSize <= s.Length &&
               count > 0 && count <= l.MaxEntryCount;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Tanaka ARCG header.");

            int indexOffset = source.ReadInt32LE(8);
            int indexSize = source.ReadInt32LE(0x0C);
            int dirCount = source.ReadUInt16LE(0x10);
            int count = source.ReadInt32LE(0x12);
            int baseOffset = indexOffset;
            byte[] index;

            if (indexOffset == 0)
            {
                if (context.CompanionResolver is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "ARCG .bmx archive requires companion .bmi index.");
                string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
                string bmiName = Path.ChangeExtension(baseName, ".bmi");
                using var bmiSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, bmiName, context)
                    .ConfigureAwait(false);
                if (bmiSrc is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion index '{bmiName}'.");

                index = Bytes(bmiSrc, 0, bmiSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
                Require(index.Length >= 0x16, "Truncated ARCG .bmi index.");
                uint sig = U32(index, 0);
                string? passkey = ResolvePasskey(sig, context);
                if (passkey is null)
                    throw Protected(missing: true, "arcg_passkey");

                DecryptBmi(index, GetSeedFromString(passkey));
                Require(index.AsSpan(0, 4).SequenceEqual("ARCG"u8) && U32(index, 4) == 0x10000u,
                    "Invalid ARCG .bmi signature after decryption.");
                indexOffset = I32(index, 8);
                indexSize = I32(index, 0x0C);
                dirCount = U16(index, 0x10);
                count = I32(index, 0x12);
                baseOffset = 0;
            }
            else
            {
                Size(indexSize, context.Limits.MaxIndexBytes);
                Bounds(indexOffset, indexSize, source.Length);
                index = Bytes(source, indexOffset, indexSize, context.Limits.MaxIndexBytes, context.CancellationToken);
            }

            Size(count, context.Limits.MaxEntryCount);
            Require(count > 0 && indexSize >= 0 && indexSize <= index.Length, "Invalid ARCG index bounds.");
            int pos = indexOffset - baseOffset;
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);

            for (int j = 0; j < dirCount; j++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(pos >= 0 && pos < index.Length, "Truncated ARCG directory header.");
                int nameLen = index[pos];
                Require(nameLen >= 1 && pos + nameLen + 8 <= index.Length, "Invalid ARCG directory entry.");
                string dirName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 1, nameLen - 1));
                pos += nameLen;
                int dirOff = I32(index, pos) - baseOffset;
                int fileCount = I32(index, pos + 4);
                pos += 8;
                Require(dirOff >= 0 && dirOff <= index.Length && fileCount >= 0 && fileCount <= count,
                    "Invalid ARCG directory offset.");

                for (int i = 0; i < fileCount; i++)
                {
                    if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                    Require(dirOff >= 0 && dirOff < index.Length, "Truncated ARCG file entry.");
                    int fNameLen = index[dirOff];
                    Require(fNameLen >= 1 && dirOff + fNameLen + 8 <= index.Length, "Invalid ARCG filename length.");
                    string fileName = Wave7Batch4Helper.ReadCString(index.AsSpan(dirOff + 1, fNameLen - 1)).Replace('?', '？');
                    dirOff += fNameLen;
                    long entOff = U32(index, dirOff);
                    long entSize = U32(index, dirOff + 4);
                    dirOff += 8;
                    Bounds(entOff, entSize, source.Length);

                    string joined = string.IsNullOrEmpty(dirName) ? fileName : $"{dirName}/{fileName}";
                    Require(Wave6Batch4Helper.TryNormalizeRelativePath(joined, out string safePath),
                        "Invalid ARCG entry path.");
                    entries.Add(new Wave6Batch4Helper.SessionEntry(safePath, entOff, entSize, entSize));
                    Size(entries.Count, context.Limits.MaxEntryCount);
                }
            }
            Require(entries.Count > 0, "Empty ARCG archive.");
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private string? ResolvePasskey(uint signature, OperationContext c)
    {
        string? explicitKey = Key(c, "arcg_passkey");
        if (!string.IsNullOrWhiteSpace(explicitKey))
            return explicitKey;

        if (Wave6Schemes.TryGetScheme("ARCG", out var scheme) &&
            scheme.TryGetProperty("KnownKeys", out var known) &&
            known.ValueKind == JsonValueKind.Object)
        {
            if (known.TryGetProperty("$pairs", out var pairs) && pairs.ValueKind == JsonValueKind.Array)
            {
                foreach (var pair in pairs.EnumerateArray())
                {
                    if (pair.TryGetProperty("k", out var kEl) && pair.TryGetProperty("v", out var vEl) &&
                        vEl.ValueKind == JsonValueKind.String)
                    {
                        uint k = kEl.TryGetUInt32(out uint u) ? u : unchecked((uint)kEl.GetInt64());
                        if (k == signature) return vEl.GetString();
                    }
                }
            }
            else if (known.TryGetProperty(signature.ToString(System.Globalization.CultureInfo.InvariantCulture), out var val) &&
                     val.ValueKind == JsonValueKind.String)
            {
                return val.GetString();
            }
        }
        return null;
    }

    internal static uint GetSeedFromString(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase)) return 0;
        byte[] buf = Sjis.GetBytes(passphrase);
        int seed = unchecked((sbyte)buf[0]);
        for (int i = 1; i < buf.Length; i++)
            seed = unchecked(seed * (sbyte)buf[i]);
        return unchecked((uint)seed);
    }

    internal static void DecryptBmi(byte[] data, uint seed)
    {
        var mt = new ClassicMt19937(seed);
        int words = data.Length / 4;
        for (int i = 0; i < words; i++)
        {
            int p = i * 4;
            uint v = U32(data, p) ^ mt.Rand();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
        }
    }
}
