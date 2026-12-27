using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using GalForge.Core.Catalog;
using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed class Hxv4RecoveryTests
{
    private static readonly byte[] SyntheticParameters =
        Convert.FromHexString("00010203040506070001020304050102000134127856");

    [Fact]
    public void Hxv4KdfMatchesSyntheticReferenceVector()
    {
        Assert.True(Hxv4Crypto.IsValidParameterBytes(SyntheticParameters));

        const string warning = "Warning! synthetic author rights.";
        const string prefix = "Synthetic Bootstrap (C) Test.";
        Hxv4DerivedShared shared = Hxv4Crypto.DeriveShared(SyntheticParameters, warning, prefix);
        Assert.Equal(
            "354bb298eaeb75f75ab6df8d841048d55521bee04f3dd693b05cbc927066aa6a",
            Convert.ToHexString(shared.Key).ToLowerInvariant());
        Assert.Equal(
            "58aec2a530568ea05441a827570ec3e4b1acd53f954306f1",
            Convert.ToHexString(shared.Nonce1).ToLowerInvariant());

        byte[] unique = Encoding.Unicode.GetBytes("{SyntheticUnique}");
        byte[] seed = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] nonce0 = Hxv4Crypto.DeriveNonce0(unique, seed);
        Assert.Equal(
            "cc5306ef36018797a6227da78d6a9b1dff9648ee4d40f089",
            Convert.ToHexString(nonce0).ToLowerInvariant());

        uint holderLow = BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(0, 4));
        uint holderHigh = BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(4, 4));
        Assert.Equal(0xEF0653CCu, holderLow);
        Assert.Equal(0x97870136u, holderHigh);

        uint[] table = Hxv4Crypto.DeriveControlTable(SyntheticParameters, shared.Material);
        Assert.Equal(Hxv4Crypto.ControlWordCount, table.Length);
        Assert.Contains(table, word => word != 0);

        var manager = new Hxv4NativeFilterManager(SyntheticParameters, table, holderLow, holderHigh);
        byte[] plain = Enumerable.Range(0, 4096).Select(index => (byte)(index * 37)).ToArray();
        byte[] encrypted = (byte[])plain.Clone();
        manager.ApplyEntry(0x1122334455667788UL, 0, encrypted);
        Assert.NotEqual(plain, encrypted);
        manager.ApplyEntry(0x1122334455667788UL, 0, encrypted);
        Assert.Equal(plain, encrypted);
    }

    [Fact]
    public void Hxv4NameHashesMatchReferenceVectors()
    {
        Assert.Equal(
            "218649617CA9D494",
            Convert.ToHexString(Hxv4Names.PathHash("/")));
        Assert.Equal(
            "4EFCD0B6AF3787F6",
            Convert.ToHexString(Hxv4Names.PathHash("scenario")));
        Assert.Equal(
            "8977D1C51B104017B9E9B8917878C781B6334A679973F290C60C6B674EC54243",
            Convert.ToHexString(Hxv4Names.FilenameHash("macro_1.ks")));
        Assert.Equal(
            "D9FB4859A254D7B9EDA6621CFBE7DFD9D428082090CA08E32A9314E7116548E9",
            Convert.ToHexString(Hxv4Names.FilenameHash("startup.tjs")));
    }

    [Fact]
    public void BresResourceCryptoMatchesReferenceVector()
    {
        byte[] ciphertext = Convert.FromHexString(
            "85bf3570a849fed257c88d6098a84a259765e40e0844c9bce5173fe5a913425a"
            + "031e46b6dfe6cfc35a27fab793e8393c465acaa56003e8f6417ce8403e381ab1"
            + "c0990c17bd74253c49aa012f27f32662d6805292f7de1b4f63b84550ba62c23c"
            + "1bd02141");
        byte[] expected = Enumerable.Range(0, 100).Select(index => (byte)(index % 251)).ToArray();
        byte[] salt = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();

        byte[] plain = Xp3Hxv4ExecutableRecovery.BresResourceCrypto.Decrypt(
            ciphertext,
            "BresTest",
            salt);
        Assert.Equal(expected, plain);
    }

    [Fact]
    public void Tjs2StringPoolExtractsStringsAndRejectsTruncation()
    {
        string[] expected = ["bres://./bootpath/bootstrap", "System.bootStrap = \"TestPrefix\";"];
        byte[] startup = BuildTjs2Startup(expected);

        Assert.True(Xp3Hxv4ExecutableRecovery.Tjs2StringPool.TryExtract(
            startup,
            out IReadOnlyList<string> strings));
        Assert.Equal(expected, strings);
        Assert.Equal(["bootpath"], Xp3Hxv4ExecutableRecovery.FindBootstrapPathKeys(strings));

        IReadOnlyList<string> prefixes =
            Xp3Hxv4ExecutableRecovery.BuildPrefixCandidates(strings, "{Unique}");
        Assert.Contains("System.bootStrap = \"TestPrefix\";", prefixes);
        Assert.Contains("{Unique}", prefixes);

        byte[] truncated = startup[..^3];
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(8, 4), (uint)truncated.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(16, 4), (uint)(truncated.Length - 12));
        Assert.False(Xp3Hxv4ExecutableRecovery.Tjs2StringPool.TryExtract(truncated, out _));
    }

    [Fact]
    public void PeImageReadsResourceFromResourceTree()
    {
        byte[] payload = Encoding.ASCII.GetBytes("resource-payload");
        byte[] pe = BuildMinimalPeWithResource("STARTUP.TJS", payload);

        List<Xp3Hxv4ExecutableRecovery.PeCandidate> candidates =
            Xp3Hxv4ExecutableRecovery.PeImage.FindCandidates(pe);
        Xp3Hxv4ExecutableRecovery.PeCandidate candidate = Assert.Single(candidates);
        Assert.True(candidate.HasResources);
        Assert.True(Xp3Hxv4ExecutableRecovery.PeImage.TryRead(
            pe,
            0,
            out Xp3Hxv4ExecutableRecovery.PeImage? image));
        Assert.NotNull(image);
        Assert.True(image!.TryReadResource(10, "STARTUP.TJS", out byte[] bytes));
        Assert.Equal(payload, bytes);
        Assert.False(image.TryReadResource(10, "MISSING", out _));
    }

    [Fact]
    public void Hxv4BootstrapHelpersParseItemsUnpackDllAndFindSeed()
    {
        byte[] warning = Encoding.ASCII.GetBytes("Warning! synthetic author rights.");
        byte[] unique = Encoding.Unicode.GetBytes("{UniqueId}");
        byte[] dll = BuildFakeBootstrapDll(SyntheticParameters, warning, unique);

        Assert.Equal(
            SyntheticParameters,
            Xp3Hxv4ExecutableRecovery.FindBootstrapItem(
                dll,
                "PARAMS",
                value => Hxv4Crypto.IsValidParameterBytes(value)));
        Assert.Equal(
            warning,
            Xp3Hxv4ExecutableRecovery.FindBootstrapItem(
                dll,
                "WARNING",
                value => Encoding.ASCII.GetString(value).StartsWith("Warning!", StringComparison.Ordinal)));
        Assert.Equal(
            unique,
            Xp3Hxv4ExecutableRecovery.FindBootstrapItem(
                dll,
                "UNIQUE",
                value => Encoding.Unicode.GetString(value).StartsWith('{')));

        byte[] seed = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80];
        byte[] xopt = BuildXoptMarker(seed);
        byte[] withSeed = [.. dll, .. xopt];
        IReadOnlyList<byte[]> seeds = Xp3Hxv4ExecutableRecovery.FindArchiveSeedCandidates(withSeed);
        Assert.Contains(seeds, candidate => candidate.AsSpan().SequenceEqual(seed));
        Assert.Contains(
            seeds,
            candidate => candidate.AsSpan().SequenceEqual(Hxv4Crypto.DefaultArchiveSeedBytes()));

        byte[] unpacked = BuildFakeBootstrapDll(SyntheticParameters, warning, unique);
        byte[] packed = PackBootstrap(unpacked);
        Assert.True(Xp3Hxv4ExecutableRecovery.TryUnpackBootstrap(packed, out byte[] roundTrip));
        Assert.Equal(unpacked, roundTrip);
        packed[0] ^= 0x01;
        Assert.False(Xp3Hxv4ExecutableRecovery.TryUnpackBootstrap(packed, out _));
    }

    [Fact]
    public void Hxv4SpecialIndexValidationRequiresMatchingKeyAndNonce()
    {
        byte[] key = Enumerable.Range(1, 32).Select(index => (byte)index).ToArray();
        byte[] nonce = Enumerable.Range(0x40, 24).Select(index => (byte)index).ToArray();
        byte[] payload = BuildSealedSpecialIndex(key, nonce);

        Assert.True(Hxv4SchemeTransform.TryValidateSpecialIndex(key, nonce, payload));

        byte[] wrongKey = (byte[])key.Clone();
        wrongKey[0] ^= 0xFF;
        Assert.False(Hxv4SchemeTransform.TryValidateSpecialIndex(wrongKey, nonce, payload));

        byte[] wrongNonce = (byte[])nonce.Clone();
        wrongNonce[23] ^= 0xFF;
        Assert.False(Hxv4SchemeTransform.TryValidateSpecialIndex(key, wrongNonce, payload));

        byte[] tampered = (byte[])payload.Clone();
        tampered[^1] ^= 0x01;
        Assert.False(Hxv4SchemeTransform.TryValidateSpecialIndex(key, nonce, tampered));

        Assert.False(Hxv4SchemeTransform.TryValidateSpecialIndex(key, nonce, payload.AsSpan(0, 8)));
    }

    [Fact]
    public void SingleByteXorCandidateMustValidateAllFiles()
    {
        byte[] plain1 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Repeat((byte)0x31, 600)];
        byte[] plain2 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Repeat((byte)0x32, 600)];

        byte[] cipher1 = plain1.Select(value => (byte)(value ^ 0x11)).ToArray();
        byte[] cipher2 = plain2.Select(value => (byte)(value ^ 0x22)).ToArray();
        var mixedPlan = new Xp3ValidationPlan(
            "mixed.xp3",
            [
                new Xp3ValidationFile("a.png", Xp3SchemeValidator.Adler32(plain1), plain1.Length, cipher1),
                new Xp3ValidationFile("b.png", Xp3SchemeValidator.Adler32(plain2), plain2.Length, cipher2)
            ]);
        Assert.False(Xp3SchemeValidator.FindSingleByteXor(mixedPlan, out _).IsValid);

        byte[] sharedCipher1 = plain1.Select(value => (byte)(value ^ 0x5A)).ToArray();
        byte[] sharedCipher2 = plain2.Select(value => (byte)(value ^ 0x5A)).ToArray();
        var sharedPlan = new Xp3ValidationPlan(
            "shared.xp3",
            [
                new Xp3ValidationFile("a.png", Xp3SchemeValidator.Adler32(plain1), plain1.Length, sharedCipher1),
                new Xp3ValidationFile("b.png", Xp3SchemeValidator.Adler32(plain2), plain2.Length, sharedCipher2)
            ]);
        RuntimeKeyValidation validation = Xp3SchemeValidator.FindSingleByteXor(sharedPlan, out byte key);
        Assert.True(validation.IsStronglyVerified, validation.Evidence);
        Assert.Equal((byte)0x5A, key);
    }

    private static byte[] BuildTjs2Startup(IReadOnlyList<string> strings)
    {
        using var pool = new MemoryStream();
        WriteU32(pool, 0);
        WriteU32(pool, 0);
        WriteU32(pool, 0);
        WriteU32(pool, 0);
        WriteU32(pool, 0);
        WriteU32(pool, (uint)strings.Count);
        foreach (string value in strings)
        {
            WriteU32(pool, (uint)value.Length);
            byte[] bytes = Encoding.Unicode.GetBytes(value);
            pool.Write(bytes);
            if ((value.Length & 1) != 0)
            {
                pool.WriteByte(0);
                pool.WriteByte(0);
            }
        }
        WriteU32(pool, 0);

        byte[] poolBytes = pool.ToArray();
        byte[] startup = new byte[20 + poolBytes.Length];
        Encoding.ASCII.GetBytes("TJS2100\0").CopyTo(startup, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(startup.AsSpan(8, 4), (uint)startup.Length);
        Encoding.ASCII.GetBytes("DATA").CopyTo(startup, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(startup.AsSpan(16, 4), (uint)(startup.Length - 12));
        poolBytes.CopyTo(startup, 20);
        return startup;
    }

    private static byte[] BuildMinimalPeWithResource(string resourceName, byte[] payload)
    {
        const int headerSize = 0x200;
        const int resourceRva = 0x1000;
        const int resourceSize = 0x400;
        byte[] image = new byte[headerSize + resourceSize];

        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x3C, 4), 0x40);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(image, 0x40);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x44, 2), 0x14C);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x46, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x54, 2), 0xE0);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x56, 2), 0x102);

        int optional = 0x58;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(optional, 2), 0x10B);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 28, 4), 0x400000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 36, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 56, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 60, 4), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(optional + 92, 4), 16);
        int resourceDirectory = optional + 96 + 2 * 8;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(resourceDirectory, 4), resourceRva);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(resourceDirectory + 4, 4), resourceSize);

        int section = optional + 0xE0;
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(image, section);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 8, 4), resourceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 12, 4), resourceRva);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 16, 4), resourceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 20, 4), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 36, 4), 0x40000040);

        int rsrc = headerSize;
        WriteResourceDirectory(image, rsrc, named: 0, ids: 1);
        WriteResourceEntry(image, rsrc + 0x10, 10, 0x18, directory: true);
        WriteResourceDirectory(image, rsrc + 0x18, named: 1, ids: 0);
        WriteResourceEntry(image, rsrc + 0x28, 0x80000000 | 0x60, 0x30, directory: true);
        WriteResourceDirectory(image, rsrc + 0x30, named: 0, ids: 1);
        WriteResourceEntry(image, rsrc + 0x40, 0x409, 0x48, directory: false);

        int dataEntry = rsrc + 0x48;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dataEntry, 4), resourceRva + 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(dataEntry + 4, 4), (uint)payload.Length);

        WriteResourceName(image, rsrc + 0x60, resourceName);
        payload.CopyTo(image, rsrc + 0x200);
        return image;
    }

    private static byte[] BuildFakeBootstrapDll(byte[] parameters, byte[] warning, byte[] unique)
    {
        using var stream = new MemoryStream();
        stream.Write("MZ"u8);
        stream.Write(new byte[32]);
        AppendBootstrapItem(stream, "PARAMS", parameters);
        AppendBootstrapItem(stream, "WARNING", warning);
        AppendBootstrapItem(stream, "UNIQUE", unique);
        return stream.ToArray();
    }

    private static void AppendBootstrapItem(Stream stream, string name, byte[] value)
    {
        stream.Write(Encoding.ASCII.GetBytes(name));
        stream.WriteByte(0);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(length, checked((ushort)value.Length));
        stream.Write(length);
        stream.Write(value);
    }

    private static byte[] BuildXoptMarker(byte[] seed)
    {
        byte[] marker = Encoding.Unicode.GetBytes("--xopt--no");
        return [.. marker, 0, 0, 0, 0, .. seed];
    }

    private static byte[] PackBootstrap(byte[] dll)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(dll);
        byte[] body = compressed.ToArray();
        byte[] output = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)dll.Length);
        body.CopyTo(output, 8);
        return output;
    }

    private static byte[] BuildSealedSpecialIndex(byte[] key, byte[] nonce)
    {
        using var table = new MemoryStream();
        WriteHxArray(table, 2, stream =>
        {
            WriteHxBytes(stream, Enumerable.Repeat((byte)0x11, 8).ToArray());
            WriteHxArray(stream, 2, entries =>
            {
                WriteHxBytes(entries, Enumerable.Repeat((byte)0x22, 32).ToArray());
                WriteHxArray(entries, 2, info =>
                {
                    WriteHxInt(info, 7);
                    WriteHxInt(info, 0x1122334455667788);
                });
            });
        });
        byte[] tableBytes = table.ToArray();

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(tableBytes);
        byte[] compressedBytes = compressed.ToArray();
        byte[] plaintext = new byte[4 + compressedBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(plaintext.AsSpan(0, 4), (uint)tableBytes.Length);
        compressedBytes.CopyTo(plaintext, 4);

        byte[] subkey = HChaCha20(key, nonce.AsSpan(0, 16));
        byte[] nonce12 = new byte[12];
        nonce.AsSpan(16, 8).CopyTo(nonce12.AsSpan(4));
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using (var aead = new ChaCha20Poly1305(subkey))
            aead.Encrypt(nonce12, plaintext, ciphertext, tag);
        return [.. tag, .. ciphertext];
    }

    private static byte[] HChaCha20(byte[] key, ReadOnlySpan<byte> nonce)
    {
        Span<uint> state = stackalloc uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646E;
        state[2] = 0x79622D32;
        state[3] = 0x6B206574;
        for (int index = 0; index < 8; index++)
            state[4 + index] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(index * 4, 4));
        for (int index = 0; index < 4; index++)
            state[12 + index] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(index * 4, 4));

        for (int round = 0; round < 10; round++)
        {
            QuarterRound(state, 0, 4, 8, 12);
            QuarterRound(state, 1, 5, 9, 13);
            QuarterRound(state, 2, 6, 10, 14);
            QuarterRound(state, 3, 7, 11, 15);
            QuarterRound(state, 0, 5, 10, 15);
            QuarterRound(state, 1, 6, 11, 12);
            QuarterRound(state, 2, 7, 8, 13);
            QuarterRound(state, 3, 4, 9, 14);
        }

        byte[] output = new byte[32];
        for (int index = 0; index < 4; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(index * 4, 4), state[index]);
        for (int index = 0; index < 4; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16 + index * 4, 4), state[12 + index]);
        return output;
    }

    private static void QuarterRound(Span<uint> state, int a, int b, int c, int d)
    {
        state[a] += state[b];
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 16);
        state[c] += state[d];
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 12);
        state[a] += state[b];
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 8);
        state[c] += state[d];
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 7);
    }

    private static void WriteHxArray(Stream stream, int count, Action<Stream> writeItems)
    {
        stream.WriteByte(0x81);
        WriteBe32(stream, count);
        writeItems(stream);
    }

    private static void WriteHxBytes(Stream stream, byte[] data)
    {
        stream.WriteByte(0x03);
        WriteBe32(stream, data.Length);
        stream.Write(data);
    }

    private static void WriteHxInt(Stream stream, long value)
    {
        stream.WriteByte(0x04);
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteBe32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteResourceDirectory(byte[] image, int offset, int named, int ids)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset + 12, 2), (ushort)named);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset + 14, 2), (ushort)ids);
    }

    private static void WriteResourceEntry(byte[] image, int offset, uint name, int child, bool directory)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset, 4), name);
        BinaryPrimitives.WriteUInt32LittleEndian(
            image.AsSpan(offset + 4, 4),
            (uint)child | (directory ? 0x80000000u : 0u));
    }

    private static void WriteResourceName(byte[] image, int offset, string value)
    {
        byte[] encoded = Encoding.Unicode.GetBytes(value);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset, 2), (ushort)value.Length);
        encoded.CopyTo(image, offset + 2);
    }
}
