// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// NScripter NS2 (ref ArcFormats/NScripter/ArcNS2.cs) — STRUCTURAL
public sealed class NScripterNs2ArchiveFormat()
    : ClassicFormat("archive.nscripter.ns2", "NScripter NS2", "NScripter / ONScripter", ".ns2"), IArchiveFormat
{
    private static List<Wave6Batch4Helper.SessionEntry>? TryReadIndex(IBinarySource src, ResourceLimits limits, CancellationToken ct)
    {
        if (src.Length < 10) return null;
        long baseOff = src.ReadUInt32LE(0);
        if (baseOff <= 4 || baseOff >= src.Length || baseOff > limits.MaxIndexBytes) return null;
        byte[] index = Bytes(src, 4, baseOff - 4, limits.MaxIndexBytes, ct);
        var entries = new List<Wave6Batch4Helper.SessionEntry>();
        int pos = 0;
        long curOff = baseOff;
        while (pos < index.Length)
        {
            if ((entries.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            if (index[pos++] != (byte)'"') break;
            int endQuote = Array.IndexOf<byte>(index, (byte)'"', pos);
            if (endQuote <= pos || endQuote - pos > 0x100) return null;
            string rawName;
            try { rawName = Sjis.GetString(index, pos, endQuote - pos); }
            catch (DecoderFallbackException) { return null; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return null;
            pos = endQuote + 1;
            if (pos + 4 > index.Length) return null;
            uint size = U32(index, pos);
            pos += 4;
            if (curOff < 0 || size > src.Length - curOff) return null;
            if (entries.Count + 1 > limits.MaxEntryCount) return null;
            entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, curOff, size, size));
            curOff += size;
        }
        return entries.Count > 0 ? entries : null;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 12 || l.MaxProbeBytes < 8) return false;
        long baseOff = s.ReadUInt32LE(0);
        if (baseOff <= 4 || baseOff >= s.Length || baseOff > l.MaxIndexBytes) return false;
        if (s.ReadUInt8(4) != (byte)'"') return false;
        if (baseOff <= l.MaxProbeBytes)
            return TryReadIndex(s, l, CancellationToken.None) is not null;

        // Probe first entry only when index exceeds MaxProbeBytes; full index is validated in OpenAsync.
        int peekLen = (int)Math.Min(baseOff - 4, l.MaxProbeBytes - 4);
        if (peekLen < 6) return false;
        byte[] head = Bytes(s, 4, peekLen, peekLen);
        int endQuote = Array.IndexOf<byte>(head, (byte)'"', 1);
        if (endQuote <= 1 || endQuote - 1 > 0x100 || endQuote + 5 > head.Length) return false;
        try
        {
            string rawName = Sjis.GetString(head, 1, endQuote - 1);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out _)) return false;
        }
        catch (DecoderFallbackException) { return false; }
        uint size = U32(head, endQuote + 1);
        return size <= s.Length - baseOff;
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var plain = TryReadIndex(source, context.Limits, context.CancellationToken);
            if (plain is not null)
                return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, plain)));

            string? password = Key(context, "ns2_password") ?? Key(context, "nsa_password");
            if (string.IsNullOrEmpty(password))
                throw Protected(true, "ns2_password");

            byte[] key = Encoding.ASCII.GetBytes(password);
            using var encProbe = new Wave6Batch4Helper.Ns2EncryptedBinarySource(source.Slice(0, source.Length), key);
            var encEntries = TryReadIndex(encProbe, context.Limits, context.CancellationToken);
            if (encEntries is null)
                throw Protected(false, "ns2_password");

            var wrapped = new List<Wave6Batch4Helper.SessionEntry>(encEntries.Count);
            foreach (var e in encEntries)
            {
                long off = e.Offset, sz = e.Size;
                wrapped.Add(new Wave6Batch4Helper.SessionEntry(e.Path, off, sz, sz,
                    OpenSource: _ => new Wave6Batch4Helper.Ns2EncryptedBinarySource(
                        source.Slice(0, source.Length), key, off, sz)));
            }
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, wrapped)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(e, virtualName));
        }
    }
}
