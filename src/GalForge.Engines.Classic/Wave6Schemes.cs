namespace GalForge.Engines.Classic;

internal static class Wave6Schemes
{
    private static readonly Lazy<JsonDocument?> Document = new(LoadDocument);

    internal static SchemeCache<T> CreateCache<T>(Func<T> factory) => new(factory);

    internal sealed class SchemeCache<T>(Func<T> factory)
    {
        private sealed record Entry(long Generation, T Value);
        private readonly object _gate = new();
        private volatile Entry? _entry;

        public T Value
        {
            get
            {
                // Nested lookups during a retry must neither use nor publish overlay entries.
                if (ExternalSchemeOverlay.SuppressForCurrentThread) return factory();
                Entry? entry = _entry;
                if (entry?.Generation == ExternalSchemeOverlay.Generation)
                    return entry.Value;

                lock (_gate)
                {
                    while (true)
                    {
                        long generation = ExternalSchemeOverlay.Generation;
                        if (_entry?.Generation == generation) return _entry.Value;
                        T value;
                        try { value = factory(); }
                        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException)
                        {
                            bool overlayActive = ExternalSchemeOverlay.ActiveTagCount > 0;
                            if (generation != ExternalSchemeOverlay.Generation) continue;
                            if (!overlayActive) throw;
                            System.Diagnostics.Trace.TraceWarning("Invalid external scheme, using built-in data: {0}", ex.Message);
                            using (ExternalSchemeOverlay.BeginSuppressOverlay())
                                value = factory();
                        }
                        if (generation != ExternalSchemeOverlay.Generation) continue;
                        _entry = new Entry(generation, value);
                        return value;
                    }
                }
            }
        }
    }

    private static JsonDocument? LoadDocument()
    {
        using var stream = typeof(Wave6Schemes).Assembly.GetManifestResourceStream("GalForge.Wave6Schemes.json");
        return stream is null ? null : JsonDocument.Parse(stream);
    }

    internal static bool TryGetScheme(string tag, out JsonElement element)
    {
        JsonElement? builtIn = null;
        var doc = Document.Value;
        if (doc is not null &&
            doc.RootElement.TryGetProperty("Schemes", out var schemes) &&
            schemes.TryGetProperty(tag, out var found))
        {
            builtIn = found;
        }
        return ExternalSchemeOverlay.TryGetMergedScheme(tag, builtIn, out element);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }
        if (element.TryGetProperty(propertyName, out value))
            return true;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    internal static byte[]? DecodeBase64(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$b64", out var b64))
        {
            if (b64.ValueKind != JsonValueKind.String) return null;
            element = b64;
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            string text = element.GetString()!;
            var buffer = new byte[text.Length / 4 * 3];
            if (!Convert.TryFromBase64String(text, buffer, out int written)) return null;
            return written == buffer.Length ? buffer : buffer[..written];
        }
        if (element.ValueKind == JsonValueKind.Array)
        {
            var bytes = new byte[element.GetArrayLength()];
            int i = 0;
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int v) || v is < 0 or > 255)
                    return null;
                bytes[i++] = (byte)v;
            }
            return bytes;
        }
        return null;
    }

    internal static IReadOnlyList<string> GetStringValues(string tag, string propertyName)
    {
        if (!TryGetScheme(tag, out var scheme) || !TryGetPropertyIgnoreCase(scheme, propertyName, out var prop))
            return [];
        var list = new List<string>();
        if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString()!);
        }
        else if (prop.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in prop.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) list.Add(p.Value.GetString()!);
        }
        return list;
    }

    internal static IReadOnlyDictionary<string, string> GetStringMap(string tag, string propertyName)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetScheme(tag, out var scheme) || !TryGetPropertyIgnoreCase(scheme, propertyName, out var prop))
            return map;
        if (prop.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in prop.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) map[p.Name] = p.Value.GetString()!;
        }
        return map;
    }

    internal static IReadOnlyList<JsonElement> GetObjectValues(string tag, string propertyName)
    {
        if (!TryGetScheme(tag, out var scheme) || !TryGetPropertyIgnoreCase(scheme, propertyName, out var prop))
            return [];
        var list = new List<JsonElement>();
        if (prop.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in prop.EnumerateObject())
                list.Add(p.Value);
        }
        else if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
                list.Add(item);
        }
        return list;
    }

    internal static uint[] GetUInt32Array(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) return [];
        var arr = new uint[element.GetArrayLength()];
        int i = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number) continue;
            if (item.TryGetUInt32(out uint u)) arr[i++] = u;
            else if (item.TryGetInt32(out int signed)) arr[i++] = unchecked((uint)signed);
        }
        return i == arr.Length ? arr : arr[..i];
    }

    internal static byte[]? GetBytesProperty(string tag, string propertyName)
    {
        if (!TryGetScheme(tag, out var scheme) || !TryGetPropertyIgnoreCase(scheme, propertyName, out var prop))
            return null;
        return DecodeBase64(prop);
    }

    internal static int[] GetInt32Array(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) return [];
        var arr = new int[element.GetArrayLength()];
        int i = 0;
        foreach (var item in element.EnumerateArray())
            arr[i++] = item.GetInt32();
        return arr;
    }
}
