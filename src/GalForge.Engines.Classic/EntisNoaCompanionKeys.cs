using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace GalForge.Engines.Classic;

/// <summary>
/// Discovers encrypted-NOA passwords from companion game executables, following
/// GARbro-Mod's ArcNOA approach: the RCDATA resource "IDR_COTOMI" holds an ERISA-N
/// compressed XML script declaring &lt;archive path="..." key="..."/&gt; entries.
/// </summary>
internal static class EntisNoaCompanionKeys
{
    private const int MaxExecutableBytes = 64 * 1024 * 1024;
    private const int MaxCotomiBytes = 1024 * 1024;
    private const int MaxExecutables = 32;
    private const long DataKeyBlockOffset = 0x100000;
    private const int DataKeyBlockSize = 256;

    public static async ValueTask<List<string>> CollectAsync(
        string archiveName, OperationContext context)
    {
        var passwords = new List<string>();
        var resolver = context.CompanionResolver;
        if (resolver is null) return passwords;
        string target = Path.GetFileName(archiveName.Replace('\\', '/'));
        if (string.IsNullOrEmpty(target)) return passwords;

        // GARbro-Mod scans executables in the archive directory and its parent directory.
        var files = new List<(string Directory, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in new[] { string.Empty, ".." })
        {
            IReadOnlyList<string> siblings;
            try
            {
                siblings = await resolver.ListSiblingsAsync(directory, context.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                continue;
            }
            foreach (string sibling in siblings)
            {
                string relative = string.IsNullOrEmpty(directory) ? sibling : $"{directory}/{sibling}";
                if (seen.Add(relative)) files.Add((directory, sibling));
            }
        }

        int tried = 0;
        foreach ((string directory, string sibling) in files)
        {
            if (!sibling.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (++tried > MaxExecutables) break;
            try
            {
                string relative = string.IsNullOrEmpty(directory) ? sibling : $"{directory}/{sibling}";
                var opened = await resolver.TryOpenCompanionAsync(relative, context).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                using var source = opened.Value;
                if (source.Length < 0x40 || source.Length > MaxExecutableBytes) continue;
                byte[] pe = source.ReadBytesAt(0, (int)source.Length);
                byte[]? resource = PeRcData.TryRead(pe, "IDR_COTOMI");
                if (resource is null || resource.Length < 16) continue;
                string? xml = TryDecodeCotomi(resource, context);
                if (xml is null) continue;
                foreach (string key in FindArchiveKeys(xml, target))
                {
                    if (!passwords.Contains(key, StringComparer.Ordinal)) passwords.Add(key);
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException
                or OverflowException or UnauthorizedAccessException or NotSupportedException)
            {
                // A malformed or inaccessible executable must not prevent opening the archive.
            }
        }

        // Newer Entis builds derive wm_window.noa passwords from a 256-byte block stored
        // 1 MiB before the end of the companion data archive:
        //   inner = upper(MD5(block)), password = upper(MD5(ASCII(inner))).
        // The candidate list is validated against the entry CRC-32 before use.
        foreach ((string directory, string sibling) in files)
        {
            if (!IsDataArchiveName(sibling)) continue;
            try
            {
                string relative = string.IsNullOrEmpty(directory) ? sibling : $"{directory}/{sibling}";
                var opened = await resolver.TryOpenCompanionAsync(relative, context).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                using var source = opened.Value;
                if (source.Length < DataKeyBlockOffset + DataKeyBlockSize) continue;
                byte[] block = source.ReadBytesAt(source.Length - DataKeyBlockOffset, DataKeyBlockSize);
                foreach (string candidate in DeriveDataArchiveKeys(block))
                {
                    if (!passwords.Contains(candidate, StringComparer.Ordinal)) passwords.Add(candidate);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or NotSupportedException or ArgumentException or OverflowException)
            {
                // Missing or unreadable companion data archives are ignored.
            }
        }
        return passwords;
    }

    private static bool IsDataArchiveName(string name) =>
        name.EndsWith("data.noa", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("dat.noa", StringComparison.OrdinalIgnoreCase);

    internal static List<string> DeriveDataArchiveKeys(ReadOnlySpan<byte> block)
    {
        var candidates = new List<string>();
        if (block.Length < DataKeyBlockSize) return candidates;
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(block[..DataKeyBlockSize], digest);
        string inner = Convert.ToHexString(digest);
        candidates.Add(inner);

        byte[] ascii = Encoding.ASCII.GetBytes(inner);
        MD5.HashData(ascii, digest);
        string outer = Convert.ToHexString(digest);
        candidates.Add(outer);
        candidates.Add(outer.ToLowerInvariant());
        candidates.Add(inner.ToLowerInvariant());
        return candidates;
    }

    private static string? TryDecodeCotomi(byte[] resource, OperationContext context)
    {
        try
        {
            using var source = new MemoryBinarySource(resource);
            byte[] xml = ErisaNemesisDecoder.ExpandToEnd(source, 0, resource.Length + 4L,
                MaxCotomiBytes, context);
            string utf8 = Encoding.UTF8.GetString(xml);
            if (utf8.Contains("<archive", StringComparison.OrdinalIgnoreCase)) return utf8;
            return Binary.Sjis.GetString(xml);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    internal static IEnumerable<string> ParseArchiveKeys(string xml, string targetName) =>
        FindArchiveKeys(xml, targetName);

    internal static byte[]? ReadRcDataForTests(byte[] pe, string resourceName) =>
        PeRcData.TryRead(pe, resourceName);

    private static IEnumerable<string> FindArchiveKeys(string xml, string targetName)
    {
        int position = 0;
        while (true)
        {
            int start = xml.IndexOf("<archive", position, StringComparison.OrdinalIgnoreCase);
            if (start < 0) yield break;
            int end = xml.IndexOf('>', start + 8);
            if (end < 0) yield break;
            string tag = xml.Substring(start + 8, end - start - 8);
            position = end + 1;
            string? path = Attribute(tag, "path");
            string? key = Attribute(tag, "key");
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(key)) continue;
            string fileName = Path.GetFileName(path.Replace('\\', '/'));
            if (string.Equals(fileName, targetName, StringComparison.OrdinalIgnoreCase))
                yield return key;
        }
    }

    private static string? Attribute(string tag, string name)
    {
        int scan = 0;
        while (scan < tag.Length)
        {
            int at = tag.IndexOf(name, scan, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            scan = at + name.Length;
            if (at > 0 && !char.IsWhiteSpace(tag[at - 1])) continue;
            int cursor = scan;
            while (cursor < tag.Length && char.IsWhiteSpace(tag[cursor])) cursor++;
            if (cursor >= tag.Length || tag[cursor] != '=') continue;
            cursor++;
            while (cursor < tag.Length && char.IsWhiteSpace(tag[cursor])) cursor++;
            if (cursor >= tag.Length) return null;
            char quote = tag[cursor];
            if (quote is not ('"' or '\'')) return null;
            int close = tag.IndexOf(quote, cursor + 1);
            return close < 0 ? null : tag.Substring(cursor + 1, close - cursor - 1);
        }
        return null;
    }

    /// <summary>Minimal bounded PE resource reader for RCDATA (type 10) named resources.</summary>
    private static class PeRcData
    {
        public static byte[]? TryRead(byte[] pe, string resourceName)
        {
            try { return Read(pe, resourceName); }
            catch (Exception e) when (e is ArgumentException or OverflowException or IndexOutOfRangeException)
            {
                return null;
            }
        }

        private static byte[]? Read(byte[] pe, string resourceName)
        {
            if (pe.Length < 0x40 || pe[0] != 'M' || pe[1] != 'Z') return null;
            int peOffset = (int)U32(pe, 0x3c);
            if (peOffset < 0 || peOffset + 24 > pe.Length) return null;
            if (pe[peOffset] != 'P' || pe[peOffset + 1] != 'E' ||
                pe[peOffset + 2] != 0 || pe[peOffset + 3] != 0) return null;
            int sections = U16(pe, peOffset + 6);
            int optionalSize = U16(pe, peOffset + 20);
            int optional = peOffset + 24;
            if (optional + optionalSize > pe.Length) return null;
            int magic = U16(pe, optional);
            int directory = optional + (magic == 0x20b ? 112 : 96);
            if (directory + 24 > optional + optionalSize) return null;
            uint resourceRva = U32(pe, directory + 16);
            if (resourceRva == 0) return null;
            int sectionTable = optional + optionalSize;
            if (sectionTable + sections * 40L > pe.Length) return null;

            int ToOffset(uint rva)
            {
                for (int i = 0; i < sections; i++)
                {
                    int s = sectionTable + i * 40;
                    uint virtualSize = U32(pe, s + 8);
                    uint virtualAddress = U32(pe, s + 12);
                    uint rawSize = U32(pe, s + 16);
                    uint rawPointer = U32(pe, s + 20);
                    uint span = Math.Max(virtualSize, rawSize);
                    if (rva >= virtualAddress && rva < virtualAddress + span)
                    {
                        long offset = rawPointer + (rva - virtualAddress);
                        if (offset >= 0 && offset < pe.Length) return (int)offset;
                    }
                }
                return -1;
            }

            int resourceBase = ToOffset(resourceRva);
            if (resourceBase < 0 || resourceBase + 16 > pe.Length) return null;

            int FindDirectoryEntry(int directoryOffset, uint? id, string? name)
            {
                if (directoryOffset < 0 || directoryOffset + 16 > pe.Length) return -1;
                int named = U16(pe, directoryOffset + 12);
                int ids = U16(pe, directoryOffset + 14);
                for (int i = 0; i < named + ids; i++)
                {
                    int e = directoryOffset + 16 + i * 8;
                    if (e + 8 > pe.Length) return -1;
                    uint nameOrId = U32(pe, e);
                    if (i < named)
                    {
                        if (name is null || (nameOrId & 0x80000000) == 0) continue;
                        int nameOffset = resourceBase + (int)(nameOrId & 0x7fffffff);
                        if (nameOffset + 2 > pe.Length) continue;
                        int length = U16(pe, nameOffset);
                        if (nameOffset + 2 + length * 2L > pe.Length) continue;
                        string candidate = Encoding.Unicode.GetString(pe, nameOffset + 2, length * 2);
                        if (string.Equals(candidate, name, StringComparison.Ordinal)) return e;
                    }
                    else if (name is null && id.HasValue && nameOrId == id.Value)
                    {
                        return e;
                    }
                }
                return -1;
            }

            int typeEntry = FindDirectoryEntry(resourceBase, 10, null);
            if (typeEntry < 0) return null;
            uint typeTarget = U32(pe, typeEntry + 4);
            if ((typeTarget & 0x80000000) == 0) return null;
            int nameDirectory = resourceBase + (int)(typeTarget & 0x7fffffff);
            int nameEntry = FindDirectoryEntry(nameDirectory, null, resourceName);
            if (nameEntry < 0) return null;
            uint nameTarget = U32(pe, nameEntry + 4);
            if ((nameTarget & 0x80000000) == 0) return null;
            int languageDirectory = resourceBase + (int)(nameTarget & 0x7fffffff);
            if (languageDirectory + 24 > pe.Length) return null;
            int languageCount = U16(pe, languageDirectory + 12) + U16(pe, languageDirectory + 14);
            if (languageCount == 0) return null;
            int dataEntry = languageDirectory + 16;
            uint dataTarget = U32(pe, dataEntry + 4);
            if ((dataTarget & 0x80000000) != 0) return null;
            int dataEntryOffset = resourceBase + (int)dataTarget;
            if (dataEntryOffset + 16 > pe.Length) return null;
            uint dataRva = U32(pe, dataEntryOffset);
            uint size = U32(pe, dataEntryOffset + 4);
            if (size == 0 || size > int.MaxValue) return null;
            int dataOffset = ToOffset(dataRva);
            if (dataOffset < 0 || dataOffset + (long)size > pe.Length) return null;
            return pe.AsSpan(dataOffset, (int)size).ToArray();
        }

        private static uint U32(byte[] data, int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

        private static int U16(byte[] data, int offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    }
}
