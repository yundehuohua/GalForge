using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Catalog;

namespace GalForge.Application;

internal sealed record RuntimeProbeStackSnapshot(
    string ArchivePath,
    ulong StackAddress,
    ulong CallerAddress,
    byte[] Data);

internal sealed class RuntimeProbeSession : IAsyncDisposable
{
    private const uint EventMagic = 0x45504647;
    private const uint FileMagic = 0x31504647;
    private const int HeaderLength = 84;
    private const int MaxTraceBytes = 64 * 1024 * 1024;
    private const int MaxTraceEvents = 512;

    private RuntimeProbeSession(
        string directory,
        string payloadPath,
        string configPath,
        string eventPath,
        string? injector32Path)
    {
        DirectoryPath = directory;
        PayloadPath = payloadPath;
        ConfigXmlPath = configPath;
        EventPath = eventPath;
        Injector32Path = injector32Path;
    }

    public string DirectoryPath { get; }
    public string PayloadPath { get; }
    public string ConfigXmlPath { get; }
    public string EventPath { get; }
    public string? Injector32Path { get; }

    public static async ValueTask<RuntimeProbeSession> CreateAsync(
        RuntimeKeyExtractionRequest request,
        string? customProbeDllPath,
        bool is32BitTarget,
        CancellationToken cancellationToken,
        bool includeInjector32 = true)
    {
        string root = Path.Combine(Path.GetTempPath(), "GalForge", "runtime-probe");
        await CleanupStaleAsync(root, cancellationToken).ConfigureAwait(false);
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string payloadPath = Path.Combine(directory, "GalForge.Probe.dll");

        if (!string.IsNullOrWhiteSpace(customProbeDllPath))
        {
            File.Copy(Path.GetFullPath(customProbeDllPath), payloadPath, overwrite: true);
        }
        else
        {
            await NativeProbeAssets.WriteEmbeddedPayloadAsync(payloadPath, is32BitTarget, cancellationToken)
                .ConfigureAwait(false);
        }

        string? injector32Path = null;
        if (is32BitTarget && includeInjector32)
        {
            injector32Path = Path.Combine(directory, "GalForge.Inject32.exe");
            await NativeProbeAssets.WriteEmbeddedInjector32Async(injector32Path, cancellationToken)
                .ConfigureAwait(false);
        }

        string eventPath = Path.Combine(directory, "events.bin");
        string configPath = Path.Combine(directory, "galforge-probe.cfg");
        int lifetime = Math.Clamp(request.StartupDelayMilliseconds / 1000 + 30, 30, 300);
        string extensions = request.FormatId.ToLowerInvariant() switch
        {
            "archive.xp3" => ".xp3;.tpm;.tjs",
            "archive.siglus.pck" => ".pck;.tpm;.tjs",
            "archive.catsystem2.int" => ".int;.tjs",
            "archive.entis.noa" => ".noa;.dat;.bin",
            "media.rpgmaker" => ".rpgmvp;.rpgmvo;.rpgmvm;.png_;.ogg_;.m4a_",
            "archive.lucifen.lpk" => ".lpk;.sob;.tjs",
            _ => ".xp3;.pck;.int;.lpk;.tpm;.tjs;.arc;.dat;.pak;.bin"
        };
        string config =
            "GFP1\r\n" +
            $"EVENT={eventPath}\r\n" +
            $"EXT={extensions}\r\n" +
            "EVENTS=512\r\n" +
            $"LIFETIME={lifetime}\r\n" +
            "STACK=8192\r\n";
        await File.WriteAllTextAsync(
            configPath,
            config,
            new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
            cancellationToken).ConfigureAwait(false);
        return new RuntimeProbeSession(directory, payloadPath, configPath, eventPath, injector32Path);
    }

    public async ValueTask<IReadOnlyList<RuntimeProbeStackSnapshot>> ReadSnapshotsAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(EventPath)) return [];
        await using var stream = new FileStream(
            EventPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length < 8 || stream.Length > MaxTraceBytes) return [];
        byte[] data = new byte[(int)stream.Length];
        int offset = 0;
        while (offset < data.Length)
        {
            int read = await stream.ReadAsync(data.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            offset += read;
        }
        if (offset < 8) return [];
        return ParseTrace(data.AsSpan(0, offset));
    }

    internal static IReadOnlyList<RuntimeProbeStackSnapshot> ParseTrace(ReadOnlySpan<byte> span)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(span[..4]) != FileMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4)) != 1)
            return [];

        var snapshots = new List<RuntimeProbeStackSnapshot>();
        int position = 8;
        while (position + HeaderLength <= span.Length && snapshots.Count < MaxTraceEvents)
        {
            ReadOnlySpan<byte> header = span.Slice(position, HeaderLength);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[..4]) != EventMagic) break;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            if (version != 1) break;
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
            uint actual = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));
            ulong caller = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(36, 8));
            ulong stackAddress = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(60, 8));
            int previewLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(68, 4)));
            int pathChars = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(72, 4)));
            int stackLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(76, 4)));
            long payloadLength = (long)pathChars * 2 + previewLength + stackLength;
            if (previewLength < 0 || previewLength > 1024 || pathChars < 0 || pathChars > 32768 ||
                stackLength < 0 || stackLength > 1024 * 1024 ||
                payloadLength < 0 || position + HeaderLength + payloadLength > span.Length)
                break;

            int content = position + HeaderLength;
            string path = pathChars > 0
                ? Encoding.Unicode.GetString(span.Slice(content, pathChars * 2))
                : string.Empty;
            content += pathChars * 2 + previewLength;
            byte[] stack = span.Slice(content, stackLength).ToArray();
            if (type == 1 && actual > 0 && stack.Length > 0)
                snapshots.Add(new RuntimeProbeStackSnapshot(path, stackAddress, caller, stack));
            position += HeaderLength + (int)payloadLength;
        }
        return snapshots;
    }

    public void CleanupDataFiles()
    {
        foreach (string path in new[] { ConfigXmlPath, EventPath })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        CleanupDataFiles();
        try
        {
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return ValueTask.CompletedTask;
    }

    private static async ValueTask CleanupStaleAsync(string root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root)) return;
        DateTime threshold = DateTime.UtcNow.AddDays(-1);
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < threshold)
                        Directory.Delete(directory, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        await ValueTask.CompletedTask;
    }
}

internal static class NativeProbeAssets
{
    private const string X64ResourceName = "GalForge.NativeProbe.dll";
    private const string X86ResourceName = "GalForge.NativeProbe.x86.dll";
    private const string Injector32ResourceName = "GalForge.Inject32.exe";

    public static bool HasEmbeddedPayload => HasResource(X64ResourceName);
    public static bool HasEmbeddedX86Payload => HasResource(X86ResourceName);
    public static bool HasEmbeddedInjector32 => HasResource(Injector32ResourceName);
    public static bool HasEmbeddedProxyDll(string dllName, bool x86) =>
        HasResource(ProxyResourceName(dllName, x86));

    public static bool MatchesEmbeddedProxyDll(string dllName, bool x86, string path)
    {
        try
        {
            using Stream? resource = typeof(NativeProbeAssets).Assembly.GetManifestResourceStream(
                ProxyResourceName(dllName, x86));
            if (resource is null || !File.Exists(path)) return false;
            using var file = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (resource.Length != file.Length) return false;
            byte[] left = new byte[4096];
            byte[] right = new byte[4096];
            while (true)
            {
                int leftRead = resource.Read(left, 0, left.Length);
                int rightRead = file.Read(right, 0, right.Length);
                if (leftRead != rightRead) return false;
                if (leftRead == 0) return true;
                if (!left.AsSpan(0, leftRead).SequenceEqual(right.AsSpan(0, rightRead))) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async ValueTask WriteEmbeddedProxyDllAsync(
        string dllName,
        string destination,
        bool x86,
        CancellationToken cancellationToken)
    {
        string resourceName = ProxyResourceName(dllName, x86);
        if (!HasResource(resourceName))
            throw new InvalidOperationException($"当前构建未嵌入 {dllName} 代理 DLL。");
        await WriteResourceAsync(resourceName, destination, cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask WriteEmbeddedPayloadAsync(
        string destination,
        bool x86,
        CancellationToken cancellationToken)
        => await WriteResourceAsync(x86 ? X86ResourceName : X64ResourceName, destination, cancellationToken)
            .ConfigureAwait(false);

    public static async ValueTask WriteEmbeddedInjector32Async(
        string destination,
        CancellationToken cancellationToken)
        => await WriteResourceAsync(Injector32ResourceName, destination, cancellationToken)
            .ConfigureAwait(false);

    private static bool HasResource(string resourceName)
    {
        using Stream? stream = typeof(NativeProbeAssets).Assembly.GetManifestResourceStream(resourceName);
        return stream is not null;
    }

    private static string ProxyResourceName(string dllName, bool x86)
    {
        string safeName = Path.GetFileName(dllName).ToLowerInvariant();
        return $"GalForge.Proxy.{(x86 ? "x86" : "x64")}.{safeName}";
    }

    private static async ValueTask WriteResourceAsync(
        string resourceName,
        string destination,
        CancellationToken cancellationToken)
    {
        await using Stream? source = typeof(NativeProbeAssets).Assembly.GetManifestResourceStream(resourceName);
        if (source is null)
            throw new InvalidOperationException("当前构建未嵌入内置原生探针 DLL。");
        await using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous);
        await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }
}
