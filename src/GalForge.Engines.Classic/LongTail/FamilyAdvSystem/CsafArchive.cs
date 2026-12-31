// Format reference (MIT): GARbro-Mod ArcFormats/FamilyAdvSystem/ArcCSAF.cs (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

internal sealed class FamilyAdvCsafArchive()
    : ClassicArchive("archive.familyadv.csaf", "FamilyAdvSystem CSAF", "FamilyAdvSystem", ".csaf", ".dat", ".pak", "")
{
    private const string DefaultKey = "江ノ島の南";
    private const string KeyParamName = "csaf_key";
    private static ReadOnlySpan<byte> DefaultIv => "FamilyAdvSystem "u8;

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 8 && (source.ReadUInt32LE(4) >> 31) != 0;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CSAF"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "CSAF"u8))
            return false;
        uint flags = s.ReadUInt32LE(4);
        if ((flags & 0x7FFFFFFFu) != 0x10000u) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (((long)count * 24 + 31) & ~4095L) + 0xFE0L;
        long namesSize = s.ReadUInt32LE(12);
        if (indexSize + namesSize > l.MaxIndexBytes || 0x20L + indexSize + namesSize > s.Length)
            return false;
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint flags = s.ReadUInt32LE(4);
        bool isEncrypted = (flags >> 31) != 0;
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long indexSize = (((long)count * 24 + 31) & ~4095L) + 0xFE0L;
        long namesSize = s.ReadUInt32LE(12);
        long totalIndex = Size(checked(indexSize + namesSize), c.Limits.MaxIndexBytes);
        Bounds(0x20, totalIndex, s.Length);

        byte[] arcMd5 = Bytes(s, 0x10, 0x10, 0x10);
        byte[] index = new byte[totalIndex];
        byte[]? masterKey = null;

        if (!isEncrypted)
        {
            s.ReadExactlyAt(0x20, index);
            Require(MD5.HashData(index).AsSpan().SequenceEqual(arcMd5), "CSAF index checksum mismatch.");
        }
        else
        {
            Require((namesSize & 15) == 0, "Invalid encrypted CSAF name table alignment.");
            s.ReadExactlyAt(0x20, index.AsSpan(0, (int)indexSize));
            byte[] encNames = Bytes(s, 0x20 + indexSize, namesSize, totalIndex, c.CancellationToken);

            string? explicitKey = Key(c, KeyParamName);
            List<string> candidates;
            if (explicitKey is not null)
            {
                candidates = [explicitKey];
            }
            else
            {
                candidates = [DefaultKey];
                foreach (string k in Wave6Schemes.GetStringValues("CSAF", "KnownKeys"))
                {
                    if (!string.IsNullOrEmpty(k) && !candidates.Contains(k, StringComparer.Ordinal))
                        candidates.Add(k);
                }
            }

            foreach (string pass in candidates)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                byte[] candidateMaster = InitMasterKey(pass);
                DecryptBlock(encNames, index.AsSpan((int)indexSize, (int)namesSize), candidateMaster, 0);
                if (MD5.HashData(index).AsSpan().SequenceEqual(arcMd5))
                {
                    masterKey = candidateMaster;
                    break;
                }
            }
            if (masterKey is null)
                throw Protected(missing: explicitKey is null, KeyParamName);
        }

        int indexPos = 0x10;
        int namePos = (int)indexSize;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int j = namePos;
            while (j + 1 < index.Length && !(index[j] == 0 && index[j + 1] == 0))
                j += 2;
            Require(j + 1 < index.Length, "Unterminated CSAF entry name.");
            string rawName = Wide.GetString(index.AsSpan(namePos, j - namePos));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path), "Invalid CSAF entry name.");
            namePos = j + 10;

            Bounds(indexPos, 8, indexSize);
            long offset = (long)U32(index, indexPos) << 12;
            long size = U32(index, indexPos + 4);
            indexPos += 0x18;
            Bounds(offset, size, s.Length);

            if (!isEncrypted || size == 0)
            {
                items.Add(new Item(path, offset, size, size));
            }
            else
            {
                byte[] keyCopy = masterKey!;
                items.Add(new Item(path, offset, size, size,
                    OpenSource: ctx => new CsafBlockBinarySource(s.Slice(0, s.Length), keyCopy, offset, size)));
            }
        }
        return items;
    }

    internal static byte[] InitMasterKey(string password)
    {
        byte[] key = new byte[32];
        if (string.IsNullOrEmpty(password)) return key;
        byte[] bytes = Encoding.Unicode.GetBytes(password);
        MD5.HashData(bytes, key.AsSpan(0, 16));
        if (bytes.Length >= 2)
            MD5.HashData(bytes.AsSpan(1, bytes.Length - 2), key.AsSpan(16, 16));
        return key;
    }

    internal static byte[] DeriveBlockKey(byte[] masterKey, int blockNum)
    {
        int offset = blockNum / 8;
        int shift = blockNum & 7;
        Span<byte> buf = stackalloc byte[16];
        byte[] key = new byte[32];
        for (int i = 0; i < 16; i++)
            buf[i] = Wave2.RotL8(masterKey[(offset + i) & 0x0F], shift);
        MD5.HashData(buf, key.AsSpan(0, 16));
        for (int i = 0; i < 16; i++)
            buf[i] = Wave2.RotL8(masterKey[16 + ((offset + i) & 0x0F)], shift);
        MD5.HashData(buf, key.AsSpan(16, 16));
        return key;
    }

    internal static void DecryptBlock(ReadOnlySpan<byte> input, Span<byte> output, byte[] masterKey, int blockNum)
    {
        byte[] blockKey = DeriveBlockKey(masterKey, blockNum);
        using var aes = Aes.Create();
        aes.Key = blockKey;
        aes.DecryptCbc(input, DefaultIv, output, PaddingMode.None);
    }

    private sealed class CsafBlockBinarySource : IBinarySource
    {
        private const int BlockSize = 0x1000;
        private readonly IBinarySource _file;
        private readonly byte[] _masterKey;
        private readonly long _start;
        private readonly long _length;
        private readonly byte[] _blockBuf = new byte[BlockSize];
        private long _cachedBlockStart = -1;
        private int _cachedBlockLen;
        private int _disposed;

        public CsafBlockBinarySource(IBinarySource file, byte[] masterKey, long start, long length)
        {
            _file = file;
            _masterKey = masterKey;
            Bounds(start, length, file.Length);
            _start = start;
            _length = length;
        }

        public long Length => _length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (offset < 0 || offset >= _length || destination.IsEmpty) return 0;
            int maxRead = (int)Math.Min(destination.Length, _length - offset);
            int total = 0;
            long abs = checked(_start + offset);
            while (total < maxRead)
            {
                long blockStart = abs & ~0xFFFL;
                if (blockStart != _cachedBlockStart)
                {
                    int want = (int)Math.Min(BlockSize, _file.Length - blockStart);
                    if (want < BlockSize) break;
                    _file.ReadExactlyAt(blockStart, _blockBuf.AsSpan(0, want));
                    DecryptBlock(_blockBuf, _blockBuf, _masterKey, (int)(blockStart >> 12));
                    _cachedBlockStart = blockStart;
                    _cachedBlockLen = want;
                }
                int inBlock = (int)(abs & 0xFFFL);
                int avail = _cachedBlockLen - inBlock;
                if (avail <= 0) break;
                int copy = Math.Min(maxRead - total, avail);
                _blockBuf.AsSpan(inBlock, copy).CopyTo(destination.Slice(total, copy));
                total += copy;
                abs += copy;
            }
            return total;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            Bounds(offset, length, _length);
            return new CsafBlockBinarySource(_file.Slice(0, _file.Length), _masterKey, checked(_start + offset), length);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return new BinarySourceReadStream(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _file.Dispose();
        }

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0 ? _file.DisposeAsync() : ValueTask.CompletedTask;
    }
}
