using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace GalForge.Engines.Tests.Classic;

public class CryptoEnginesWave1Tests
{
    private static async Task Check(IArchiveFormat format, string name, byte[] bytes, string path, byte[] expected,
        OperationContext? context = null)
    {
        context ??= Default;
        using var source = new MemoryBinarySource(bytes);
        Assert.True(format.Probe(name, source, context.Limits).IsMatch);
        var open = await format.OpenAsync(name, source, context);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var item in session.EnumerateEntriesAsync(context)) entries.Add(item);
        var entry = Assert.Single(entries);
        Assert.Equal(path, entry.NormalizedPath);
        using var slice = (await session.OpenEntrySourceAsync(entry.Id, context)).Value;
        using var stream = (await session.OpenEntryStreamAsync(entry.Id, context)).Value;
        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => source.ReadUInt8(0));
        Assert.Equal(expected, await slice.ReadAllBytesBoundedAsync(1024));
        var copy = new byte[expected.Length];
        await stream.ReadExactlyAsync(copy);
        Assert.Equal(expected, copy);
        Assert.Equal(-1, stream.ReadByte());
    }

    private static async Task Reject(IArchiveFormat format, string name, byte[] bytes, DiagnosticCode code,
        OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(bytes);
        var result = await format.OpenAsync(name, source, context ?? Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.Error?.Code);
        Assert.Equal(bytes[0], source.ReadUInt8(0));
    }

    private static byte[] Fuyin() =>
    [
        .. "FUYINPAK"u8, .. L(24), .. I(33), .. I(20),
        .. "abc"u8, .. "a.bmp\0"u8,
        .. I(27), .. I(6), .. I(24), .. I(3), .. I(3)
    ];

    [Fact]
    public async Task FuyinUsesByteLengthAndAbsoluteNameOffset()
    {
        byte[] bytes = Fuyin();
        var format = new FuyinPakArchiveFormat();
        using var source = new MemoryBinarySource(bytes);
        Assert.False(new MinoriPazArchiveFormat().Probe("bg.paz", source, Default.Limits).IsMatch);
        await Check(format, "bg.paz", bytes, "a.bmp", "abc"u8.ToArray());
        await Reject(format, "bg.paz", bytes[..^1], DiagnosticCode.MalformedData);
        await Reject(format, "bg.paz", bytes, DiagnosticCode.ResourceLimitExceeded,
            new() { Limits = Default.Limits with { MaxIndexBytes = 25 } });
        bytes[32] = 1;
        await Reject(format, "bg.paz", bytes, DiagnosticCode.MalformedData);
        bytes[32] = 0;
        bytes[41] = 25;
        await Reject(format, "bg.paz", bytes, DiagnosticCode.MalformedData);
    }

    private static byte[] Paz(byte[] body, int length, long offset = 36, bool packed = false) =>
    [
        .. I(32), .. I(1), .. "abc\0"u8, .. L(offset), .. I(6), .. I(length), .. I(length),
        .. I(packed ? 1 : 0), .. body
    ];

    private static void BlowfishEncryptLe(byte[] key, byte[] data)
    {
        var bf = new BlowfishEngine();
        bf.Init(true, new KeyParameter(key));
        byte[] tmpIn = new byte[8], tmpOut = new byte[8];
        for (int i = 0; i + 8 <= data.Length; i += 8)
        {
            uint xl = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i));
            uint xr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 4));
            BinaryPrimitives.WriteUInt32BigEndian(tmpIn.AsSpan(0), xl);
            BinaryPrimitives.WriteUInt32BigEndian(tmpIn.AsSpan(4), xr);
            bf.ProcessBlock(tmpIn, 0, tmpOut, 0);
            xl = BinaryPrimitives.ReadUInt32BigEndian(tmpOut.AsSpan(0));
            xr = BinaryPrimitives.ReadUInt32BigEndian(tmpOut.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i), xl);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i + 4), xr);
        }
    }

    private static void Rc4Xor(byte[] key, byte[] data, int skip)
    {
        byte[] s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (key[i % key.Length] + s[i] + j) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        int x = 0, y = 0;
        for (int i = 0; i < skip + data.Length; i++)
        {
            x = (x + 1) & 0xFF;
            byte a = s[x];
            y = (y + a) & 0xFF;
            byte b = s[y];
            s[x] = b; s[y] = a;
            if (i >= skip) data[i - skip] ^= s[(a + b) & 0xFF];
        }
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private sealed class Parts(Dictionary<string, MemoryBinarySource> files, CancellationTokenSource? cancel = null)
        : ICompanionResolver
    {
        public List<string> Calls { get; } = [];

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            Calls.Add(referencePath);
            cancel?.Cancel();
            return ValueTask.FromResult(files.TryGetValue(referencePath, out var part)
                ? Result<IBinarySource>.Ok(part)
                : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, referencePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    [Fact]
    public async Task PazSpansPartsAndRetainsOpenSlices()
    {
        var format = new MinoriPazArchiveFormat();
        byte[] bytes = Paz("ab"u8.ToArray(), 6);
        using var a = new MemoryBinarySource("cd"u8.ToArray());
        using var b = new MemoryBinarySource("ef"u8.ToArray());
        var resolver = new Parts(new() { ["bg.pazA"] = a, ["bg.pazB"] = b });
        using var probe = new MemoryBinarySource(bytes);
        Assert.False(format.Probe("bg.pazA", probe, Default.Limits).IsMatch);
        Assert.False(format.Probe("bg.dat", probe, Default.Limits).IsMatch);
        await Check(format, "folder/bg.paz", bytes, "abc", "abcdef"u8.ToArray(), Default.WithCompanionResolver(resolver));
        Assert.Equal(new[] { "bg.pazA", "bg.pazB" }, resolver.Calls);
        Assert.Throws<ObjectDisposedException>(() => a.ReadUInt8(0));
        Assert.Throws<ObjectDisposedException>(() => b.ReadUInt8(0));
    }

    [Fact]
    public async Task PazPackedEntryAcceptsZeroTailAndRejectsNonZeroOrBadAdler()
    {
        var format = new MinoriPazArchiveFormat();
        byte[] plain = "abcdef"u8.ToArray();

        // Valid 8-byte zero-padded zlib payload (matches real Minori PAZ st.paz behavior).
        byte[] paddedZlib = Z([.. plain, .. new byte[8]]);
        await Check(format, "st.paz", Paz(paddedZlib, paddedZlib.Length, packed: true), "abc", plain);

        // Non-zero trailing byte inside inflated padding must be rejected.
        byte[] nonZeroTail = Z([.. plain, 0, 0, 0, 0, 0, 0, 0, 1]);
        using (var s = new MemoryBinarySource(Paz(nonZeroTail, nonZeroTail.Length, packed: true)))
        {
            await using var session = (await format.OpenAsync("st.paz", s, Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error?.Code);
        }

        // 16-byte zero-padded zlib payload is accepted; 17-byte zero padding is rejected.
        byte[] padded16 = Z([.. plain, .. new byte[16]]);
        await Check(format, "st.paz", Paz(padded16, padded16.Length, packed: true), "abc", plain);
        byte[] padded17 = Z([.. plain, .. new byte[17]]);
        using (var s = new MemoryBinarySource(Paz(padded17, padded17.Length, packed: true)))
        {
            await using var session = (await format.OpenAsync("st.paz", s, Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error?.Code);
        }

        // Premature EOF (valid zlib stream shorter than declared original size) must be rejected.
        byte[] tooShort = Z("abc"u8.ToArray());
        using (var s = new MemoryBinarySource(Paz(tooShort, tooShort.Length, packed: true)))
        {
            await using var session = (await format.OpenAsync("st.paz", s, Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error?.Code);
        }

        // Corrupted or truncated Adler-32 trailer must be rejected.
        byte[] badAdler = paddedZlib.ToArray();
        badAdler[^1] ^= 0xFF;
        using (var s = new MemoryBinarySource(Paz(badAdler, badAdler.Length, packed: true)))
        {
            await using var session = (await format.OpenAsync("st.paz", s, Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error?.Code);
        }
        using (var s = new MemoryBinarySource(Paz(paddedZlib[..^1], paddedZlib.Length - 1, packed: true)))
        {
            await using var session = (await format.OpenAsync("st.paz", s, Default)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error?.Code);
        }
    }

    [Fact]
    public async Task PazDecryptsV2BlowfishRc4XorAndMultiVolumePadding()
    {
        byte[] idxKey = Encoding.ASCII.GetBytes("synthetic-index-key-1234567890ab");
        byte[] dataKey = Encoding.ASCII.GetBytes("synthetic-data-key-1234567890abc");
        const string pngPw = "TestPw12";
        const byte xorKey = 0x5A;
        byte[] payload = "SYNTHETIC_PNG_DATA"u8.ToArray(); // 18 bytes -> aligned 24 bytes
        int alignedLen = 24;

        byte[] entryKey = Encoding.ASCII.GetBytes($"a.png {payload.Length:X08} {pngPw}");
        int skip = (int)((Crc32(entryKey) >> 12) & 0xFF);
        byte[] encPayload = new byte[alignedLen];
        payload.CopyTo(encPayload, 0);
        Rc4Xor(entryKey, encPayload, skip);
        BlowfishEncryptLe(dataKey, encPayload);
        for (int i = 0; i < encPayload.Length; i++) encPayload[i] ^= xorKey;

        // Deliberately add 16 bytes of zero padding after the entry (as in Trinoline R18).
        byte[] rawIndex =
        [
            .. I(1), .. "a.png\0"u8, .. L(0x24 + 56), .. I(payload.Length), .. I(payload.Length),
            .. I(alignedLen), .. I(0), .. new byte[22]
        ];
        Assert.Equal(56, rawIndex.Length);
        BlowfishEncryptLe(idxKey, rawIndex);
        for (int i = 0; i < rawIndex.Length; i++) rawIndex[i] ^= xorKey;

        uint rawSize = (uint)rawIndex.Length ^ 0x5A5A5A5Au;
        byte[] primary = [.. "ef_f"u8, .. new byte[28], .. BitConverter.GetBytes(rawSize), .. rawIndex, .. encPayload[..10]];
        using var partA = new MemoryBinarySource(encPayload[10..]);

        string schemeJson = JsonSerializer.Serialize(new
        {
            version = 2,
            indexKey = Convert.ToHexString(idxKey),
            dataKey = Convert.ToHexString(dataKey),
            typeKeys = new Dictionary<string, string> { ["png"] = pngPw }
        });
        var context = With("paz_scheme", schemeJson).WithCompanionResolver(new Parts(new() { ["bg.pazA"] = partA }));
        await Check(new MinoriPazArchiveFormat(), "bg.paz", primary, "a.png", payload, context);
        Assert.Throws<ObjectDisposedException>(() => partA.ReadUInt8(0));
    }

    [Fact]
    public async Task PazMissingPartAndCancellationDisposeOnlyCompanions()
    {
        var format = new MinoriPazArchiveFormat();
        byte[] bytes = Paz("ab"u8.ToArray(), 6);
        using var a = new MemoryBinarySource("cd"u8.ToArray());
        await Reject(format, "bg.paz", bytes, DiagnosticCode.MissingCompanion,
            Default.WithCompanionResolver(new Parts(new() { ["bg.pazA"] = a })));
        Assert.Throws<ObjectDisposedException>(() => a.ReadUInt8(0));

        using var token = new CancellationTokenSource();
        using var source = new MemoryBinarySource(bytes);
        using var part = new MemoryBinarySource("cdef"u8.ToArray());
        var context = new OperationContext
        {
            CancellationToken = token.Token,
            CompanionResolver = new Parts(new() { ["bg.pazA"] = part }, token)
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => format.OpenAsync("bg.paz", source, context).AsTask());
        Assert.Throws<ObjectDisposedException>(() => part.ReadUInt8(0));
        Assert.Equal(bytes[0], source.ReadUInt8(0));
    }

    [Fact]
    public async Task SingleVolumePazValidatesRangesAndLimits()
    {
        var format = new MinoriPazArchiveFormat();
        byte[] data = "abcdef"u8.ToArray();
        byte[] packed = Z(data);
        await Check(format, "bg.paz", Paz(data, 6), "abc", data);
        await Check(format, "bg.paz", Paz(packed, packed.Length, packed: true), "abc", data);
        await Reject(format, "bg.paz", Paz(data, 6, long.MaxValue), DiagnosticCode.MalformedData);
        await Reject(format, "bg.paz", Paz(data, 6, 35), DiagnosticCode.MalformedData);
        await Reject(format, "bg.paz", Paz(data, 6), DiagnosticCode.ResourceLimitExceeded,
            new() { Limits = Default.Limits with { MaxEntryCount = 0 } });
    }

    private static byte[] Libp()
    {
        byte[] bytes = new byte[1027];
        "LIBP"u8.CopyTo(bytes);
        bytes[4] = 3;
        bytes[8] = 1;
        bytes[40] = 1;
        bytes[44] = 1;
        "dir"u8.CopyTo(bytes.AsSpan(48));
        bytes[72] = 2;
        bytes[76] = 1;
        "x.txt"u8.CopyTo(bytes.AsSpan(80));
        bytes[102] = 1;
        bytes[108] = 3;
        "abc"u8.CopyTo(bytes.AsSpan(1024));
        return bytes;
    }

    private static byte[] EncryptMalieCamellia(byte[] key16, byte[] plain)
    {
        Assert.Equal(0, plain.Length % 16);
        var engine = new CamelliaEngine();
        engine.Init(true, new KeyParameter(key16));
        byte[] outBuf = new byte[plain.Length];
        byte[] enc = new byte[16];
        for (int off = 0; off < plain.Length; off += 16)
        {
            engine.ProcessBlock(plain, off, enc, 0);
            int roll = ((off >> 4) & 0x0F) + 16;
            uint s0 = BitOperations.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(enc.AsSpan(0)), roll);
            uint s1 = BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(enc.AsSpan(4)), roll);
            uint s2 = BitOperations.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(enc.AsSpan(8)), roll);
            uint s3 = BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(enc.AsSpan(12)), roll);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(off), s0);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(off + 4), s1);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(off + 8), s2);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(off + 12), s3);
        }
        return outBuf;
    }

    [Fact]
    public async Task LibpWalksDirectoriesAndRejectsCyclesAndOutOfRangeFiles()
    {
        var format = new MalieLibpArchiveFormat();
        byte[] bytes = Libp();
        await Check(format, "data2.dat", bytes, "dir/x.txt", "abc"u8.ToArray());
        await Reject(format, "data2.dat", bytes[..^1], DiagnosticCode.MalformedData);
        await Reject(format, "data2.dat", bytes, DiagnosticCode.ResourceLimitExceeded,
            new() { Limits = Default.Limits with { MaxIndexBytes = 99 } });
        bytes[72] = 1;
        await Reject(format, "data2.dat", bytes, DiagnosticCode.MalformedData);
        bytes[72] = 2;
        bytes[104] = 1;
        await Reject(format, "data2.dat", bytes, DiagnosticCode.MalformedData);
        bytes[104] = 0;
        bytes[112] = 0xff;
        await Reject(format, "data2.dat", bytes, DiagnosticCode.MalformedData);
    }

    [Fact]
    public async Task LibpDecryptsCamelliaEncryptedArchiveWithBlockRoll()
    {
        byte[] key = Convert.FromHexString("0123456789abcdeffedcba9876543210");
        byte[] plain = new byte[1040];
        Libp().CopyTo(plain, 0);
        byte[] encrypted = EncryptMalieCamellia(key, plain);
        var format = new MalieLibpArchiveFormat();
        using var source = new MemoryBinarySource(encrypted);
        var open = await format.OpenAsync("data.dat", source, With("malie_key", Convert.ToHexString(key)));
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal("dir/x.txt", entry.NormalizedPath);
        using var data = (await session.OpenEntrySourceAsync(entry.Id, Default)).Value;
        Assert.Equal("abc"u8.ToArray(), await data.ReadAllBytesBoundedAsync(64));
    }

    private static async Task CheckOpenOnly(IArchiveFormat format, string name, byte[] bytes, string path,
        byte[] expected, OperationContext? context = null)
    {
        context ??= Default;
        using var source = new MemoryBinarySource(bytes);
        var open = await format.OpenAsync(name, source, context);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var item in session.EnumerateEntriesAsync(context)) entries.Add(item);
        var entry = Assert.Single(entries);
        Assert.Equal(path, entry.NormalizedPath);
        using var slice = (await session.OpenEntrySourceAsync(entry.Id, context)).Value;
        Assert.Equal(expected, await slice.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task LibpDecrypts4096AlignedArchiveWithExplicitKeyAndAlignOverride()
    {
        byte[] key = Convert.FromHexString("0123456789abcdeffedcba9876543210");
        byte[] plain4096 = new byte[4112];
        byte[] baseLibp = Libp();
        baseLibp.AsSpan(0, 116).CopyTo(plain4096);
        "abc"u8.CopyTo(plain4096.AsSpan(4096));
        byte[] enc4096 = EncryptMalieCamellia(key, plain4096);

        var format = new MalieLibpArchiveFormat();
        await CheckOpenOnly(format, "data.dat", enc4096, "dir/x.txt", "abc"u8.ToArray(), With("malie_key", Convert.ToHexString(key)));

        var keys4096 = new DictionaryKeyMaterialProvider();
        keys4096.Set("malie_key", Convert.ToHexString(key));
        keys4096.Set("malie_align", "4096");
        await CheckOpenOnly(format, "data.dat", enc4096, "dir/x.txt", "abc"u8.ToArray(), new OperationContext { Keys = keys4096 });

        var keys1024 = new DictionaryKeyMaterialProvider();
        keys1024.Set("malie_key", Convert.ToHexString(key));
        keys1024.Set("malie_align", "1024");
        await CheckOpenOnly(format, "data.dat", enc4096, "dir/x.txt", [0, 0, 0], new OperationContext { Keys = keys1024 });

        var badAlign = new DictionaryKeyMaterialProvider();
        badAlign.Set("malie_key", Convert.ToHexString(key));
        badAlign.Set("malie_align", "2048");
        await Reject(format, "data.dat", enc4096, DiagnosticCode.MalformedData, new OperationContext { Keys = badAlign });

        byte[] plain1024 = new byte[1040];
        baseLibp.CopyTo(plain1024, 0);
        byte[] enc1024 = EncryptMalieCamellia(key, plain1024);
        await CheckOpenOnly(format, "data.dat", enc1024, "dir/x.txt", "abc"u8.ToArray(), With("malie_key", Convert.ToHexString(key)));
        await Reject(format, "data.dat", enc1024, DiagnosticCode.MalformedData, new OperationContext { Keys = keys4096 });
    }

    private static byte[] PazNamed(string entryName, byte[] body)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName + "\0");
        int rawIndexSize = 4 + nameBytes.Length + 24;
        int indexSize = (rawIndexSize + 7) & ~7;
        byte[] pad = new byte[indexSize - rawIndexSize];
        long dataOffset = 4L + indexSize;
        return [.. I(indexSize), .. I(1), .. nameBytes, .. L(dataOffset), .. I(body.Length), .. I(body.Length),
            .. I(body.Length), .. I(0), .. pad, .. body];
    }

    [Fact]
    public async Task PazAndQlieRejectUnsafeEntryPathsAndAllowNestedRelativePaths()
    {
        byte[] payload = "ok!"u8.ToArray();
        var paz = new MinoriPazArchiveFormat();
        await Check(paz, "bg.paz", PazNamed("topmenu/TopMenuC3.png", payload), "topmenu/TopMenuC3.png", payload);
        foreach (string unsafePath in new[] { "../evil.txt", "/abs.txt", "\\abs.txt", "C:\\evil.txt", "a/../b.txt", "a\\..\\b.txt" })
            await Reject(paz, "bg.paz", PazNamed(unsafePath, payload), DiagnosticCode.MalformedData);

        var qlie = new QliePackArchiveFormat();
        await Check(qlie, "data.pack", Pack("3.1", payload, "system/etc/game.dat"), "system/etc/game.dat", payload);
        foreach (string unsafePath in new[] { "../evil.txt", "/abs.txt", "\\abs.txt", "C:\\evil.txt", "a/../b.txt", "a\\..\\b.txt", "a\0b.txt" })
            await Reject(qlie, "data.pack", Pack("3.1", payload, unsafePath), DiagnosticCode.MalformedData);
    }

    private static byte[] EncodeQlieName(string name, string version, uint arcKey, bool hash)
    {
        if (version == "3.1")
        {
            byte[] raw = Encoding.Unicode.GetBytes(name);
            int cc = name.Length;
            int h = ((cc * cc) ^ cc ^ 0x3E13 ^ (int)(arcKey >> 16) ^ (int)arcKey) & 0xFFFF;
            int key = h;
            for (int i = 0; i < cc; i++)
            {
                key = unchecked(h + i + 8 * key);
                raw[i * 2] ^= (byte)key;
                raw[i * 2 + 1] ^= (byte)(key >> 8);
            }
            return raw;
        }
        else
        {
            byte[] raw = Encoding.ASCII.GetBytes(name);
            int nameKey = version is "1.0" or "2.0" ? 0xC4 : (int)arcKey;
            int key = version == "1.0" && !hash ? (nameKey ^ 0x3E) : raw.Length + (nameKey ^ 0x3E);
            for (int k = 0; k < raw.Length; k++)
                raw[k] ^= (byte)(((k + 1) ^ key) + k + 1);
            return raw;
        }
    }

    private static byte[] Pack(string version, byte[] data, string entryName = "a.bin", int protection = 0,
        bool packed = false, bool hash = true, uint unpacked = 3)
    {
        byte[] encName = EncodeQlieName(entryName, version, arcKey: 0, hash);
        ushort units = (ushort)entryName.Length;
        return
        [
            .. data, .. BitConverter.GetBytes(units), .. encName,
            .. L(0), .. I(data.Length), .. I((int)unpacked), .. I(packed ? 1 : 0), .. I(protection),
            .. (hash ? I(0) : Array.Empty<byte>()), .. "FilePackVer"u8, .. Encoding.ASCII.GetBytes(version), 0, 0,
            .. I(1), .. L(data.Length)
        ];
    }

    [Theory]
    [InlineData("1.0", false)]
    [InlineData("1.0", true)]
    [InlineData("2.0", true)]
    [InlineData("3.0", true)]
    [InlineData("3.1", true)]
    public async Task QlieReadsUnprotectedEntriesAndChecksFooter(string version, bool hash)
    {
        var format = new QliePackArchiveFormat();
        byte[] data = "abc"u8.ToArray();
        byte[] bytes = Pack(version, data, "a.bin", hash: hash);
        await Check(format, "data.pack", bytes, "a.bin", data);
        await Reject(format, "data.pack", bytes[..^1], DiagnosticCode.MalformedData);
        await Reject(format, "data.pack", bytes, DiagnosticCode.ResourceLimitExceeded,
            new() { Limits = Default.Limits with { MaxIndexBytes = 10 } });
        bytes[^1] = 0x80;
        await Reject(format, "data.pack", bytes, DiagnosticCode.MalformedData);
    }

    [Fact]
    public async Task QlieBytePairsAndV31EncryptionAndKeyFileDisposal()
    {
        var format = new QliePackArchiveFormat();
        // The first pair expands symbol 0 to "ab". The next symbol is a literal.
        byte[] compressed = [0x31, 0x50, 0x43, 0xff, .. I(1), .. I(3), 0, 97, 98, 255, 129, 253, 2, 0, 0, 99];
        await Check(format, "data.pack", Pack("3.1", compressed, "a.bin", packed: true), "a.bin", "abc"u8.ToArray());
        compressed[14] = 0;
        using var invalid = new MemoryBinarySource(Pack("3.1", compressed, "a.bin", packed: true));
        await using var broken = (await format.OpenAsync("data.pack", invalid, Default)).Value;
        Assert.Equal(DiagnosticCode.MalformedData, (await broken.OpenEntrySourceAsync(new(0), Default)).Error?.Code);

        // Encrypt a v3.1 method-1 payload ("ABCDEFGH") using arcKey = 0 (pack < 0x41C).
        const string name = "sec.bin";
        byte[] plain = "ABCDEFGH"u8.ToArray();
        byte[] enc = (byte[])plain.Clone();
        QlieV31EncryptMethod1(enc, name, arcKey: 0);
        using var keyFile = new MemoryBinarySource(new byte[16]);
        var resolver = new Parts(new() { ["key.fkey"] = keyFile });
        await Check(format, "data.pack", Pack("3.1", enc, name, protection: 1, unpacked: 8), name, plain,
            Default.WithCompanionResolver(resolver));
        Assert.Throws<ObjectDisposedException>(() => keyFile.ReadUInt8(0));
    }

    [Fact]
    public async Task QlieV31ReadsEmbeddedPackKeyfileWithoutExternalKey()
    {
        var format = new QliePackArchiveFormat();
        byte[] keyFile = new byte[256];
        "KeyFile ver1.0"u8.CopyTo(keyFile);
        for (int i = 16; i < keyFile.Length; i++)
            keyFile[i] = (byte)(i * 37 + 11);
        const string keyName = "pack_keyfile_test.key";
        const string entryName = "sec.bin";
        byte[] plain = "ABCDEFGH"u8.ToArray();
        byte[] keyCipher = (byte[])keyFile.Clone();
        QlieV31EncryptMethod1(keyCipher, keyName, arcKey: 0);
        byte[] payloadCipher = (byte[])plain.Clone();
        QlieV31EncryptMethod2(payloadCipher, entryName, keyFile, arcKey: 0);

        static byte[] Entry(string name, long offset, int size, int protection) =>
        [
            .. BitConverter.GetBytes((ushort)name.Length),
            .. EncodeQlieName(name, "3.1", arcKey: 0, hash: true),
            .. L(offset), .. I(size), .. I(size), .. I(0), .. I(protection), .. I(0)
        ];
        byte[] index =
        [
            .. Entry(keyName, 0, keyCipher.Length, 1),
            .. Entry(entryName, keyCipher.Length, payloadCipher.Length, 2)
        ];
        long indexOffset = keyCipher.Length + payloadCipher.Length;
        byte[] archive =
        [
            .. keyCipher, .. payloadCipher, .. index,
            .. "FilePackVer"u8, .. "3.1"u8, 0, 0,
            .. I(2), .. L(indexOffset)
        ];

        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync("data.pack", source, Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(Default))
            entries.Add(entry);
        Assert.Equal(2, entries.Count);
        ArchiveEntry payload = Assert.Single(entries, e => e.NormalizedPath == entryName);
        var read = await session.OpenEntrySourceAsync(payload.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var data = read.Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1024));
    }

    private static void QlieV31EncryptMethod2(byte[] data, string name, byte[] keyFile, uint arcKey)
    {
        uint len = (uint)data.Length;
        uint hash = 0x86F7E2u, seed = 0x4437F1u;
        for (int i = 0; i < name.Length; i++)
        {
            hash = unchecked(hash + ((uint)name[i] << (i & 7)));
            seed ^= hash;
        }
        seed = unchecked(13u * ((seed + (arcKey ^ (13u * (len & 0xFFFFFFu) + len + hash + (hash ^ len ^ 0x56E213u)))) & 0xFFFFFFu));
        uint[] table = new uint[0x20];
        for (int i = 0; i < table.Length; i++)
        {
            ulong x = 0x8A77F473ul * (seed ^ 0x8A77F473u);
            seed = unchecked((uint)(x >> 32) + (uint)x);
            table[i] = seed;
        }
        byte[] keyData = new byte[0x400];
        for (int i = 0; i < 0x100; i++)
        {
            int v = (i % 3 != 0) ? (i + 7) * -(i + 3) : (i + 7) * (i + 3);
            BinaryPrimitives.WriteInt32LittleEndian(keyData.AsSpan(i * 4), v);
        }
        if (keyFile.Length >= 128)
        {
            int k = keyFile[49] % 73 + 128;
            int l = keyFile[79] % 7 + 7;
            for (int i = 0; i < keyData.Length; i++)
            {
                k = (k + l) % keyFile.Length;
                keyData[i] ^= keyFile[k];
            }
        }
        int cursor = (8 * ((int)table[8] & 0xD)) & 0x7F;
        ulong hash64 = table[6] | ((ulong)table[7] << 32);
        for (int i = 0; i + 8 <= data.Length; i += 8)
        {
            int ti = 2 * (cursor & 0xF);
            ulong t = (table[ti] | ((ulong)table[ti + 1] << 32))
                ^ BinaryPrimitives.ReadUInt64LittleEndian(keyData.AsSpan(8 * cursor));
            hash64 = PAddD(hash64 ^ t, t);
            ulong d = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i));
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(i), d ^ hash64);
            hash64 = PAddB(hash64, d) ^ d;
            hash64 = PAddW(PSllD(hash64, 1), d);
            cursor = (cursor + 1) & 0x7F;
        }
    }

    private static void QlieV31EncryptMethod1(byte[] data, string name, uint arcKey)
    {
        uint len = (uint)data.Length;
        uint h = 0x85F532u, seed = 0x33F641u;
        for (int i = 0; i < name.Length; i++)
        {
            h = unchecked(h + ((uint)name[i] << (i & 7)));
            seed ^= h;
        }
        seed = unchecked(9u * ((seed + (arcKey ^ (7u * (len & 0xFFFFFFu) + len + h + (h ^ len ^ 0x8F32DCu)))) & 0xFFFFFFu));
        uint[] table = new uint[0x20];
        for (int i = 0; i < table.Length; i++)
        {
            ulong x = 0x8DF21431ul * (seed ^ 0x8DF21431u);
            seed = unchecked((uint)(x >> 32) + (uint)x);
            table[i] = seed;
        }
        uint k = 2u * (table[0xD] & 0xFu);
        ulong hash64 = table[6] | ((ulong)table[7] << 32);
        for (int i = 0; i + 8 <= data.Length; i += 8)
        {
            ulong t = table[k] | ((ulong)table[k + 1] << 32);
            hash64 = PAddD(hash64 ^ t, t);
            ulong d = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i));
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(i), d ^ hash64);
            hash64 = PAddB(hash64, d) ^ d;
            hash64 = PAddW(PSllD(hash64, 1), d);
            k = (k + 2) & 0x1Fu;
        }
    }

    private static ulong PAddB(ulong a, ulong b)
    {
        ulong r = 0;
        for (int s = 0; s < 64; s += 8) r |= ((((a >> s) & 0xFF) + ((b >> s) & 0xFF)) & 0xFF) << s;
        return r;
    }
    private static ulong PAddW(ulong a, ulong b)
    {
        ulong r = 0;
        for (int s = 0; s < 64; s += 16) r |= ((((a >> s) & 0xFFFF) + ((b >> s) & 0xFFFF)) & 0xFFFF) << s;
        return r;
    }
    private static ulong PAddD(ulong a, ulong b) =>
        unchecked((uint)a + (uint)b) | ((ulong)unchecked((uint)(a >> 32) + (uint)(b >> 32)) << 32);
    private static ulong PSllD(ulong a, int n) =>
        ((uint)a << n) | ((ulong)((uint)(a >> 32) << n) << 32);

    [Fact]
    public async Task RecognizedProtectedHeadersNeverOpenAsPlainDirectories()
    {
        byte[] paz = [.. "ef_f"u8, .. new byte[60]];
        byte[] libp = [0x08, 0x0e, 0x7d, 0x2d, 0x2e, .. new byte[59]];
        await Reject(new MinoriPazArchiveFormat(), "bg.paz", paz, DiagnosticCode.KeyRequired);
        await Reject(new MalieLibpArchiveFormat(), "data.dat", libp, DiagnosticCode.KeyRequired);
    }

    [Fact]
    public async Task AcvRecognizesSignatureAndRejectsTruncation()
    {
        var format = new MiraiAcvArchiveFormat();
        byte[] bytes = [.. "ACV1"u8, .. new byte[25]];
        using var source = new MemoryBinarySource(bytes);
        Assert.True(format.Probe("arc0.dat", source, Default.Limits).IsProtected);
        await Reject(format, "arc0.dat", bytes, DiagnosticCode.ProtectedResource);
        await Reject(format, "arc0.dat", bytes[..8], DiagnosticCode.MalformedData);
        using var unknown = new MemoryBinarySource(new byte[64]);
        Assert.False(format.Probe("arc0.dat", unknown, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task AcvDecryptsPackedAndFileListEntries()
    {
        const uint acvKey = 0x8B6A4E5Fu;
        const ulong masterKey = 0x1122334455667788ul;
        byte[] plainPacked = "hello acv1 packed world!"u8.ToArray();
        byte[] compressed = Z(plainPacked);
        ulong hash1 = 0x0102030405060708ul;
        uint key1 = unchecked((uint)(hash1 ^ masterKey));
        for (int i = 0; i + 4 <= compressed.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(compressed.AsSpan(i),
                BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(i)) ^ key1);

        const string rawFileName = "voice/a.ogg";
        byte[] nameBytes = Encoding.ASCII.GetBytes(rawFileName);
        ulong hash2 = MiraiAcvArchiveFormat.ComputeCrc64(nameBytes);
        byte[] plainRaw = "OggS_TEST_DATA!!"u8.ToArray();
        byte[] encRaw = (byte[])plainRaw.Clone();
        int blockLen = encRaw.Length / nameBytes.Length;
        int n = 0;
        for (int i = 0; i < nameBytes.Length - 1; i++)
            for (int j = 0; j < blockLen; j++)
                encRaw[n++] ^= nameBytes[i];

        uint off1 = 8 + 21 * 2;
        uint off2 = off1 + (uint)compressed.Length;
        byte[] archive =
        [
            .. "ACV1"u8,
            .. BitConverter.GetBytes(2u ^ acvKey),
            // Entry 0: packed (flags = 6), masterKey XORed
            .. BitConverter.GetBytes(hash1), (byte)(6 ^ (byte)hash1),
            .. BitConverter.GetBytes(off1 ^ (uint)hash1 ^ acvKey),
            .. BitConverter.GetBytes((uint)compressed.Length ^ (uint)hash1),
            .. BitConverter.GetBytes((uint)plainPacked.Length ^ (uint)hash1),
            // Entry 1: unpacked (flags = 1), name-byte masked
            .. BitConverter.GetBytes(hash2), (byte)(1 ^ (byte)hash2),
            .. BitConverter.GetBytes((off2 ^ nameBytes[nameBytes.Length >> 1]) ^ (uint)hash2 ^ acvKey),
            .. BitConverter.GetBytes(((uint)encRaw.Length ^ nameBytes[nameBytes.Length >> 2]) ^ (uint)hash2),
            .. BitConverter.GetBytes(((uint)encRaw.Length ^ nameBytes[nameBytes.Length >> 3]) ^ (uint)hash2),
            .. compressed,
            .. encRaw
        ];

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("acv_key", masterKey.ToString("X16"));
        keys.Set("acv_filelist", rawFileName);
        var ctx = new OperationContext { Keys = keys };

        var format = new MiraiAcvArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync("arc0.dat", source, ctx);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
        Assert.Equal(2, entries.Count);
        using var s0 = (await session.OpenEntrySourceAsync(entries[0].Id, ctx)).Value;
        using var s1 = (await session.OpenEntrySourceAsync(entries[1].Id, ctx)).Value;
        Assert.Equal(plainPacked, await s0.ReadAllBytesBoundedAsync(1024));
        Assert.Equal(rawFileName, entries[1].NormalizedPath);
        Assert.Equal(plainRaw, await s1.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task AcvRejectsTruncatedAndCorruptZlibAndEnforcesMemoryBudget()
    {
        const uint acvKey = 0x8B6A4E5Fu;
        const ulong masterKey = 0x1122334455667788ul;
        const ulong hash = 0x0102030405060708ul;
        uint xorKey = unchecked((uint)(hash ^ masterKey));
        byte[] plain = "hello acv1 packed world!"u8.ToArray();
        byte[] goodZlib = Z(plain);

        static byte[] BuildAcvPacked(byte[] rawZlib, ulong h, uint xk, uint unpackedLen)
        {
            byte[] buf = rawZlib.ToArray();
            for (int i = 0; i + 4 <= buf.Length; i += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i),
                    BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i)) ^ xk);
            uint off = 8 + 21;
            return
            [
                .. "ACV1"u8,
                .. BitConverter.GetBytes(1u ^ acvKey),
                .. BitConverter.GetBytes(h), (byte)(6 ^ (byte)h),
                .. BitConverter.GetBytes(off ^ (uint)h ^ acvKey),
                .. BitConverter.GetBytes((uint)buf.Length ^ (uint)h),
                .. BitConverter.GetBytes(unpackedLen ^ (uint)h),
                .. buf
            ];
        }

        var format = new MiraiAcvArchiveFormat();
        var ctx = With("acv_key", masterKey.ToString("X16"));

        using (var s = new MemoryBinarySource(BuildAcvPacked(goodZlib[..^1], hash, xorKey, (uint)plain.Length)))
        {
            await using var session = (await format.OpenAsync("arc0.dat", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }

        byte[] badAdler = goodZlib.ToArray();
        badAdler[^1] ^= 0xFF;
        using (var s = new MemoryBinarySource(BuildAcvPacked(badAdler, hash, xorKey, (uint)plain.Length)))
        {
            await using var session = (await format.OpenAsync("arc0.dat", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }

        using (var s = new MemoryBinarySource(BuildAcvPacked(goodZlib, hash, xorKey, (uint)plain.Length)))
        {
            await using var session = (await format.OpenAsync("arc0.dat", s, ctx)).Value;
            var tightKeys = new DictionaryKeyMaterialProvider();
            tightKeys.Set("acv_key", masterKey.ToString("X16"));
            var tightCtx = new OperationContext
            {
                Keys = tightKeys,
                Limits = Default.Limits with { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = plain.Length - 1 }
            };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(0), tightCtx)).Error?.Code);
        }
    }
}
