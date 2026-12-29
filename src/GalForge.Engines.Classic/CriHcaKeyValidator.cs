using System.Globalization;
using GalForge.Core.Catalog;
using VGAudio.Codecs.CriHca;

namespace GalForge.Engines.Classic;

/// <summary>
/// Validates CRI HCA type-56 cipher key codes against one or more encrypted audio
/// frames, and exposes the public known-key table bundled with VGAudio (MIT).
/// </summary>
public static class CriHcaKeyValidator
{
    private const int MaxSampleFrames = 4;
    private const int MaxSampleBytes = 512 * 1024;

    public sealed class Sample
    {
        internal Sample(CriHcaAudioDecoder.HcaHeader header, byte[][] frames)
        {
            Header = header;
            Frames = frames;
        }

        internal CriHcaAudioDecoder.HcaHeader Header { get; }
        internal byte[][] Frames { get; }
        public int BlockSize => Header.BlockSize;
        public uint BlockCount => Header.BlockCount;
        public int CipherType => Header.CipherType;
        public int SampledFrames => Frames.Length;
    }

    public static Result<Sample> TryReadSample(IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 16)
                return Fail("CRI HCA 文件过短，无法读取头部。");
            if (limits.MaxMetadataBytes < 8)
                return Fail("当前资源限制过小，无法读取 HCA 头部。");

            Span<byte> head = stackalloc byte[8];
            source.ReadExactlyAt(0, head);
            if ((BinaryPrimitives.ReadUInt32BigEndian(head) & 0x7F7F7F7Fu) != 0x48434100)
                return Fail("不是 CRI HCA 文件。");
            int headerSize = BinaryPrimitives.ReadUInt16BigEndian(head[6..]);
            if (headerSize < 16 || headerSize > source.Length || headerSize > limits.MaxMetadataBytes)
                return Fail("CRI HCA 头部长度无效。");
            byte[] headerBytes = source.ReadBytesAt(0, headerSize);
            if (!CriHcaAudioDecoder.TryParseHeader(headerBytes, source.Length, out var header) || header is null)
                return Fail("CRI HCA 头部解析失败。");
            if (header.CipherType != 56)
                return Fail($"该 HCA 未使用类型 56 加密（ciph{header.CipherType}）。");
            if (header.BlockCount == 0 || header.BlockSize < 8)
                return Fail("HCA 不包含有效音频块。");
            long encodedBytes = checked((long)header.BlockCount * header.BlockSize);
            if (header.DataOffset < 0 || header.DataOffset + encodedBytes > source.Length)
                return Fail("HCA 音频块超出文件范围。");
            if (header.BlockSize > MaxSampleBytes)
                return Fail("HCA 块大小超过密钥校验样本上限。");

            int frameLimit = Math.Max(1, Math.Min(MaxSampleFrames, MaxSampleBytes / header.BlockSize));
            var frames = new List<byte[]>(frameLimit);
            var visited = new HashSet<uint>();
            int probes = 0;
            const int maxProbes = 64;

            void TryProbeFrame(uint index)
            {
                if (frames.Count >= frameLimit || probes >= maxProbes || index >= header.BlockCount || !visited.Add(index))
                    return;
                probes++;
                byte[] frame = source.ReadBytesAt(header.DataOffset + (long)index * header.BlockSize, header.BlockSize);
                if (IsInformativeFrame(frame))
                    frames.Add(frame);
            }

            if (header.BlockCount <= maxProbes)
            {
                for (uint i = 0; i < header.BlockCount && frames.Count < frameLimit; i++)
                    TryProbeFrame(i);
            }
            else
            {
                for (uint i = 0; i < 8 && frames.Count < frameLimit; i++)
                    TryProbeFrame(i);

                uint remaining = header.BlockCount - 8;
                int strideProbes = maxProbes - 8;
                for (int s = 0; s < strideProbes && frames.Count < frameLimit && probes < maxProbes; s++)
                {
                    uint index = 8 + (uint)((long)s * (remaining - 1) / Math.Max(1, strideProbes - 1));
                    TryProbeFrame(index);
                }
            }
            if (frames.Count == 0)
                return Fail("HCA 样本中没有可校验的非空音频块。");
            return Result<Sample>.Ok(new Sample(header, frames.ToArray()));
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return Fail(ex.Message);
        }
    }

    public static Result<Sample> TryReadSample(byte[] data, ResourceLimits limits)
    {
        using var source = new MemoryBinarySource(data);
        return TryReadSample(source, limits);
    }

    public static RuntimeKeyValidation ValidateCode(Sample sample, ulong keyCode)
    {
        if (keyCode == 0 || sample.Frames.Length == 0) return RuntimeKeyValidation.Invalid;
        var workspace = _workspace ??= new FastWorkspace();
        byte[] table = workspace.Table;
        BuildDecryptionTable(keyCode, table, workspace.RawTable);

        // Fast rejection: a non-empty HCA frame always begins with the 0xFFFF marker.
        foreach (byte[] frame in sample.Frames)
        {
            if (frame.Length < 2 || table[frame[0]] != 0xFF || table[frame[1]] != 0xFF)
                return RuntimeKeyValidation.Invalid;
        }

        int maxFrameLength = 0;
        foreach (byte[] frame in sample.Frames)
            if (frame.Length > maxFrameLength) maxFrameLength = frame.Length;
        if (workspace.Buffer.Length != maxFrameLength)
            workspace.Buffer = new byte[maxFrameLength];
        byte[] buffer = workspace.Buffer;

        // Fast syntactic pass over every sampled frame; almost all wrong keys
        // fail on the first frame without allocating or synthesizing audio.
        foreach (byte[] frame in sample.Frames)
        {
            DecryptInto(table, frame, buffer);
            if (buffer[0] != 0xFF || buffer[1] != 0xFF)
                return RuntimeKeyValidation.Invalid;
            try
            {
                if (!TrySyntaxValidate(sample, buffer, workspace))
                    return RuntimeKeyValidation.Invalid;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
                return RuntimeKeyValidation.Invalid;
            }
        }

        // A small fraction of wrong keys can pass the bitstream syntax; verify
        // full decoded output and reject heavily clipped noise.
        bool anyNonEmpty = false;
        foreach (byte[] frame in sample.Frames)
        {
            DecryptInto(table, frame, buffer);
            try
            {
                if (!CriHcaAudioDecoder.ValidateDecryptedFrame(
                        sample.Header, workspace.Channels, workspace.AthTable, buffer, out _, out bool frameEmpty))
                {
                    return RuntimeKeyValidation.Invalid;
                }
                anyNonEmpty |= !frameEmpty;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
                return RuntimeKeyValidation.Invalid;
            }
        }
        if (!anyNonEmpty)
            return RuntimeKeyValidation.Invalid;

        return new RuntimeKeyValidation(
            true,
            true,
            $"CRI HCA 类型 56 解密与帧校验通过（{sample.Frames.Length} 帧，块校验和一致）",
            0.99);

        static void DecryptInto(byte[] table, byte[] frame, byte[] destination)
        {
            for (int i = 0; i < frame.Length - 2; i++)
                destination[i] = table[frame[i]];
            destination[frame.Length - 2] = 0;
            destination[frame.Length - 1] = 0;
        }
    }

    private sealed class FastWorkspace
    {
        public CriHcaAudioDecoder.HcaHeader? Header;
        public CriHcaAudioDecoder.HcaChannel[] Channels = [];
        public byte[] AthTable = [];
        public byte[] Buffer = [];
        public byte[] Table = new byte[256];
        public byte[] RawTable = new byte[256];
    }

    private static readonly byte[][] Rows = BuildRows();

    private static byte[][] BuildRows()
    {
        byte[][] rows = new byte[256][];
        for (int seed = 0; seed < 256; seed++)
        {
            byte[] row = new byte[16];
            int value = seed >> 4;
            int mult = ((seed & 1) << 3) | 5;
            int add = (seed & 0xE) | 1;
            for (int i = 0; i < 16; i++)
            {
                value = (value * mult + add) % 16;
                row[i] = (byte)value;
            }
            rows[seed] = row;
        }
        return rows;
    }

    // Matches VGAudio's CriHcaKey table derivation (MIT) without allocating
    // a full key object for every candidate code tested during scanning.
    private static void BuildDecryptionTable(ulong keyCode, byte[] table, byte[] raw)
    {
        ulong key = keyCode - 1;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, key);
        Span<byte> columnSeeds = stackalloc byte[16]
        {
            bytes[1],
            (byte)(bytes[6] ^ bytes[1]),
            (byte)(bytes[2] ^ bytes[3]),
            bytes[2],
            (byte)(bytes[1] ^ bytes[2]),
            (byte)(bytes[3] ^ bytes[4]),
            bytes[3],
            (byte)(bytes[2] ^ bytes[3]),
            (byte)(bytes[4] ^ bytes[5]),
            bytes[4],
            (byte)(bytes[3] ^ bytes[4]),
            (byte)(bytes[5] ^ bytes[6]),
            bytes[5],
            (byte)(bytes[4] ^ bytes[5]),
            (byte)(bytes[6] ^ bytes[1]),
            bytes[6]
        };
        byte[] row = Rows[bytes[0]];
        for (int i = 0; i < 16; i++)
        {
            byte[] column = Rows[columnSeeds[i]];
            int high = row[i] << 4;
            int offset = i << 4;
            for (int j = 0; j < 16; j++)
                raw[offset + j] = (byte)(high | column[j]);
        }
        int b = 0;
        int target = 1;
        for (int i = 0; i < 256; i++)
        {
            b = (b + 17) & 0xFF;
            byte value = raw[b];
            if (value == 0 || value == 255) continue;
            table[target++] = value;
        }
        table[0] = 0;
        table[255] = 255;
    }

    [ThreadStatic]
    private static FastWorkspace? _workspace;


    private static bool TrySyntaxValidate(Sample sample, byte[] block, FastWorkspace workspace)
    {
        if (!ReferenceEquals(workspace.Header, sample.Header))
        {
            workspace.Header = sample.Header;
            workspace.Channels = CriHcaAudioDecoder.CreateChannels(sample.Header);
            workspace.AthTable = CriHcaAudioDecoder.BuildAthTable(
                sample.Header.AthType, sample.Header.SampleRate);
        }

        var header = sample.Header;
        var bits = new CriHcaAudioDecoder.HcaBitReader(block, block.Length - 2);
        if (bits.GetBits(16) != 0xFFFF) return false;
        int noiseLevel = bits.GetBits(9);
        int boundary = bits.GetBits(7);
        int t = (noiseLevel << 8) - boundary;
        var channels = workspace.Channels;
        for (int c = 0; c < channels.Length; c++)
        {
            if (!channels[c].Decode1(bits, header.R9, t, workspace.AthTable) || bits.Overrun)
                return false;
        }
        for (int i = 0; i < 8; i++)
        {
            for (int c = 0; c < channels.Length; c++)
                channels[c].Decode2(bits);
            if (bits.Overrun) return false;
        }

        bool frameEmpty = noiseLevel == 0;
        if (frameEmpty)
        {
            for (int c = 0; c < channels.Length; c++)
            {
                if (channels[c].ScaleFactorDeltaBits == 0) continue;
                frameEmpty = false;
                break;
            }
        }
        if (frameEmpty) return false;
        int remainingBits = block.Length * 8 - bits.Position;
        if (remainingBits is >= 16 and <= 128) return true;
        return noiseLevel == 0 && remainingBits >= 16;
    }

    public static RuntimeKeyValidation ValidateHex(Sample sample, string? value)
    {
        if (!TryParseKeyCode(value, out ulong code)) return RuntimeKeyValidation.Invalid;
        return ValidateCode(sample, code);
    }

    public static bool TryParseKeyCode(string? value, out ulong code)
    {
        code = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        return CriHcaAudioDecoder.TryReadKeyCode(value, out code);
    }

    public static string FormatKeyCode(ulong keyCode) =>
        "0x" + keyCode.ToString("X", CultureInfo.InvariantCulture);

    /// <summary>
    /// Tries the public known-key list shipped by VGAudio (MIT). This does not
    /// store any per-title keys in the GalForge source tree or scheme catalog.
    /// </summary>
    public static bool TryKnownKey(Sample sample, out ulong keyCode, out string evidence)
    {
        keyCode = 0;
        evidence = string.Empty;
        int matches = 0;
        ulong firstKeyCode = 0;
        foreach (var key in CriHcaEncryption.Keys)
        {
            if (matches == 1 && key.KeyCode == firstKeyCode) continue;
            RuntimeKeyValidation validation = ValidateCode(sample, key.KeyCode);
            if (!validation.IsValid) continue;
            matches++;
            if (matches == 1)
            {
                firstKeyCode = key.KeyCode;
                keyCode = key.KeyCode;
                evidence = $"{validation.Evidence}（内置公开已知密钥表）";
            }
            else
            {
                break;
            }
        }
        // A very short or sparse sample can be matched by multiple tables; do not
        // guess when the sample cannot disambiguate a single key.
        if (matches == 1) return true;
        keyCode = 0;
        evidence = string.Empty;
        return false;
    }

    private static bool IsInformativeFrame(byte[] frame)
    {
        if (frame.Length < 8 || CriHcaAudioDecoder.ComputeChecksum(frame) != 0)
            return false;

        int nonInvariant = 0;
        int distinct = 0;
        byte first = 0;
        for (int i = 2; i < frame.Length - 2; i++)
        {
            byte b = frame[i];
            if (b is 0 or 255) continue;
            nonInvariant++;
            if (distinct == 0)
            {
                first = b;
                distinct = 1;
            }
            else if (b != first)
            {
                distinct = 2;
            }
            if (nonInvariant >= 4 && distinct >= 2)
                return true;
        }
        return false;
    }

    private static Result<Sample> Fail(string message) =>
        Result<Sample>.Fail(DiagnosticCode.MalformedData, message);
}
