using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>A model and its related files form a virtual folder, without running a Cubism runtime.</summary>
public sealed class Live2DModelFormat() : ClassicFormat("archive.live2d", "Live2D Cubism", "Live2D",
    ".moc", ".moc3", ".model.json", ".model3.json"), ICompanionGroupFormat
{
    private static bool Is(string text, string suffix) => text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 4 || source.Length < 8) return false;
        if (Is(name, ".moc3")) return Magic(source, "MOC3"u8);
        if (Is(name, ".moc")) return Magic(source, "moc"u8);
        bool v3 = Is(name, ".model3.json");
        if (!v3 && !Is(name, ".model.json")) return false;
        var bytes = source.ReadBytesAt(0, (int)Math.Min(source.Length, Math.Min(65536, limits.MaxProbeBytes)));
        var text = bytes.AsSpan();
        return v3 ? text.IndexOf("\"FileReferences\""u8) >= 0 && text.IndexOf("\"Moc\""u8) >= 0
            : text.IndexOf("\"model\""u8) >= 0 && text.IndexOf("\"textures\""u8) >= 0;
    }

    private sealed record Member(string Path, string Role, long? Size, string? Error);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits));
            var leaf = Path.GetFileName(virtualName);
            bool manifest = Is(leaf, ".json");
            var members = new List<Member>();
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            long metadata = 0;
            void Add(string path, string role)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(path.Length is > 0 and <= 4096);
                var safe = SafePathValidator.NormalizeRelativePath(path);
                if (!safe.IsSuccess) throw new FormatFailure(DiagnosticCode.PathValidationFailed, "Unsafe Live2D asset path.");
                path = safe.Value;
                bool valid = role switch
                {
                    "model" => Is(path, ".moc") || Is(path, ".moc3"),
                    "texture" => Is(path, ".png") || Is(path, ".jpg") || Is(path, ".jpeg") || Is(path, ".webp"),
                    "sound" => Is(path, ".wav") || Is(path, ".ogg") || Is(path, ".mp3"),
                    "motion" => Is(path, ".motion3.json") || Is(path, ".mtn"),
                    "manifest" => Is(path, ".model.json") || Is(path, ".model3.json"),
                    _ => Is(path, ".json")
                };
                Require(valid, $"Unexpected Live2D {role} extension.");
                if (paths.TryAdd(path, role))
                {
                    Size(paths.Count, context.Limits.MaxEntryCount);
                    Size(metadata += 2L * path.Length + 64, context.Limits.MaxMetadataBytes);
                }
            }

            Add(leaf, manifest ? "manifest" : "model");
            var resolver = context.CompanionResolver;
            if (manifest)
                ReadManifest(source, Is(leaf, ".model3.json"), context, Add);
            else if (resolver != null)
            {
                string stem = Path.GetFileNameWithoutExtension(leaf);
                var siblings = await resolver.ListSiblingsAsync("", context.CancellationToken).ConfigureAwait(false);
                string manifestName = stem + (Is(leaf, ".moc3") ? ".model3.json" : ".model.json");
                string? matching = siblings.FirstOrDefault(s => string.Equals(s, manifestName, StringComparison.OrdinalIgnoreCase));
                if (matching != null)
                {
                    var opened = await resolver.TryOpenCompanionAsync(matching, context).ConfigureAwait(false);
                    if (opened.IsSuccess)
                    {
                        using var input = opened.Value;
                        // Only use an adjacent manifest if it actually names this model.
                        try
                        {
                            if (ReadManifest(input, Is(leaf, ".moc3"), context, Add, leaf))
                                Add(matching, "manifest");
                        }
                        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
                        {
                            // A broken optional manifest must not prevent export of the standalone model.
                            paths.Clear();
                            metadata = 0;
                            Add(leaf, "model");
                            context.Diagnostics.Report(DiagnosticMessage.Warn(Failure<bool>(e, matching).Error!.Code,
                                "无法读取配套的 Live2D 清单，改用同名文件配对。", matching));
                        }
                    }
                }
                // AGE games store BMxxx.MOC[3], BMxxx01.PNG, BMxxx02.PNG and BMxxx.MTN/MOTION3.JSON.
                if (paths.Count == 1)
                {
                    try { AddMatchingFiles(siblings, stem, Add, context.CancellationToken); }
                    catch (FormatFailure ex) when (ex.Code == DiagnosticCode.ResourceLimitExceeded)
                    {
                        paths.Clear();
                        metadata = 0;
                        Add(leaf, "model");
                        context.Diagnostics.Report(DiagnosticMessage.Warn(ex.Code,
                            "同名配套文件超出资源限制，仅保留模型本身。", leaf));
                    }
                }
            }

            static void AddMatchingFiles(IReadOnlyList<string> names, string stem, Action<string, string> add,
                CancellationToken cancellationToken)
            {
                foreach (var sibling in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!sibling.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || sibling.Length > stem.Length + 24)
                        continue;
                    string suffix = sibling[stem.Length..];
                    if (Is(suffix, ".png"))
                    {
                        string id = suffix[..^4];
                        if (id.Length == 0 || (id.Length == 2 && id.All(char.IsAsciiDigit))) add(sibling, "texture");
                    }
                    else if (suffix.ToLowerInvariant() is ".mtn" or ".motion3.json") add(sibling, "motion");
                }
            }

            foreach (var (path, role) in paths)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (path == leaf) members.Add(new(path, role, source.Length, null));
                else
                {
                    if (resolver == null) throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing Live2D companion resolver.");
                    var opened = await resolver.TryOpenCompanionAsync(path, context).ConfigureAwait(false);
                    if (!opened.IsSuccess)
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        members.Add(new(path, role, null, opened.Error!.Message));
                        context.Diagnostics.Report(DiagnosticMessage.Warn(opened.Error.Code, opened.Error.Message, path));
                        continue;
                    }
                    using var input = opened.Value;
                    members.Add(new(path, role, input.Length, null));
                }
            }
            return Result<IArchiveSession>.Ok(new Session(this, source, leaf, members, resolver));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return Failure<IArchiveSession>(e, virtualName); }
    }

    private static bool ReadManifest(IBinarySource s, bool v3, OperationContext c, Action<string, string> add,
        string? expectedModel = null)
    {
        byte[] data = Bytes(s, 0, s.Length, Math.Min(c.Limits.MaxMetadataBytes, c.Limits.MaxMemoryCacheBytes), c.CancellationToken);
        int skip = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var doc = JsonDocument.Parse(data.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 24 });
        JsonElement root = doc.RootElement;
        if (v3) root = Field(root, "FileReferences");
        string model = Text(Field(root, v3 ? "Moc" : "model"));
        if (expectedModel != null)
        {
            var path = SafePathValidator.NormalizeRelativePath(model);
            if (!path.IsSuccess || !path.Value.Equals(expectedModel, StringComparison.OrdinalIgnoreCase)) return false;
        }
        add(model, "model");
        if (root.TryGetProperty(v3 ? "Textures" : "textures", out var textures))
        {
            Require(textures.ValueKind == JsonValueKind.Array);
            foreach (var file in textures.EnumerateArray()) add(Text(file), "texture");
        }
        foreach (string field in v3 ? new[] { "Physics", "Pose", "UserData", "DisplayInfo" } : new[] { "physics", "pose" })
            if (root.TryGetProperty(field, out var path)) add(Text(path), field);
        string fileKey = v3 ? "File" : "file";
        if (root.TryGetProperty(v3 ? "Expressions" : "expressions", out var expressions))
        {
            Require(expressions.ValueKind == JsonValueKind.Array);
            foreach (var expression in expressions.EnumerateArray()) add(Text(Field(expression, fileKey)), "expression");
        }
        if (root.TryGetProperty(v3 ? "Motions" : "motions", out var motions))
        {
            Require(motions.ValueKind == JsonValueKind.Object);
            foreach (var group in motions.EnumerateObject())
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(group.Value.ValueKind == JsonValueKind.Array);
                foreach (var motion in group.Value.EnumerateArray())
                {
                    add(Text(Field(motion, fileKey)), "motion");
                    if (motion.TryGetProperty(v3 ? "Sound" : "sound", out var sound)) add(Text(sound), "sound");
                }
            }
        }

        return true;

        static JsonElement Field(JsonElement obj, string key)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var field))
                throw new InvalidDataException($"Missing Live2D field {key}.");
            return field;
        }
        static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException("Invalid Live2D filename.");
    }

    private sealed class Session(Live2DModelFormat format, IBinarySource model, string leaf, List<Member> members,
        ICompanionResolver? resolver) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => leaf;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < members.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var m = members[i];
                var meta = new Dictionary<string, string> { ["live2d.role"] = m.Role };
                if (m.Error != null) meta["unavailableReason"] = m.Error;
                yield return new(new(i), m.Path, m.Path, m.Size, m.Size,
                    m.Error == null ? ArchiveEntryCapabilities.RandomAccess | ArchiveEntryCapabilities.Extract
                        : ArchiveEntryCapabilities.None, Metadata: meta);
            }
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            if ((ulong)entryId.Value >= (ulong)members.Count)
                return Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, "Unknown Live2D entry.");
            var m = members[(int)entryId.Value];
            if (m.Error != null) return Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, m.Error, m.Path);
            if (m.Size > context.Limits.MaxExtractionBytes)
                return Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Live2D entry exceeds budget.");
            if (m.Path == leaf) return Result<IBinarySource>.Ok(model.Slice(0, model.Length));
            var result = await resolver!.TryOpenCompanionAsync(m.Path, context).ConfigureAwait(false);
            if (result.IsSuccess && result.Value.Length != m.Size)
            {
                result.Value.Dispose();
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Live2D asset changed. Reopen the model.", m.Path);
            }
            return result;
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var open = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!open.IsSuccess) return open.MapFailure<Stream>();
            using var data = open.Value;
            return Result<Stream>.Ok(data.OpenRead());
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? model.DisposeAsync() : ValueTask.CompletedTask;
    }
}
