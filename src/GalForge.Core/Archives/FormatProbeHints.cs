using System.Buffers.Binary;

namespace GalForge.Core.Archives;

/// <summary>
/// Necessary conditions for a successful probe. Magic values are little-endian prefixes at offset zero.
/// Supply every accepted prefix, and require a known extension only if other names always fail.
/// Hints and the probe's known extensions must remain stable after registration.
/// </summary>
public sealed record FormatProbeHints(
    IReadOnlyList<uint>? MagicDwordsLE = null,
    IReadOnlyList<ushort>? MagicWordsLE = null,
    bool RequiresKnownExtension = false,
    long MinLength = 0)
{
    public static FormatProbeHints None { get; } = new();
    public static FormatProbeHints ByExtension { get; } = new(RequiresKnownExtension: true);

    public static FormatProbeHints FromMagic(ReadOnlySpan<byte> magic) => magic.Length switch
    {
        >= 4 => new(MagicDwordsLE: [BinaryPrimitives.ReadUInt32LittleEndian(magic)], MinLength: magic.Length),
        >= 2 => new(MagicWordsLE: [BinaryPrimitives.ReadUInt16LittleEndian(magic)], MinLength: magic.Length),
        _ => None
    };
}

public interface IFormatProbeHints
{
    FormatProbeHints ProbeHints { get; }
}
