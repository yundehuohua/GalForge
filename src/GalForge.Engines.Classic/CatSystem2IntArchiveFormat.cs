using System.Numerics;

namespace GalForge.Engines.Classic;

/// <summary>
/// CatSystem2 KIF INT archive. Protected archives use a Blowfish key derived from the
/// v_code2 passphrase. When no explicit key is supplied, the passphrase is recovered from
/// sibling executable V_CODE2 resources (or the public GARbro-Mod known-passphrase table)
/// and validated against the TOC before use.
/// </summary>
public sealed class CatSystem2IntArchiveFormat()
    : ClassicFormat("archive.catsystem2.int", "KIF INT", "CatSystem2", ".int"), IArchiveFormat
{
    private const int TocEntrySize = 72;

    private sealed record Item(string Path, long Offset, long Size, Func<OperationContext, byte[]>? Decode);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("KIF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 8 && Magic(s, "KIF\0"u8);

    protected override bool HasProtection(string name, IBinarySource source) =>
        Magic(source, "__key__.dat\0"u8, 8);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid archive signature or index.");

            int count = Size(source.ReadUInt32LE(4), context.Limits.MaxEntryCount);
            long tocLength = checked((long)count * TocEntrySize);
            byte[] toc = Bytes(source, 8, tocLength, context.Limits.MaxIndexBytes);

            int marker = -1;
            for (int i = 0; i < count; i++)
            {
                if (!toc.AsSpan(i * TocEntrySize, 12).SequenceEqual("__key__.dat\0"u8)) continue;
                Require(marker < 0, "Multiple KIF key markers.");
                marker = i;
            }

            KifBlowfish? cipher = null;
            uint seed = 0;
            string? keySource = null;
            if (marker >= 0)
            {
                string code;
                string? explicitCode = Key(context, "v_code2");
                if (explicitCode is not null)
                {
                    if (string.IsNullOrWhiteSpace(explicitCode)) throw Protected(false, "v_code2");
                    if (!CatSystem2KeyRecovery.ValidateCandidate(toc, count, marker, explicitCode, source.Length))
                        throw Protected(false, "v_code2");
                    code = explicitCode;
                    keySource = "explicit";
                }
                else
                {
                    var recovered = await CatSystem2KeyRecovery.RecoverAsync(
                        source, toc, count, marker, context).ConfigureAwait(false);
                    if (recovered is null) throw Protected(true, "v_code2");
                    code = recovered.Passphrase;
                    keySource = recovered.Source;
                }

                seed = CatSystem2KeyRecovery.SeedFromPassphrase(code);
                cipher = new KifBlowfish(CatSystem2KeyRecovery.FirstRandom(U32(toc, marker * TocEntrySize + 68)));
            }

            var items = new List<Item>(Math.Max(0, count - (marker >= 0 ? 1 : 0)));
            for (int i = 0; i < count; i++)
            {
                if (i == marker) continue;
                int p = i * TocEntrySize;
                if (cipher is not null)
                {
                    uint r = CatSystem2KeyRecovery.FirstRandom(unchecked(seed + (uint)i));
                    CatSystem2KeyRecovery.DecipherName(toc.AsSpan(p, 64), r);
                    BinaryPrimitives.WriteUInt32LittleEndian(
                        toc.AsSpan(p + 64), unchecked(U32(toc, p + 64) + (uint)i));
                    cipher.Decrypt(toc.AsSpan(p + 64, 8));
                }

                long pos = U32(toc, p + 64), length = U32(toc, p + 68);
                if (cipher is not null && (pos < 8L + toc.Length || pos + length > source.Length))
                    throw Protected(false, "v_code2");
                Require(pos >= 8L + toc.Length);
                Bounds(pos, length, source.Length);

                var entryCipher = cipher;
                items.Add(new Item(Name(toc.AsSpan(p, 64)), pos, length, entryCipher is null ? null : ctx =>
                {
                    var data = Bytes(source, pos, length, ctx.Limits.MaxMemoryCacheBytes);
                    entryCipher.Decrypt(data);
                    return data;
                }));
            }

            Require(items.Count != 0, "Empty archive.");
            return Result<IArchiveSession>.Ok(new Cat2Session(this, virtualName, source, items, keySource));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private sealed class Cat2Session(
        CatSystem2IntArchiveFormat format,
        string name,
        IBinarySource source,
        List<Item> entries,
        string? keySource) : IArchiveSession
    {
        private int _disposed;

        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = keySource is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["keySource"] = keySource };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.Path,
                    item.Path.Replace('\\', '/'),
                    item.Size,
                    item.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if (item.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");

                IBinarySource result = item.Decode is null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (UnauthorizedAccessException e)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, name));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, name));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}

// Blowfish with little-endian input/output words as used in KIF and GARbro-Mod.
internal sealed class KifBlowfish
{
    private static readonly uint[] Initial = PiWords();
    private readonly uint[] _state = (uint[])Initial.Clone();

    public KifBlowfish(uint key)
    {
        Span<byte> keyBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        Initialize(keyBytes);
    }

    public KifBlowfish(ReadOnlySpan<byte> key)
    {
        Initialize(key);
    }

    private void Initialize(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty) throw new ArgumentException("Blowfish key must not be empty.", nameof(key));
        int j = 0;
        for (int i = 0; i < 18; i++)
        {
            uint word = 0;
            for (int k = 0; k < 4; k++)
            {
                word = (word << 8) | key[j];
                if (++j >= key.Length) j = 0;
            }
            _state[i] ^= word;
        }

        uint a = 0, b = 0;
        for (int i = 0; i < _state.Length; i += 2)
        {
            (a, b) = Block(a, b, false);
            _state[i] = a;
            _state[i + 1] = b;
        }
    }

    private (uint, uint) Block(uint a, uint b, bool reverse)
    {
        int p = reverse ? 17 : 0, step = reverse ? -1 : 1;
        for (int i = 0; i < 16; i++, p += step)
        {
            a ^= _state[p];
            uint f = _state[18 + (a >> 24)] + _state[274 + ((a >> 16) & 255)];
            f = (f ^ _state[530 + ((a >> 8) & 255)]) + _state[786 + (a & 255)];
            (a, b) = (b ^ f, a);
        }
        return (b ^ _state[p + step], a ^ _state[p]);
    }

    public void Decrypt(Span<byte> data)
    {
        while (data.Length >= 8)
        {
            var (left, right) = Block(U32(data, 0), U32(data, 4), true);
            BinaryPrimitives.WriteUInt32LittleEndian(data, left);
            BinaryPrimitives.WriteUInt32LittleEndian(data[4..], right);
            data = data[8..];
        }
    }

    internal void Encrypt(Span<byte> data)
    {
        while (data.Length >= 8)
        {
            var (left, right) = Block(U32(data, 0), U32(data, 4), false);
            BinaryPrimitives.WriteUInt32LittleEndian(data, left);
            BinaryPrimitives.WriteUInt32LittleEndian(data[4..], right);
            data = data[8..];
        }
    }

    // Compute the standard P/S constants once via Machin's formula, with 64 guard bits.
    private static uint[] PiWords()
    {
        uint[] words = new uint[18 + 1024];
        var scale = BigInteger.One << (words.Length * 32 + 64);
        BigInteger Atan(int q)
        {
            BigInteger sum = 0, power = scale / q;
            for (int n = 1; power != 0; n += 2, power /= -q * q) sum += power / n;
            return sum;
        }
        BigInteger digits = (16 * Atan(5) - 4 * Atan(239)) >> 64;
        for (int i = words.Length - 1; i >= 0; i--, digits >>= 32)
            words[i] = (uint)(digits & uint.MaxValue);
        return words;
    }
}
