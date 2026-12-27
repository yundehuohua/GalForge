using System.Buffers.Binary;
using System.IO.Compression;
using GalForge.Core.Catalog;

namespace GalForge.Engines.Tests.Classic;

public sealed class Hxv4NameRecoveryTests
{
    private static readonly byte[] Parameters =
        Convert.FromHexString("00010203040506070001020304050102000134127856");

    [Fact]
    public async Task RecoveredNamesUsePlaceholdersNeighborsAndMagicFallbacks()
    {
        SyntheticScheme scheme = BuildScheme();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];
        byte[] largeTlg = new byte[2 * 1024 * 1024 + 16];
        "TLG"u8.CopyTo(largeTlg);
        string manifest = """
            %[
              "stages" => %[
                "bg00" => %["image" => "bg00TIME",],
                "bg01" => %["image" => "bg01TIME",],
              ],
              "ref" => "scenario/chapter1.ks",
              "config" => "stageinfo.tjs",
            ]
            """;
        var specs = new[]
        {
            new Spec("stageinfo.tjs", KiriText(manifest), "/"),
            new Spec("bg00a.png", png, "/"),
            new Spec("bg01a.png", png, "/"),
            new Spec("bg02a.png", png, "/"),
            new Spec("unreferenced_xyz.png", png, "/"),
            new Spec("secret_blob", [1, 2, 3, 4, 0, 0, 0, 0, 9, 8, 7, 6], "/"),
            new Spec("chapter1.ks", KiriText("// chapter"), "scenario"),
            new Spec("large_untracked.tlg", largeTlg, "/"),
        };
        byte[] archive = BuildHxv4Archive(scheme, specs);

        var diagnostics = new ListDiagnosticSink();
        await using var source = new MemoryBinarySource(archive);
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", scheme.Json);
        var opened = await new Xp3ArchiveFormat().OpenAsync(
            "test.xp3",
            source,
            new OperationContext { Keys = keys, Diagnostics = diagnostics });
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using IArchiveSession session = opened.Value;
        var names = await EnumerateNamesAsync(session);

        Assert.Contains("stageinfo.tjs", names);
        Assert.Contains("bg00a.png", names);
        Assert.Contains("bg01a.png", names);
        Assert.Contains("bg02a.png", names);
        Assert.Contains("scenario/chapter1.ks", names);
        Assert.Contains("hxv4/00000005.png", names);
        Assert.Contains("hxv4/00000006.bin", names);
        Assert.Contains("hxv4/00000008.tlg", names);
        Assert.Equal(8, names.Count);
        Assert.Contains(diagnostics.Snapshot(), message => message.Message.Contains("名称恢复"));
    }

    [Fact]
    public async Task CompanionSiblingArchiveSuppliesMissingName()
    {
        SyntheticScheme scheme = BuildScheme();
        var specs = new[]
        {
            new Spec("stageinfo.tjs", [1, 2, 3, 4, 0, 0, 0, 0, 9, 8, 7, 6], "/"),
        };
        byte[] archive = BuildHxv4Archive(scheme, specs);
        byte[] sibling = BuildPlainXp3(
            [("notes.txt", Encoding.Latin1.GetBytes("load(\"stageinfo.tjs\");"))]);

        await using var source = new MemoryBinarySource(archive);
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", scheme.Json);
        var opened = await new Xp3ArchiveFormat().OpenAsync(
            "test.xp3",
            source,
            new OperationContext
            {
                Keys = keys,
                CompanionResolver = new FakeCompanionResolver(new Dictionary<string, byte[]>
                {
                    ["data.xp3"] = sibling,
                }),
            });
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using IArchiveSession session = opened.Value;

        Assert.Equal(["stageinfo.tjs"], await EnumerateNamesAsync(session));
    }

    [Fact]
    public async Task RecursivePsbAndPbdLayerReferencesSupplyNames()
    {
        SyntheticScheme scheme = BuildScheme();
        byte[] pbd = BuildNs0Pbd(layerId: 1346);
        byte[] tlg = [.. "TLG"u8, .. new byte[13]];
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        var specs = new[]
        {
            new Spec("at_a_0.pbd", pbd, "/"),
            new Spec("at_a_0_1346.tlg", tlg, "/"),
            new Spec("psb_ref.png", png, "/"),
        };
        byte[] archive = BuildHxv4Archive(scheme, specs);

        await using var source = new MemoryBinarySource(archive);
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", scheme.Json);
        var opened = await new Xp3ArchiveFormat().OpenAsync(
            "test.xp3",
            source,
            new OperationContext
            {
                Keys = keys,
                CompanionResolver = new FakeCompanionResolver(new Dictionary<string, byte[]>
                {
                    ["at_a_0.pbd"] = pbd,
                    ["unencrypted/scenario.scn"] = BuildPsbWithString("psb_ref"),
                }),
            });
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using IArchiveSession session = opened.Value;
        var names = await EnumerateNamesAsync(session);

        Assert.Contains("at_a_0.pbd", names);
        Assert.Contains("at_a_0_1346.tlg", names);
        Assert.Contains("psb_ref.png", names);
    }

    [Fact]
    public async Task SidecarSliExtendsRecoveredAudioName()
    {
        SyntheticScheme scheme = BuildScheme();
        byte[] ogg = [.. "OggS"u8, .. new byte[12]];
        byte[] sli = Encoding.UTF8.GetBytes("#2.00\n# Sound Loop Information (utf-8)\n");
        byte[] archive = BuildHxv4Archive(scheme,
        [
            new Spec("bgm01.ogg", ogg, "/"),
            new Spec("bgm01.ogg.sli", sli, "/"),
        ]);

        await using var source = new MemoryBinarySource(archive);
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", "xp3_cxdec_scheme", scheme.Json);
        var opened = await new Xp3ArchiveFormat().OpenAsync(
            "test.xp3",
            source,
            new OperationContext
            {
                Keys = keys,
                CompanionResolver = new FakeCompanionResolver(new Dictionary<string, byte[]>
                {
                    ["bgm01.ogg"] = ogg,
                }),
            });
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using IArchiveSession session = opened.Value;

        Assert.Equal(["bgm01.ogg", "bgm01.ogg.sli"], await EnumerateNamesAsync(session));
    }

    [Fact]
    public void DecodesNs0PbdLayerIds()
    {
        byte[] pbd = BuildNs0Pbd(layerId: 1346);
        Assert.True(PbdDecoder.TryDecode(pbd, out byte[] plain));
        Assert.True(PbdDecoder.TryReadLayerIds(plain, out IReadOnlyList<int> ids));
        Assert.Contains(1346, ids);
    }

    private static async Task<List<string>> EnumerateNamesAsync(IArchiveSession session)
    {
        var names = new List<string>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(OperationContext.Default))
            names.Add(entry.OriginalName);
        return names;
    }

    private static SyntheticScheme BuildScheme()
    {
        Hxv4DerivedShared shared = Hxv4Crypto.DeriveShared(
            Parameters,
            "Warning! synthetic author rights.",
            "Synthetic Bootstrap (C) Test.");
        byte[] nonce0 = Hxv4Crypto.DeriveNonce0(
            Encoding.Unicode.GetBytes("{SyntheticUnique}"),
            [1, 2, 3, 4, 5, 6, 7, 8]);
        uint holderLow = BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(0, 4));
        uint holderHigh = BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(4, 4));
        uint[] table = Hxv4Crypto.DeriveControlTable(Parameters, shared.Material);
        string json = Hxv4Crypto.SerializeScheme(new Hxv4SchemeParameters(
            shared.Key,
            nonce0,
            shared.Nonce1,
            Parameters,
            table,
            holderLow,
            holderHigh));
        return new SyntheticScheme(
            json,
            shared.Key,
            nonce0,
            shared.Nonce1,
            Parameters,
            table,
            holderLow,
            holderHigh);
    }

    private static byte[] BuildHxv4Archive(SyntheticScheme scheme, IReadOnlyList<Spec> specs)
    {
        var manager = new Hxv4NativeFilterManager(
            scheme.ParameterBytes, scheme.Table, scheme.HolderLow, scheme.HolderHigh);
        var bodies = new List<byte[]>();
        var fileChunks = new List<byte[]>();
        var entriesByDirectory = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        long bodyOffset = 19;

        for (int index = 0; index < specs.Count; index++)
        {
            uint id = (uint)(index + 1);
            ulong entryKey = 0x1122334455667788UL + id;
            Spec spec = specs[index];
            byte[] body = (byte[])spec.Content.Clone();
            manager.ApplyEntry(entryKey, 0, body);
            bodies.Add(body);

            string fakeName = FakeName(id);
            byte[] info =
            [
                .. I(unchecked((int)0x80000000u)),
                .. L(body.Length),
                .. L(body.Length),
                .. BitConverter.GetBytes((ushort)fakeName.Length),
                .. Encoding.Unicode.GetBytes(fakeName),
            ];
            byte[] segm = Chunk("segm", [.. I(0), .. L(bodyOffset), .. L(body.Length), .. L(body.Length)]);
            fileChunks.Add(Chunk("File", [.. Chunk("info", info), .. segm]));
            bodyOffset += body.Length;

            if (!entriesByDirectory.TryGetValue(spec.Directory, out List<byte[]>? entries))
                entriesByDirectory[spec.Directory] = entries = new List<byte[]>();
            entries.Add(HxBytes(Hxv4Names.FilenameHash(spec.Name)));
            entries.Add(HxArray([HxLong(id), HxLong(unchecked((long)entryKey))]));
        }

        var rootItems = new List<byte[]>();
        foreach ((string directory, List<byte[]> entries) in entriesByDirectory)
        {
            rootItems.Add(HxBytes(Hxv4Names.PathHash(directory)));
            rootItems.Add(HxArray(entries));
        }
        byte[] inflated = HxArray(rootItems);
        byte[] plaintext = [.. I(inflated.Length), .. ZLibCompress(inflated)];
        byte[] sealedPayload = Hxv4Crypto.EncryptXChaCha20Poly1305(
            scheme.Key, scheme.Nonce0, plaintext);

        byte[] BuildIndex(long payloadOffset, int payloadSize)
        {
            byte[] hxv4 = Chunk("Hxv4", [.. L(payloadOffset), .. I(payloadSize), 0, 0]);
            return [.. hxv4, .. fileChunks.SelectMany(chunk => chunk)];
        }

        long bodiesEnd = 19 + bodies.Sum(body => (long)body.Length);
        int placeholderLength = BuildIndex(0, 0).Length;
        long payloadOffsetValue = bodiesEnd + 9 + placeholderLength;
        byte[] indexBytes = BuildIndex(payloadOffsetValue, sealedPayload.Length);
        Assert.Equal(placeholderLength, indexBytes.Length);

        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(bodiesEnd),
            .. bodies.SelectMany(body => body),
            0,
            .. L(indexBytes.Length),
            .. indexBytes,
            .. sealedPayload,
        ];
    }

    private static byte[] BuildPlainXp3(IReadOnlyList<(string Name, byte[] Content)> files)
    {
        var bodies = new List<byte[]>();
        var fileChunks = new List<byte[]>();
        long bodyOffset = 19;
        foreach ((string name, byte[] content) in files)
        {
            byte[] info =
            [
                .. I(0),
                .. L(content.Length),
                .. L(content.Length),
                .. BitConverter.GetBytes((ushort)name.Length),
                .. Encoding.Unicode.GetBytes(name),
            ];
            byte[] segm = Chunk("segm", [.. I(0), .. L(bodyOffset), .. L(content.Length), .. L(content.Length)]);
            fileChunks.Add(Chunk("File", [.. Chunk("info", info), .. segm]));
            bodies.Add(content);
            bodyOffset += content.Length;
        }
        byte[] index = [.. fileChunks.SelectMany(chunk => chunk)];
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(bodyOffset),
            .. bodies.SelectMany(body => body),
            0,
            .. L(index.Length),
            .. index,
        ];
    }

    private static byte[] Chunk(string tag, byte[] data) =>
        [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

    private static string FakeName(ulong id)
    {
        var builder = new StringBuilder(5);
        do
        {
            builder.Append((char)(0x5000 + (id & 0x3FFF)));
            id >>= 14;
        }
        while (id != 0);
        return builder.ToString();
    }

    private static byte[] KiriText(string text)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(text);
        byte[] output = new byte[5 + utf16.Length];
        output[0] = 0xFE;
        output[1] = 0xFE;
        output[2] = 0x01;
        output[3] = 0xFF;
        output[4] = 0xFE;
        for (int index = 0; index < utf16.Length; index += 2)
        {
            ushort value = (ushort)(utf16[index] | (utf16[index + 1] << 8));
            ushort swapped = (ushort)(((value & 0xAAAA) >> 1) | ((value & 0x5555) << 1));
            output[5 + index] = (byte)swapped;
            output[5 + index + 1] = (byte)(swapped >> 8);
        }
        return output;
    }

    private static byte[] BuildPsbWithString(string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(value);
        const int stringsOffset = 40;
        const int tableStart = stringsOffset + 3;
        const int stringBase = tableStart + 4;
        byte[] result = new byte[stringBase + text.Length + 1];
        "PSB\0"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16, 4), stringsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), stringBase);
        result[stringsOffset] = 13;
        result[stringsOffset + 1] = 1;
        result[stringsOffset + 2] = 16;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(tableStart, 4), 0);
        text.CopyTo(result, stringBase);
        return result;
    }

    private static byte[] BuildNs0Pbd(int layerId)
    {
        using var plain = new MemoryStream();
        plain.WriteByte(0x81);
        plain.WriteByte(0);
        WriteUInt32(plain, 1);
        plain.WriteByte(0xC1);
        plain.WriteByte(0);
        WriteUInt32(plain, 2);
        WriteUtf16(plain, "layer_id");
        plain.WriteByte(4);
        plain.WriteByte(0);
        Span<byte> integer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(integer, layerId);
        plain.Write(integer);
        WriteUtf16(plain, "name");
        plain.WriteByte(2);
        plain.WriteByte(0);
        WriteUtf16(plain, "face");
        WriteUInt32(plain, 0);
        return [.. "TJS/ns0\0"u8, 0, 0, 0, 0, 0, 0, 0, 0, .. plain.ToArray()];
    }

    private static void WriteUtf16(Stream output, string value)
    {
        WriteUInt32(output, (uint)value.Length);
        output.Write(Encoding.Unicode.GetBytes(value));
    }

    private static void WriteUInt32(Stream output, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        output.Write(bytes);
    }

    private static byte[] ZLibCompress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data);
        return output.ToArray();
    }

    private static byte[] HxArray(IReadOnlyList<byte[]> items)
    {
        using var output = new MemoryStream();
        output.WriteByte(0x81);
        WriteBigEndian(output, items.Count);
        foreach (byte[] item in items) output.Write(item);
        return output.ToArray();
    }

    private static byte[] HxBytes(byte[] data)
    {
        using var output = new MemoryStream();
        output.WriteByte(0x03);
        WriteBigEndian(output, data.Length);
        output.Write(data);
        return output.ToArray();
    }

    private static byte[] HxLong(long value)
    {
        byte[] output = new byte[9];
        output[0] = 0x04;
        BinaryPrimitives.WriteInt64BigEndian(output.AsSpan(1), value);
        return output;
    }

    private static void WriteBigEndian(Stream output, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        output.Write(buffer);
    }

    private sealed record Spec(string Name, byte[] Content, string Directory);

    private sealed record SyntheticScheme(
        string Json,
        byte[] Key,
        byte[] Nonce0,
        byte[] Nonce1,
        byte[] ParameterBytes,
        uint[] Table,
        uint HolderLow,
        uint HolderHigh);

    private sealed class FakeCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
            string referencePath,
            OperationContext context) =>
            ValueTask.FromResult(
                files.TryGetValue(referencePath, out byte[]? data)
                    ? Result<IBinarySource>.Ok(new MemoryBinarySource(data))
                    : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing"));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
        {
            string[] prefix = directoryOrEmpty
                .Replace('\\', '/')
                .Trim('/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files.Keys)
            {
                string[] parts = file.Replace('\\', '/')
                    .Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length <= prefix.Length) continue;
                bool matches = true;
                for (int index = 0; index < prefix.Length; index++)
                {
                    if (!string.Equals(parts[index], prefix[index], StringComparison.OrdinalIgnoreCase))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches) names.Add(parts[prefix.Length]);
            }
            IReadOnlyList<string> result = names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            return ValueTask.FromResult(result);
        }
    }
}
