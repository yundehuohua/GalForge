// Format references (MIT): GARbro-Mod ArcFormats/SideB/ArcDAT.cs (morkt).
using System.Globalization;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace GalForge.Engines.Classic;

internal sealed partial class SideBDatArchive()
    : ClassicArchive("archive.sideb.dat", "Side-B Martopia DAT", "SideB", ".dat")
{
    private const uint SignatureMagic = 0x00030006u;
    private static readonly byte[] DefaultKeyBytes = "OTG"u8.ToArray();

    [GeneratedRegex(@"^U_\d+:([^\t]*)\t(\d*)\t", RegexOptions.Multiline)]
    private static partial Regex EntryLineRegex();

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x80 || l.MaxProbeBytes < 0x40) return false;
        if (s.ReadUInt32LE(0) != SignatureMagic) return false;
        uint headerSize = s.ReadUInt32LE(0x1C);
        if (headerSize == 0 || headerSize > l.MaxIndexBytes) return false;
        long dataOffset = 0x60L + headerSize + (headerSize % 32);
        if (dataOffset >= s.Length) return false;
        try
        {
            byte[] key = MakeKey32(DefaultKeyBytes);
            byte[] iv = Bytes(s, 0x20, 32, 32);
            int encLen = (int)((headerSize + 31L) & ~31L);
            if (0x40L + encLen > s.Length) return false;
            byte[] enc = Bytes(s, 0x40, encLen, l.MaxIndexBytes);
            byte[] dec = DecryptRijndael256Cbc(enc, key, iv);
            string text = Encoding.UTF8.GetString(dec, 0, (int)headerSize);
            return EntryLineRegex().IsMatch(text);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint headerSize = s.ReadUInt32LE(0x1C);
        int hdrLen = Size(headerSize, c.Limits.MaxIndexBytes);
        long dataOffset = 0x60L + headerSize + (headerSize % 32);
        Require(headerSize > 0 && dataOffset < s.Length, "Invalid Side-B header.");

        string? explicitKey = Key(c, "sideb_key");
        byte[] key = MakeKey32(string.IsNullOrEmpty(explicitKey) ? DefaultKeyBytes : Encoding.UTF8.GetBytes(explicitKey));
        byte[] hdrIv = Bytes(s, 0x20, 32, 32);
        int encHdrLen = (hdrLen + 31) & ~31;
        byte[] encHdr = Bytes(s, 0x40, encHdrLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] decHdr = DecryptRijndael256Cbc(encHdr, key, hdrIv);
        string infoText = Encoding.UTF8.GetString(decHdr, 0, hdrLen);

        var parsed = new List<(string Path, long Offset, long Size)>();
        long running = 0;
        foreach (Match m in EntryLineRegex().Matches(infoText))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string rawName = m.Groups[1].Value;
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath)) continue;
            long size = uint.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            parsed.Add((safePath, running, size));
            running = checked(running + size);
            Size(parsed.Count, c.Limits.MaxEntryCount);
        }
        Require(parsed.Count > 0, "Side-B archive contains no valid entries.");

        byte[] dataIv = Bytes(s, dataOffset - 32, 32, 32);
        Lazy<byte[]> decompressed = new(() =>
        {
            long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
            long encDataLen = s.Length - dataOffset;
            long alignedLen = encDataLen & ~31L;
            byte[] cipher = Bytes(s, dataOffset, alignedLen, max, c.CancellationToken);
            byte[] plain = DecryptRijndael256Cbc(cipher, key, dataIv);
            return Wave7Batch4Helper.UnpackZlibBounded(plain, max, c.CancellationToken);
        });

        var items = new List<Item>(parsed.Count);
        foreach (var (path, off, size) in parsed)
        {
            long capOff = off, capSize = size;
            items.Add(new Item(path, dataOffset, s.Length - dataOffset, capSize, ctx =>
            {
                byte[] full = decompressed.Value;
                Bounds(capOff, capSize, full.Length);
                return full.AsSpan((int)capOff, (int)capSize).ToArray();
            }));
        }
        return items;
    }

    private static byte[] MakeKey32(ReadOnlySpan<byte> raw)
    {
        byte[] key = new byte[32];
        raw[..Math.Min(raw.Length, 32)].CopyTo(key);
        return key;
    }

    internal static byte[] DecryptRijndael256Cbc(byte[] cipher, byte[] key32, byte[] iv32)
    {
        var cipherEngine = new CbcBlockCipher(new RijndaelEngine(256));
        cipherEngine.Init(forEncryption: false, new ParametersWithIV(new KeyParameter(key32), iv32));
        int blockSize = cipherEngine.GetBlockSize(); // 32
        int blocks = cipher.Length / blockSize;
        byte[] output = new byte[blocks * blockSize];
        for (int i = 0; i < blocks; i++)
            cipherEngine.ProcessBlock(cipher, i * blockSize, output, i * blockSize);
        return output;
    }
}
