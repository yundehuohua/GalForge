using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave5ArchiveTests_Part1
{
    private static async Task<Dictionary<string, byte[]>> OpenAll(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null)
    {
        ctx ??= Default;
        using var s = new MemoryBinarySource(bytes);
        Assert.True(f.Probe(name, s, ctx.Limits).IsMatch, $"{f.FormatId} failed Probe on {name}");
        var opened = await f.OpenAsync(name, s, ctx);
        Assert.True(opened.IsSuccess, $"{f.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var src = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(src.IsSuccess, $"{f.FormatId}/{entry.NormalizedPath}: {src.Error?.Message}");
            using var data = src.Value;
            map[entry.NormalizedPath] = await data.ReadAllBytesBoundedAsync(1024 * 1024);
        }
        return map;
    }

    private static async Task AssertRejected(IArchiveFormat f, string name, byte[] bytes, OperationContext? ctx = null)
    {
        ctx ??= Default;
        using var s = new MemoryBinarySource(bytes);
        var failed = await f.OpenAsync(name, s, ctx);
        Assert.False(failed.IsSuccess, $"{f.FormatId} unexpectedly opened malformed {name}");
    }

    private static byte[] FixedAscii(string text, int length)
    {
        var buf = new byte[length];
        Encoding.ASCII.GetBytes(text).CopyTo(buf, 0);
        return buf;
    }

    private static byte[] U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] U64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }
    private static byte[] Pad(byte[] data, int targetLen) { var b = new byte[targetLen]; data.CopyTo(b, 0); return b; }

    private sealed class MsbBitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _cur;
        private int _bits;
        public void WriteBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _cur = (_cur << 1) | ((value >> i) & 1);
                if (++_bits == 8) { _bytes.Add((byte)_cur); _cur = 0; _bits = 0; }
            }
        }
        public byte[] ToArray()
        {
            if (_bits > 0) _bytes.Add((byte)(_cur << (8 - _bits)));
            return [.. _bytes];
        }
    }

    internal static byte[] EncodeSimpleHuffman(byte[] plain)
    {
        var symbols = plain.Distinct().OrderBy(b => b).ToArray();
        var bw = new MsbBitWriter();
        if (symbols.Length <= 1)
        {
            byte leaf = symbols.Length == 1 ? symbols[0] : (byte)0;
            bw.WriteBits(0, 1);
            bw.WriteBits(leaf, 8);
        }
        else
        {
            bw.WriteBits(1, 1);
            bw.WriteBits(0, 1);
            bw.WriteBits(symbols[0], 8);
            bw.WriteBits(0, 1);
            bw.WriteBits(symbols[1], 8);
            foreach (byte b in plain)
                bw.WriteBits(b == symbols[1] ? 1 : 0, 1);
        }
        return bw.ToArray();
    }

    private static byte[] EncodeMsbLzssLiterals(byte[] plain)
    {
        var bw = new MsbBitWriter();
        foreach (byte b in plain)
        {
            bw.WriteBits(1, 1);
            bw.WriteBits(b, 8);
        }
        return bw.ToArray();
    }

    private static byte[] EncodeFlagByteLiterals(byte[] plain)
    {
        var outList = new List<byte>();
        for (int i = 0; i < plain.Length; i += 8)
        {
            outList.Add(0xFF);
            for (int j = 0; j < 8 && i + j < plain.Length; j++) outList.Add(plain[i + j]);
        }
        return [.. outList];
    }

    [Fact]
    public async Task CriAfs_ReadsNamesAndPayload()
    {
        byte[] payload = "OggS-afs-sample-data"u8.ToArray();
        int dataOff = 16;
        int nameTableOff = (dataOff + payload.Length + 0x7FF) & ~0x7FF;
        byte[] arc = new byte[nameTableOff + 0x30];
        "AFS\0"u8.CopyTo(arc);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(8), (uint)dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(12), (uint)payload.Length);
        payload.CopyTo(arc, dataOff);
        Encoding.ASCII.GetBytes("voice01.ogg").CopyTo(arc, nameTableOff);

        var files = await OpenAll(new CriAfsArchiveFormat(), "test.afs", arc);
        Assert.Equal(payload, files["voice01.ogg"]);
        await AssertRejected(new CriAfsArchiveFormat(), "test.afs", arc[..12]);
    }

    [Fact]
    public async Task AliceAlk_And_AliceAar_RoundTrip()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        byte[] alk = [.."ALK0"u8, ..I(1), ..I(16), ..I(png.Length), ..png];
        var alkFiles = await OpenAll(new AliceAlkArchiveFormat(), "img.alk", alk);
        Assert.Equal(png, alkFiles["img#0000.png"]);
        await AssertRejected(new AliceAlkArchiveFormat(), "img.alk", alk[..^1]);

        byte[] plain = "aar-zlib-hello!"u8.ToArray();
        byte[] z = Z(plain);
        byte[] entry = [.."ZLB\0"u8, ..I(0), ..I(plain.Length), ..I(z.Length), ..z];
        byte[] name = [.."a.txt"u8, 0];
        int dataOff = 0xC + 12 + name.Length;
        byte[] aar = [.."AAR\0"u8, ..I(0), ..I(1), ..I(dataOff), ..I(entry.Length), ..I(0), ..name, ..entry];
        var aarFiles = await OpenAll(new AliceAarArchiveFormat(), "pack.aar", aar);
        Assert.Equal(plain, aarFiles["a.txt"]);
        await AssertRejected(new AliceAarArchiveFormat(), "pack.aar", aar[..16]);
    }

    [Fact]
    public async Task CrowdPck_And_CrowdPkwv_RoundTrip()
    {
        byte[] payload = "crowd-data"u8.ToArray();
        byte[] name = [.."one.bin"u8, 0];
        int dataOff = 4 + 12 + name.Length;
        byte[] pck = [..I(1), ..I(0), ..I(dataOff), ..I(payload.Length), ..name, ..payload];
        var pckFiles = await OpenAll(new CrowdPckArchiveFormat(), "a.pck", pck);
        Assert.Equal(payload, pckFiles["one.bin"]);
        await AssertRejected(new CrowdPckArchiveFormat(), "a.pck", pck[..10]);

        byte[] pcm = [1, 0, 2, 0, 3, 0, 4, 0];
        byte[] fmt = new byte[0x14];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 22050);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8), 44100);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), 2);
        byte[] ent = new byte[0x18];
        Encoding.ASCII.GetBytes("sfx01").CopyTo(ent, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ent.AsSpan(0x0C), (uint)pcm.Length);
        BinaryPrimitives.WriteInt64LittleEndian(ent.AsSpan(0x10), 0);
        byte[] pkwv = [.."PKWV"u8, ..U16(1), ..U16(1), ..fmt, ..ent, ..pcm];
        var waveFiles = await OpenAll(new CrowdPkwvArchiveFormat(), "sfx.pck", pkwv);
        byte[] wav = waveFiles["sfx01.wav"];
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal(pcm, wav[44..]);
        await AssertRejected(new CrowdPkwvArchiveFormat(), "sfx.pck", pkwv[..12]);
    }

    [Fact]
    public async Task CircusPck_And_RealLiveKoe_And_RealLiveSeen_RoundTrip()
    {
        byte[] payload = "circus-payload"u8.ToArray();
        int dataOff = 4 + 8 + 0x40;
        byte[] entry = new byte[0x40];
        Encoding.ASCII.GetBytes("c01.bin").CopyTo(entry, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x38), (uint)dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x3C), (uint)payload.Length);
        byte[] cpck = [..I(1), ..I(dataOff), ..I(payload.Length), ..entry, ..payload];
        var cFiles = await OpenAll(new CircusPckArchiveFormat(), "data.pck", cpck);
        Assert.Equal(payload, cFiles["c01.bin"]);
        await AssertRejected(new CircusPckArchiveFormat(), "data.pck", cpck[..8]);

        byte[] koe = new byte[0x20 + 8 + 2 + 0x400];
        "KOEPAC\0"u8.CopyTo(koe);
        BinaryPrimitives.WriteInt32LittleEndian(koe.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(koe.AsSpan(0x18), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(koe.AsSpan(0x20), 7);
        BinaryPrimitives.WriteUInt16LittleEndian(koe.AsSpan(0x22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(koe.AsSpan(0x24), 0x28);
        BinaryPrimitives.WriteUInt16LittleEndian(koe.AsSpan(0x28), 0x400);
        Array.Fill(koe, (byte)128, 0x2A, 0x400);
        var kFiles = await OpenAll(new RealLiveKoeArchiveFormat(), "v.koe", koe);
        Assert.Equal(44 + 0x1000, kFiles["v#0007.wav"].Length);
        Assert.Equal("WAVE"u8.ToArray(), kFiles["v#0007.wav"][8..12]);
        await AssertRejected(new RealLiveKoeArchiveFormat(), "v.koe", koe[..0x24]);

        byte[] seenPlain = "SEEN-SCRIPT-BODY"u8.ToArray();
        byte[] seenPacked = [.."PACK"u8, ..I(0), ..I(seenPlain.Length), ..I(0), ..EncodeFlagByteLiterals(seenPlain)];
        byte[] seenIdx = new byte[0x20];
        Encoding.ASCII.GetBytes("s0001.txt").CopyTo(seenIdx, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(seenIdx.AsSpan(0x10), 0x40);
        BinaryPrimitives.WriteUInt32LittleEndian(seenIdx.AsSpan(0x14), (uint)seenPacked.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(seenIdx.AsSpan(0x18), (uint)seenPlain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(seenIdx.AsSpan(0x1C), 1);
        byte[] seenArc = [.."PACL"u8, ..new byte[12], ..I(1), ..new byte[12], ..seenIdx, ..seenPacked];
        var sFiles = await OpenAll(new RealLiveSeenArchiveFormat(), "seen.txt", seenArc);
        Assert.Equal(seenPlain, sFiles["s0001.txt"]);
        await AssertRejected(new RealLiveSeenArchiveFormat(), "seen.txt", seenArc[..0x18]);
    }

    [Fact]
    public async Task Mages_Farc_Gpda_Arc20_RoundTrip()
    {
        byte[] p1 = "farc-hello"u8.ToArray();
        byte[] n1 = [.."a.dat"u8, 0];
        int farcData = 36 + 20 + n1.Length;
        byte[] farc = [.."FARC"u8, ..new byte[16], ..I(1), ..new byte[12], ..I(farcData), ..I(p1.Length), ..I(0), ..I(0), ..I(0), ..n1, ..p1];
        Assert.Equal(p1, (await OpenAll(new MagesFarcArchiveFormat(), "x.farc", farc))["a.dat"]);
        await AssertRejected(new MagesFarcArchiveFormat(), "x.farc", farc[..24]);

        byte[] p2 = "gpda-hello"u8.ToArray();
        byte[] n2 = "b.bin"u8.ToArray();
        int gpdaData = 16 + 16 + 4 + n2.Length;
        byte[] gpda = [.."GPDA"u8, ..new byte[8], ..I(1), ..I(gpdaData), ..I(0), ..I(p2.Length), ..I(32), ..I(n2.Length), ..n2, ..p2];
        Assert.Equal(p2, (await OpenAll(new MagesGpdaArchiveFormat(), "x.gpda", gpda))["b.bin"]);
        await AssertRejected(new MagesGpdaArchiveFormat(), "x.gpda", gpda[..20]);

        byte[] p3 = "arc20-hello"u8.ToArray();
        byte[] n3 = [.."c.bin"u8, 0];
        int fnStart = 32;
        int fnEnd = fnStart + n3.Length;
        byte[] arc20 = new byte[2048 + p3.Length];
        "ARC "u8.CopyTo(arc20);
        BinaryPrimitives.WriteInt32LittleEndian(arc20.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(arc20.AsSpan(8), fnEnd);
        BinaryPrimitives.WriteInt32LittleEndian(arc20.AsSpan(16), fnStart);
        BinaryPrimitives.WriteInt32LittleEndian(arc20.AsSpan(20), 1);
        BinaryPrimitives.WriteInt32LittleEndian(arc20.AsSpan(24), p3.Length);
        n3.CopyTo(arc20, fnStart);
        p3.CopyTo(arc20, 2048);
        Assert.Equal(p3, (await OpenAll(new MagesArc20ArchiveFormat(), "x.arc", arc20))["c.bin"]);
        await AssertRejected(new MagesArc20ArchiveFormat(), "x.arc", arc20[..20]);
    }

    [Fact]
    public async Task CatSystemZt_RoundTrip()
    {
        byte[] plain = "zt-compressed-text!"u8.ToArray();
        byte[] z = Z(plain);
        byte[] node = new byte[0x11C + z.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(8), (uint)(0x110 + z.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(0xC), 0);
        Encoding.ASCII.GetBytes("note.txt").CopyTo(node, 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(0x114), (uint)z.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(0x118), (uint)plain.Length);
        z.CopyTo(node, 0x11C);
        var files = await OpenAll(new CatSystemZtArchiveFormat(), "pack.zt", node);
        Assert.Equal(plain, files["note.txt"]);
        await AssertRejected(new CatSystemZtArchiveFormat(), "pack.zt", node[..0x100]);
    }

    [Fact]
    public async Task Cmvs_Cpz1_Cpz2_Cpz3_RoundTrip()
    {
        byte[] cpz1Key =
        [
            0x92, 0xCD, 0x97, 0x90, 0x8C, 0xD7, 0x8C, 0xD5, 0x8B, 0x4B, 0x93, 0xFA, 0x9A, 0xD7, 0x8C, 0xBF,
            0x8C, 0xC9, 0x8C, 0xEB, 0x8D, 0x69, 0x8D, 0x8B, 0x8C, 0xD2, 0x8C, 0xD6, 0x8B, 0x6D, 0x8C, 0xE3,
            0x8C, 0xFB, 0x8C, 0xD0, 0x8C, 0xC8, 0x8C, 0xF0, 0x8B, 0xFE, 0x8C, 0xAA, 0x8C, 0xF4, 0x8B, 0x4B,
            0x9C, 0x58, 0x8C, 0xD3, 0x96, 0xC8, 0x8C, 0xCB, 0x8C, 0xCE, 0x8C, 0xF3, 0x8C, 0xD6, 0x8B, 0x52
        ];
        byte[] Enc1(byte[] plain) => plain.Select((b, i) => unchecked((byte)((b + 0x6C) ^ cpz1Key[i & 0x3F]))).ToArray();
        byte[] payload = "cmvs-hello-123!"u8.ToArray();
        byte[] n = [.."a.txt"u8, 0, 0, 0];
        byte[] idx1 = [..I(0x18 + n.Length), ..I(payload.Length), ..I(0), ..new byte[12], ..n];
        byte[] cpz1 = [.."CPZ1"u8, ..I(1), ..I(idx1.Length), ..I(0), ..Enc1(idx1), ..Enc1(payload)];
        Assert.Equal(payload, (await OpenAll(new CmvsCpz1ArchiveFormat(), "1.cpz", cpz1))["a.txt"]);
        await AssertRejected(new CmvsCpz1ArchiveFormat(), "1.cpz", cpz1[..16]);

        uint[] t2 =
        [
            0x3A68CDBFu, 0xD3C3A711u, 0x8414876Eu, 0x657BEFDBu, 0xCDD7C125u, 0x09328580u, 0x288FFEDDu, 0x99EBF13Au,
            0x5A471F95u, 0x1EA3F4F1u, 0xF4FF524Eu, 0xD358E8A9u, 0xC5B71015u, 0xA913046Fu, 0x2D6FD2BDu, 0x68C8BE19u
        ];
        byte[] Enc2(byte[] plain, uint key)
        {
            byte[] buf = (byte[])plain.Clone();
            int shift = 5; uint k = key; for (int i = 0; i < 8; i++) { shift ^= (int)(k & 0xF); k >>= 4; } shift += 8;
            int tp = 0, pos = 0;
            for (int w = buf.Length >> 2; w > 0; w--, pos += 4)
            {
                uint v = BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos)), shift);
                uint e = unchecked((v + 0x15C3E7u) ^ (t2[tp++ & 0xF] + key));
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), e);
            }
            int bs = 0;
            for (int r = buf.Length & 3; r > 0; r--, pos++)
            {
                buf[pos] = unchecked((byte)((buf[pos] - 0x37) ^ ((t2[tp++ & 0xF] + key) >> bs)));
                bs += 4;
            }
            return buf;
        }
        uint k2 = 0x11223344u, ek2 = 0x55667788u;
        byte[] idx2 = [..I(0x18 + n.Length), ..I(payload.Length), ..I(0), ..new byte[8], ..U32(ek2 ^ 0x796C3AFDu), ..n];
        byte[] cpz2 = [.."CPZ2"u8, ..U32(1u ^ 0xE47C59F3u), ..U32((uint)idx2.Length ^ 0x3F71DE2Au), ..I(0), ..U32(k2 ^ 0x40DE832Cu), ..Enc2(idx2, k2), ..Enc2(payload, ek2)];
        Assert.Equal(payload, (await OpenAll(new CmvsCpz2ArchiveFormat(), "2.cpz", cpz2))["a.txt"]);

        uint[] t3 =
        [
            0x4D0D4A5Eu, 0xB3ABF3E1u, 0x3C37336Du, 0x86C3F5F3u, 0x7D4F9B89u, 0x58D7DE11u, 0x6367778Du, 0xA5F34629u,
            0x067FA4B5u, 0xED0AE742u, 0xB19450CCu, 0xE7204A5Au, 0xD9AF04F5u, 0x5D3B687Fu, 0xC1C7A6FDu, 0xFC502289u
        ];
        byte[] Enc3(byte[] plain, uint key)
        {
            byte[] buf = (byte[])plain.Clone();
            int shift = 0; uint k = key; for (int i = 0; i < 8; i++) { shift ^= (int)(k & 0xF); k >>= 4; } shift = (shift ^ 0xD) + 8;
            int tp = 3, pos = 0;
            for (int w = buf.Length >> 2; w > 0; w--, pos += 4)
            {
                uint v = BitOperations.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos)), shift);
                uint e = unchecked((v - 0x6E58A5C2u) ^ (t3[tp++ & 0xF] + key));
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos), e);
            }
            for (int r = buf.Length & 3; r > 0; r--, pos++)
                buf[pos] = unchecked((byte)((buf[pos] - 0x52) ^ ((t3[tp++ & 0xF] + key) >> (r * 4))));
            return buf;
        }
        uint k3 = 0x22334455u, ek3 = 0x66778899u;
        byte[] idx3 = [..I(0x18 + n.Length), ..I(payload.Length), ..I(0), ..new byte[8], ..U32(ek3 ^ 0xC7F5DA63u), ..n];
        byte[] cpz3 = [.."CPZ3"u8, ..U32(1u ^ 0x5E9C4F37u), ..U32((uint)idx3.Length ^ 0xF32AED17u), ..I(0), ..U32(k3 ^ 0xA62978E4u), ..Enc3(idx3, k3), ..Enc3(payload, ek3)];
        Assert.Equal(payload, (await OpenAll(new CmvsCpz3ArchiveFormat(), "3.cpz", cpz3))["a.txt"]);
    }

    [Fact]
    public async Task Kaguya_Lin2_Af01_Uf01_And_LiarLwg_And_SilkysIfl_RoundTrip()
    {
        byte[] plain = "kaguya-test-data!"u8.ToArray();
        byte[] linLit = EncodeFlagByteLiterals(plain);
        byte[] linName = "lin.bin"u8.ToArray().Select(b => (byte)(b ^ 0xFF)).ToArray();
        int linDataOff = 8 + 2 + linName.Length + 10;
        byte[] lin2 = [.."LIN2"u8, ..I(1), ..U16((ushort)linName.Length), ..linName, ..I(linDataOff), ..I(4 + linLit.Length), ..U16(1), ..I(plain.Length), ..linLit];
        Assert.Equal(plain, (await OpenAll(new KaguyaLin2ArchiveFormat(), "t.lin2", lin2))["lin.bin"]);

        byte[] afName = "af.bin"u8.ToArray().Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] afPacked = EncodeMsbLzssLiterals(plain);
        byte[] afBody = [..new byte[4 + afName.Length + 6 + 4], ..afPacked];
        byte[] afIdx = [..I(afName.Length), ..afName, ..U16(1), ..I(afPacked.Length), ..I(plain.Length)];
        byte[] af = [.."AF01"u8, ..I(0), ..I(4 + afBody.Length), ..afBody, ..afIdx];
        Assert.Equal(plain, (await OpenAll(new KaguyaAfArchiveFormat(), "t.arc", af))["af.bin"]);

        byte[] ufName = "uf.bin"u8.ToArray().Select(b => (byte)(b ^ 0xFF)).ToArray();
        byte[] ufPacked = EncodeMsbLzssLiterals(plain);
        byte[] ufBody = [..new byte[4 + ufName.Length + 6], ..I(plain.Length), ..ufPacked];
        byte[] ufIdx = [..I(ufName.Length), ..ufName, ..U16(1), ..I(ufPacked.Length)];
        byte[] uf = [.."UF01"u8, ..I(4 + ufBody.Length), ..ufBody, ..ufIdx];
        Assert.Equal(plain, (await OpenAll(new KaguyaUfArchiveFormat(), "t.arc", uf))["uf.bin"]);

        byte[] wcgData = [0x57, 0x47, 1, 2, 3, 4];
        byte[] lwgName = "sp01"u8.ToArray();
        byte[] lwgDir = [..I(10), ..I(20), 0, ..I(0), ..I(wcgData.Length), (byte)lwgName.Length, ..lwgName];
        byte[] lwg = [0x4C, 0x47, 0x01, 0x00, ..I(720), ..I(1280), ..I(1), ..I(0), ..I(lwgDir.Length), ..lwgDir, ..I(wcgData.Length), ..wcgData];
        Assert.Equal(wcgData, (await OpenAll(new LiarLwgArchiveFormat(), "t.lwg", lwg))["sp01.wcg"]);

        byte[] iflData = "ifl-raw!"u8.ToArray();
        byte[] iflRec = [..FixedAscii("item.txt", 0x10), ..I(12 + 0x18), ..I(iflData.Length)];
        byte[] ifls = [.."IFLS"u8, ..I(12 + 0x18), ..I(1), ..iflRec, ..iflData];
        Assert.Equal(iflData, (await OpenAll(new SilkysIflArchiveFormat(), "t.ifl", ifls))["item.txt"]);
    }

    [Fact]
    public async Task UpgradedArchives_GameDat_SoftPalPac_AdvHd_AosV2()
    {
        // 1. GAMEDAT PACK v1 + encrypted textdata.bin
        byte[] textPlain = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00]; // XOR key 0xC5, +0x5C
        byte[] textEnc = new byte[textPlain.Length];
        textEnc[0] = 0x95; textEnc[1] = 0x6B; textEnc[2] = 0x3C; textEnc[3] = 0x9D; textEnc[4] = 0x63;
        byte[] expectedDec = new byte[textPlain.Length];
        byte gk = 0xC5;
        for (int i = 0; i < textEnc.Length; i++) { expectedDec[i] = (byte)(textEnc[i] ^ gk); gk = unchecked((byte)(gk + 0x5C)); }
        byte[] gd = [.."GAMEDAT PACK"u8, ..I(1), ..FixedAscii("textdata.bin", 16), ..I(0), ..I(textEnc.Length), ..textEnc];
        Assert.Equal(expectedDec, (await OpenAll(new GameDatArchiveFormat(), "game.dat", gd))["textdata.bin"]);

        // 2. SoftPal PAC v2 without trailing EOF + '$' script decryption
        byte[] scrPlain = new byte[24];
        scrPlain[0] = (byte)'$';
        Encoding.ASCII.GetBytes("HEADER123456789").CopyTo(scrPlain, 1);
        "ABCDEFGH"u8.CopyTo(scrPlain.AsSpan(16));
        byte[] scrEnc = (byte[])scrPlain.Clone();
        const uint sxor = 0x084DF873u ^ 0xFF987DEEu;
        for (int i = 0; i < 2; i++)
        {
            int off = 16 + i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(scrEnc.AsSpan(off)) ^ sxor;
            BinaryPrimitives.WriteUInt32LittleEndian(scrEnc.AsSpan(off), v);
            scrEnc[off] = (byte)BitOperations.RotateRight((uint)scrEnc[off] | ((uint)scrEnc[off] << 8), (4 + i) & 7);
        }
        byte[] spHdr = [.."PAC \0\0\0\0"u8, ..I(1), ..new byte[0x804 - 12]];
        byte[] spRec = [..FixedAscii("main.src", 32), ..I(scrEnc.Length), ..I(0x804 + 40)];
        byte[] sp = [..spHdr, ..spRec, ..scrEnc];
        Assert.Equal(scrPlain, (await OpenAll(new SoftPalPacArchiveFormat(), "s.pac", sp))["main.src"]);

        // 3. AdvHD .ar2 (.ws2 ROR-2 decrypt, Model skips decrypt, .psp Pulltop LZSS)
        byte[] wsPlain = "hello-ws2!"u8.ToArray();
        byte[] wsEnc = wsPlain.Select(b => (byte)((b << 2) | (b >> 6))).ToArray();
        byte[] pspPlain = "psp-lzss-payload"u8.ToArray();
        byte[] pspPacked = [..I(pspPlain.Length), ..EncodeFlagByteLiterals(pspPlain)];
        // Wait: Pulltop PSP reads LSB control bits first (1 = literal), so 0xFF is still 8 literals!
        byte[] wsName = Encoding.Unicode.GetBytes("a.ws2\0");
        byte[] pspName = Encoding.Unicode.GetBytes("b.psp\0");
        byte[] advIdx = [..I(wsEnc.Length), ..I(0), ..wsName, ..I(pspPacked.Length), ..I(wsEnc.Length), ..pspName];
        byte[] adv = [..I(2), ..I(advIdx.Length), ..advIdx, ..wsEnc, ..pspPacked];
        var advFiles = await OpenAll(new AdvHdArcArchiveFormat(), "script.ar2", adv);
        Assert.Equal(wsPlain, advFiles["a.ws2"]);
        Assert.Equal(pspPlain, advFiles["b.psp"]);
        var modelFiles = await OpenAll(new AdvHdArcArchiveFormat(), "ModelData.ar2", adv);
        Assert.Equal(wsEnc, modelFiles["a.ws2"]);

        // 4. LiLiM AOS v2 Huffman .scr and .cmp -> .abm
        byte[] hPlain = [0x41, 0x42, 0x41, 0x42, 0x41, 0x41, 0x42, 0x42];
        byte[] hPacked = [..I(hPlain.Length), ..EncodeSimpleHuffman(hPlain)];
        byte[] aosHdr = new byte[0x111];
        BinaryPrimitives.WriteUInt32LittleEndian(aosHdr.AsSpan(4), 0x111 + 80);
        BinaryPrimitives.WriteInt32LittleEndian(aosHdr.AsSpan(8), 80);
        byte[] r1 = [..FixedAscii("s.scr", 32), ..I(0), ..I(hPacked.Length)];
        byte[] r2 = [..FixedAscii("g.cmp", 32), ..I(hPacked.Length), ..I(hPacked.Length)];
        byte[] aos = [..aosHdr, ..r1, ..r2, ..hPacked, ..hPacked];
        var aosFiles = await OpenAll(new AosArchiveFormat(), "test.aos", aos);
        Assert.Equal(hPlain, aosFiles["s.scr"]);
        Assert.Equal(hPlain, aosFiles["g.abm"]);
    }
}
