using System.Buffers.Binary;
using System.Text;
using GalForge.Core.IO;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recovers the 16-byte Siglus EXE key from Gameexe.dat + Scene.pck alone,
/// without relying on EXE code patterns or an external key list.
/// Ported from xmoezzz/siglus_static_key_tool (resource crack mode).
/// </summary>
public static class SiglusResourceKeyRecovery
{
    private const int SceneHeaderSize = 132;
    private const int MaxReasonableDecompressed = 512 * 1024 * 1024;
    private const int MaxSymbolicStates = 80_000;
    private const int MaxSymbolicSrc = 512;
    private const int MaxBruteMissing = 2;
    private const int MaxOrgTupleEnum = 2_000_000;
    private const int MaxOrgSplitDomain = 8;
    private const int MaxOrgSplitVariants = 32;

    private readonly record struct Sym(bool IsConst, byte Value, byte KeyIndex, byte Masked)
    {
        public static Sym Const(byte value) => new(true, value, 0, 0);
        public static Sym KeyXor(byte keyIndex, byte masked) => new(false, 0, keyIndex, masked);
    }

    private sealed class State
    {
        public byte?[] Key { get; } = new byte?[16];
        public int Src { get; set; }
        public List<Sym> Out { get; } = new();

        public State Clone()
        {
            var copy = new State { Src = Src };
            Array.Copy(Key, copy.Key, 16);
            copy.Out.AddRange(Out);
            return copy;
        }

        public int MissingCount()
        {
            int missing = 0;
            foreach (byte? value in Key)
            {
                if (value is null) missing++;
            }
            return missing;
        }

        public string Signature()
        {
            Span<char> keyChars = stackalloc char[16];
            for (int i = 0; i < 16; i++)
                keyChars[i] = Key[i] is { } b ? (char)b : '\uFFFF';
            var builder = new StringBuilder(32 + Out.Count * 3);
            builder.Append(keyChars);
            builder.Append('|').Append(Src).Append('|');
            foreach (Sym sym in Out)
            {
                builder.Append(sym.IsConst ? 'c' : 'k');
                builder.Append((char)sym.Value);
                builder.Append((char)sym.KeyIndex);
                builder.Append((char)sym.Masked);
            }
            return builder.ToString();
        }
    }

    public static bool TryRecover(
        IBinarySource sceneSource,
        IBinarySource? gameexeSource,
        out byte[] key,
        out string evidence)
    {
        key = [];
        evidence = string.Empty;
        try
        {
            if (sceneSource.Length < 92 || sceneSource.Length > 256L * 1024 * 1024) return false;
            byte[] header = sceneSource.ReadBytesAt(0, 92);
            long headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (headerSize != 92) return false;

            long dataIndex = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(68, 4));
            long dataCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(72, 4));
            long dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(76, 4));
            if (dataCount <= 0 || dataCount > 200_000 || dataIndex + dataCount * 8 > sceneSource.Length)
                return false;

            var entries = new List<(int Offset, int Size)>();
            long inspected = Math.Min(dataCount, 512);
            for (int i = 0; i < inspected; i++)
            {
                byte[] item = sceneSource.ReadBytesAt(dataIndex + i * 8L, 8);
                long relative = BinaryPrimitives.ReadUInt32LittleEndian(item);
                long size = BinaryPrimitives.ReadUInt32LittleEndian(item.AsSpan(4));
                if (size < 13 || size > 2 * 1024 * 1024) continue;
                long absolute = dataOffset + relative;
                if (absolute < 0 || absolute + size > sceneSource.Length) continue;
                entries.Add(((int)absolute, (int)size));
            }
            if (entries.Count == 0) return false;

            entries = entries
                .OrderBy(e => MaxLzOutputBound(e.Size))
                .ThenBy(e => e.Size)
                .Take(12)
                .ToList();
            var blobs = new List<byte[]>(entries.Count);
            foreach ((int offset, int size) in entries)
            {
                byte[] raw = sceneSource.ReadBytesAt(offset, size);
                byte[] masked = new byte[raw.Length];
                for (int i = 0; i < raw.Length; i++)
                    masked[i] = (byte)(raw[i] ^ SiglusCrypto.EasyTable[i & 255]);
                blobs.Add(masked);
            }

            byte[]? gameMasked = null;
            if (gameexeSource is not null && gameexeSource.Length is >= 16 and <= 64 * 1024 * 1024)
            {
                byte[] dat = gameexeSource.ReadBytesAt(0, (int)gameexeSource.Length);
                if (BinaryPrimitives.ReadUInt32LittleEndian(dat.AsSpan(4, 4)) != 0)
                {
                    int payloadLength = dat.Length - 8;
                    gameMasked = new byte[payloadLength];
                    for (int i = 0; i < payloadLength; i++)
                    {
                        gameMasked[i] = (byte)(dat[8 + i] ^ SiglusCrypto.GameexeTable[i & 255]);
                    }
                }
            }

            byte?[] baseKey = new byte?[16];
            byte[] first = blobs[0];
            for (int i = 0; i < 4; i++)
                baseKey[i] = (byte)(first[i] ^ (byte)(first.Length >> (i * 8)));
            for (int b = 1; b < blobs.Count; b++)
            {
                for (int i = 0; i < 4; i++)
                {
                    byte value = (byte)(blobs[b][i] ^ (byte)(blobs[b].Length >> (i * 8)));
                    if (baseKey[i] != value) return false;
                }
            }

            byte[] seed = blobs[0];
            foreach (byte[] blob in blobs)
            {
                if (MaxLzOutputBound(blob.Length) >= SceneHeaderSize)
                {
                    seed = blob;
                    break;
                }
            }
            int seedMaxOrg = Math.Min(MaxLzOutputBound(seed.Length), MaxReasonableDecompressed);
            if (seedMaxOrg < SceneHeaderSize) return false;

            int orgCount = seedMaxOrg - SceneHeaderSize + 1;
            if (orgCount > MaxOrgTupleEnum) return false;

            var tupleSet = new HashSet<(byte, byte, byte, byte)>();
            Span<byte> orgBytes = stackalloc byte[4];
            for (int org = SceneHeaderSize; org <= seedMaxOrg; org++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(orgBytes, org);
                (byte, byte, byte, byte) tuple = (
                    (byte)(seed[4] ^ orgBytes[0]),
                    (byte)(seed[5] ^ orgBytes[1]),
                    (byte)(seed[6] ^ orgBytes[2]),
                    (byte)(seed[7] ^ orgBytes[3]));
                if (gameMasked is not null && !GameOrgPlausible(gameMasked, tuple)) continue;
                bool ok = true;
                for (int b = 1; b < blobs.Count; b++)
                {
                    if (!SceneOrgPlausible(blobs[b], tuple))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) tupleSet.Add(tuple);
            }
            if (tupleSet.Count == 0) return false;

            var tuples = tupleSet.ToList();
            tuples.Sort();
            var domains = new HashSet<byte>[4];
            for (int i = 0; i < 4; i++) domains[i] = new HashSet<byte>();
            foreach ((byte a, byte b, byte c, byte d) in tuples)
            {
                domains[0].Add(a);
                domains[1].Add(b);
                domains[2].Add(c);
                domains[3].Add(d);
            }

            int[] split = Enumerable.Range(0, 4)
                .Where(i => domains[i].Count <= MaxOrgSplitDomain)
                .ToArray();
            var variants = new List<byte?[]>();
            var seenVariants = new HashSet<string>(StringComparer.Ordinal);
            foreach ((byte a, byte b, byte c, byte d) in tuples)
            {
                byte[] values = [a, b, c, d];
                byte?[]? candidate = (byte?[])baseKey.Clone();
                bool ok = true;
                foreach (int index in split)
                {
                    if (!AssignKey(candidate, 4 + index, values[index])) ok = false;
                }
                if (!ok) continue;
                string sig = Convert.ToHexString(candidate.Select(v => v ?? (byte)0).ToArray());
                if (seenVariants.Add(sig)) variants.Add(candidate);
                if (variants.Count > MaxOrgSplitVariants) break;
            }
            if (variants.Count == 0 || variants.Count > MaxOrgSplitVariants)
            {
                byte?[] fallback = (byte?[])baseKey.Clone();
                for (int i = 0; i < 4; i++)
                {
                    if (domains[i].Count == 1)
                    {
                        if (!AssignKey(fallback, 4 + i, domains[i].First())) return false;
                    }
                }
                variants.Clear();
                variants.Add(fallback);
            }

            // Direct bootstrap from the 132-byte scene header prefix.
            var k11 = new bool[256];
            Array.Fill(k11, true);
            foreach (byte[] blob in blobs)
            {
                if (blob.Length < 13) continue;
                var local = new bool[256];
                for (byte low = 0x10; low <= 0x13; low++)
                    local[(byte)(blob[11] ^ low)] = true;
                for (int i = 0; i < 256; i++) k11[i] &= local[i];
            }
            var k11Options = new List<byte>();
            for (int i = 0; i < 256; i++)
            {
                if (k11[i]) k11Options.Add((byte)i);
            }
            if (k11Options.Count == 0) return false;

            byte k9 = (byte)(first[9] ^ 0x84);
            byte k10 = (byte)(first[10] ^ 0x00);
            byte k12 = (byte)(first[12] ^ 0x00);
            foreach (byte[] blob in blobs)
            {
                if (blob.Length < 13) continue;
                if ((byte)(blob[9] ^ 0x84) != k9 ||
                    (byte)(blob[10] ^ 0x00) != k10 ||
                    (byte)(blob[12] ^ 0x00) != k12)
                {
                    return false;
                }
            }

            var foundKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new List<byte[]>();
            foreach (byte?[] variant in variants)
            {
                foreach (byte k11Value in k11Options)
                {
                    byte?[] initial = (byte?[])variant.Clone();
                    initial[9] = k9;
                    initial[10] = k10;
                    initial[12] = k12;
                    if (!AssignKey(initial, 11, k11Value)) continue;
                    SolveFromSeed(seed, initial, gameMasked, blobs, foundKeys, found);
                    if (found.Count > 8) break;
                }
                if (found.Count > 8) break;
            }
            if (found.Count == 0) return false;

            key = found[0];
            evidence = $"Siglus 资源级约束求解通过（Gameexe.dat + Scene.pck，{blobs.Count} 个场景样本，组织大小候选 {tuples.Count} 个）";
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                                       or IndexOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private static void SolveFromSeed(
        byte[] masked,
        byte?[] initialKey,
        byte[]? gameMasked,
        IReadOnlyList<byte[]> crossScenes,
        HashSet<string> foundKeys,
        List<byte[]> found)
    {
        if (masked.Length < 24) return;
        var initial = new State { Src = 8 };
        Array.Copy(initialKey, initial.Key, 16);

        List<State> first = ExpandFlagGroup(masked, initial);
        first = FilterAndPrune(masked, first, gameMasked);
        if (first.Count == 0) return;

        var second = new List<State>();
        foreach (State state in first) second.AddRange(ExpandFlagGroup(masked, state));
        second = FilterAndPrune(masked, second, gameMasked);
        if (second.Count == 0) return;

        CompleteNearKeys(masked, gameMasked, crossScenes, second, foundKeys, found);
        if (found.Count > 0) return;

        var thirdInputs = second.Where(s => s.MissingCount() <= 4).ToList();
        if (thirdInputs.Count == 0) return;
        var third = new List<State>();
        foreach (State state in thirdInputs) third.AddRange(ExpandFlagGroup(masked, state));
        third = FilterAndPrune(masked, third, gameMasked);
        if (third.Count > 0)
            CompleteNearKeys(masked, gameMasked, crossScenes, third, foundKeys, found);
    }

    private static List<State> FilterAndPrune(byte[] masked, List<State> states, byte[]? gameMasked)
    {
        var result = new List<State>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (State state in states)
        {
            if (gameMasked is not null && !PartialGamePlausible(state.Key, gameMasked)) continue;
            if (!PartialScenePlausible(state.Key, masked)) continue;
            if (!seen.Add(state.Signature())) continue;
            result.Add(state);
        }
        if (result.Count > MaxSymbolicStates)
        {
            result = result.OrderByDescending(s => s.Key.Count(v => v is not null))
                .ThenByDescending(s => s.Out.Count)
                .Take(MaxSymbolicStates)
                .ToList();
        }
        return result;
    }

    private static List<State> ExpandFlagGroup(byte[] masked, State state)
    {
        if (state.Src >= masked.Length) return [];
        int flagPos = state.Src;
        bool firstGroup = flagPos == 8 && state.Out.Count == 0;
        int flagKeyIndex = flagPos & 15;
        var flagStates = new List<(State State, byte Flag)>();
        if (state.Key[flagKeyIndex] is { } knownKey)
        {
            byte flag = (byte)(masked[flagPos] ^ knownKey);
            if (firstGroup && (flag & 0x07) != 0x03) return [];
            State next = state.Clone();
            next.Src++;
            flagStates.Add((next, flag));
        }
        else
        {
            for (int value = 0; value <= 255; value++)
            {
                byte flag = (byte)value;
                if (firstGroup && (flag & 0x07) != 0x03) continue;
                State next = state.Clone();
                if (!AssignKey(next.Key, flagKeyIndex, (byte)(masked[flagPos] ^ flag))) continue;
                next.Src++;
                flagStates.Add((next, flag));
            }
        }

        var active = flagStates;
        for (int bit = 0; bit < 8; bit++)
        {
            var next = new List<(State State, byte Flag)>();
            foreach ((State current, byte flag) in active)
            {
                if (current.Out.Count >= SceneHeaderSize)
                {
                    next.Add((current, flag));
                    continue;
                }
                if (((flag >> bit) & 1) != 0)
                {
                    State? literal = ExpandLiteral(masked, current.Clone());
                    if (literal is not null) next.Add((literal, flag));
                }
                else
                {
                    foreach (State backref in ExpandBackref(masked, current.Clone()))
                        next.Add((backref, flag));
                }
            }
            if (next.Count > MaxSymbolicStates)
            {
                next = next.OrderByDescending(item => item.State.Key.Count(v => v is not null))
                    .ThenByDescending(item => item.State.Out.Count)
                    .Take(MaxSymbolicStates)
                    .ToList();
            }
            active = next;
            if (active.Count == 0) break;
        }
        return active.Select(item => item.State).ToList();
    }

    private static State? ExpandLiteral(byte[] masked, State state)
    {
        if (state.Src >= masked.Length || state.Src >= MaxSymbolicSrc) return null;
        int index = state.Src & 15;
        Sym sym = state.Key[index] is { } k
            ? Sym.Const((byte)(masked[state.Src] ^ k))
            : Sym.KeyXor((byte)index, masked[state.Src]);
        state.Src++;
        return AppendSymbol(state, sym) ? state : null;
    }

    private static List<State> ExpandBackref(byte[] masked, State state)
    {
        var result = new List<State>();
        if (state.Src + 1 >= masked.Length || state.Src + 1 >= MaxSymbolicSrc || state.Out.Count == 0)
            return result;

        int p0 = state.Src;
        int p1 = state.Src + 1;
        int k0 = p0 & 15;
        int k1 = p1 & 15;
        byte? b0 = state.Key[k0] is { } v0 ? (byte)(masked[p0] ^ v0) : null;
        byte? b1 = state.Key[k1] is { } v1 ? (byte)(masked[p1] ^ v1) : null;
        if (b0 is not null && b1 is not null)
        {
            State? applied = ApplyBackref(state, (ushort)(b0.Value | (b1.Value << 8)));
            if (applied is not null) result.Add(applied);
            return result;
        }

        int maxDistance = Math.Min(state.Out.Count, 4095);
        for (int distance = 1; distance <= maxDistance; distance++)
        {
            for (int length = 2; length <= 17; length++)
            {
                ushort raw = (ushort)((distance << 4) | (length - 2));
                byte low = (byte)raw;
                byte high = (byte)(raw >> 8);
                if (b0 is not null && b0.Value != low) continue;
                if (b1 is not null && b1.Value != high) continue;
                State candidate = state.Clone();
                if (!AssignKey(candidate.Key, k0, (byte)(masked[p0] ^ low))) continue;
                if (!AssignKey(candidate.Key, k1, (byte)(masked[p1] ^ high))) continue;
                State? applied = ApplyBackref(candidate, raw);
                if (applied is not null) result.Add(applied);
            }
        }
        return result;
    }

    private static State? ApplyBackref(State state, ushort raw)
    {
        int distance = raw >> 4;
        int length = (raw & 15) + 2;
        if (distance == 0 || distance > state.Out.Count) return null;
        state.Src += 2;
        for (int i = 0; i < length; i++)
        {
            if (state.Out.Count >= SceneHeaderSize) break;
            int sourceIndex = state.Out.Count - distance;
            if (sourceIndex < 0) return null;
            Sym sym = state.Out[sourceIndex];
            if (!AppendSymbol(state, sym)) return null;
        }
        return state;
    }

    private static bool AppendSymbol(State state, Sym sym)
    {
        int index = state.Out.Count;
        state.Out.Add(sym);
        byte? expected = ExactSceneHeaderByte(index);
        if (expected is not null)
        {
            if (sym.IsConst)
            {
                if (sym.Value != expected.Value) return false;
            }
            else if (!AssignKey(state.Key, sym.KeyIndex, (byte)(sym.Masked ^ expected.Value)))
            {
                return false;
            }
        }
        return CheckAllExact(state) && CheckPartialSceneHeader(state);
    }

    private static byte? ExactSceneHeaderByte(int index) => index switch
    {
        0 => 0x84,
        1 or 2 or 3 => 0x00,
        12 => 0x84,
        13 or 14 or 15 => 0x00,
        _ => null
    };

    private static bool CheckAllExact(State state)
    {
        for (int i = 0; i < state.Out.Count; i++)
        {
            byte? expected = ExactSceneHeaderByte(i);
            if (expected is null) continue;
            byte? actual = Resolve(state.Out[i], state.Key);
            if (actual is not null && actual.Value != expected.Value) return false;
        }
        return true;
    }

    private static byte? Resolve(Sym sym, byte?[] key) =>
        sym.IsConst ? sym.Value : key[sym.KeyIndex] is { } k ? (byte)(sym.Masked ^ k) : null;

    private static uint? SymDword(State state, int dwordIndex)
    {
        int baseIndex = dwordIndex * 4;
        if (baseIndex < 0 || baseIndex + 4 > state.Out.Count) return null;
        uint value = 0;
        for (int i = 0; i < 4; i++)
        {
            byte? b = Resolve(state.Out[baseIndex + i], state.Key);
            if (b is null) return null;
            value |= (uint)b.Value << (i * 8);
        }
        return value;
    }

    private static bool CheckPartialSceneHeader(State state)
    {
        uint? D(int index) => SymDword(state, index);

        if (D(0) is { } v0 && v0 != SceneHeaderSize) return false;
        if (D(3) is { } v3 && v3 != SceneHeaderSize) return false;
        if (D(4) is { } c4 && D(6) is { } c6 && c4 != c6) return false;
        if (D(14) is { } c14 && D(16) is { } c16 && c14 != c16) return false;
        if (D(14) is { } c14b && D(18) is { } c18 && c14b != c18) return false;
        if (D(20) is { } c20 && D(22) is { } c22 && c20 != c22) return false;
        if (D(20) is { } c20b && D(24) is { } c24 && c20b != c24) return false;
        if (D(26) is { } c26 && D(28) is { } c28 && c26 != c28) return false;

        if (D(4) is { } cnt && D(5) is { } ofs)
        {
            if (cnt > 16_000_000 || (ofs != 0 && ofs < 132u + cnt * 8u)) return false;
        }
        if (D(1) is { } scnOfs2 && D(2) is { } scnSize && D(7) is { } labelOfs)
        {
            if (scnSize == 0 || labelOfs != scnOfs2 + scnSize) return false;
        }
        if (!CheckOffsetRelation(D(7), D(8), D(9), 4)) return false;
        if (!CheckOffsetRelation(D(9), D(10), D(11), 4)) return false;
        if (!CheckOffsetRelation(D(11), D(12), D(13), 8)) return false;
        if (!CheckOffsetRelation(D(13), D(14), D(15), 8)) return false;
        if (!CheckOffsetRelation(D(15), D(16), D(17), 8)) return false;
        if (D(17) is { } a17 && D(19) is { } b19 && (b19 < a17 || ((b19 - a17) & 1) != 0)) return false;
        if (!CheckOffsetRelation(D(19), D(20), D(21), 4)) return false;
        if (!CheckOffsetRelation(D(21), D(22), D(23), 8)) return false;
        if (D(23) is { } a23 && D(25) is { } b25 && (b25 < a23 || ((b25 - a23) & 1) != 0)) return false;
        if (!CheckOffsetRelation(D(25), D(26), D(27), 8)) return false;
        if (D(27) is { } a27 && D(29) is { } b29 && (b29 < a27 || ((b29 - a27) & 1) != 0)) return false;
        if (!CheckOffsetRelation(D(29), D(30), D(31), 4)) return false;
        return true;
    }

    private static bool CheckOffsetRelation(uint? a, uint? count, uint? b, uint elementSize)
    {
        if (a is null || count is null || b is null) return true;
        return count.Value <= 16_000_000 && b.Value == a.Value + count.Value * elementSize;
    }

    private static void CompleteNearKeys(
        byte[] masked,
        byte[]? gameMasked,
        IReadOnlyList<byte[]> crossScenes,
        List<State> states,
        HashSet<string> foundKeys,
        List<byte[]> found)
    {
        foreach (State state in states)
        {
            int missing = state.MissingCount();
            if (missing > MaxBruteMissing) continue;
            int[] indexes = Enumerable.Range(0, 16).Where(i => state.Key[i] is null).ToArray();
            int combinations = missing switch { 0 => 1, 1 => 256, 2 => 65536, _ => 0 };
            if (combinations == 0) continue;
            for (int code = 0; code < combinations; code++)
            {
                byte?[] partial = (byte?[])state.Key.Clone();
                if (missing == 1) partial[indexes[0]] = (byte)code;
                else if (missing == 2)
                {
                    partial[indexes[0]] = (byte)(code >> 8);
                    partial[indexes[1]] = (byte)code;
                }
                byte[] key = partial.Select(v => v!.Value).ToArray();
                if (!ValidateGameexeLzHeader(key, gameMasked)) continue;
                if (!ValidateSceneFull(key, masked)) continue;
                if (!ValidateGameexeFull(key, gameMasked)) continue;
                int checkedScenes = 0;
                bool crossOk = true;
                foreach (byte[] scene in crossScenes)
                {
                    if (ReferenceEquals(scene, masked)) continue;
                    if (!ValidateSceneFull(key, scene))
                    {
                        crossOk = false;
                        break;
                    }
                    if (++checkedScenes >= 3) break;
                }
                if (!crossOk) continue;
                string hex = Convert.ToHexString(key);
                if (foundKeys.Add(hex))
                {
                    found.Add(key);
                    if (found.Count > 8) return;
                }
            }
        }
    }

    private static bool ValidateGameexeLzHeader(byte[] key, byte[]? masked)
    {
        if (masked is null) return true;
        if (masked.Length < 8) return false;
        Span<byte> header = stackalloc byte[8];
        for (int i = 0; i < 8; i++) header[i] = (byte)(masked[i] ^ key[i]);
        uint comp = BinaryPrimitives.ReadUInt32LittleEndian(header);
        uint org = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        uint maxOrg = (uint)Math.Min(MaxLzOutputBound(masked.Length), MaxReasonableDecompressed);
        return comp == masked.Length && org >= 2 && org <= maxOrg && (org & 1) == 0;
    }

    private static bool ValidateGameexeFull(byte[] key, byte[]? masked)
    {
        if (masked is null) return true;
        byte[] plain = new byte[masked.Length];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(masked[i] ^ key[i & 15]);
        if (!SiglusCrypto.TryDecompress(plain, out byte[] decoded)) return false;
        if ((decoded.Length & 1) != 0) return false;
        int useful = 0;
        int total = Math.Min(decoded.Length / 2, 8192);
        for (int i = 0; i < total; i++)
        {
            ushort unit = BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(i * 2, 2));
            if (unit >= 0x20 || unit is 0x09 or 0x0A or 0x0D) useful++;
        }
        return total == 0 || useful * 100 >= total * 90;
    }

    private static bool ValidateSceneFull(byte[] key, byte[] masked)
    {
        if (masked.Length < 12) return false;
        byte[] plain = new byte[masked.Length];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(masked[i] ^ key[i & 15]);
        return SiglusCrypto.TryDecompress(plain, out byte[] decoded) &&
               SiglusCrypto.LooksLikeScenePayload(decoded);
    }

    private static bool PartialGamePlausible(byte?[] key, byte[] masked)
    {
        if (masked.Length < 8) return false;
        Span<byte> org = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
        {
            if (key[4 + i] is not { } value) return true;
            org[i] = (byte)(masked[4 + i] ^ value);
        }
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(org);
        uint maxOrg = (uint)Math.Min(MaxLzOutputBound(masked.Length), MaxReasonableDecompressed);
        return size >= 2 && size <= maxOrg && (size & 1) == 0;
    }

    private static bool PartialScenePlausible(byte?[] key, byte[] masked)
    {
        if (key[4] is null || key[5] is null || key[6] is null || key[7] is null) return true;
        return SceneOrgPlausible(masked,
            (key[4]!.Value, key[5]!.Value, key[6]!.Value, key[7]!.Value));
    }

    private static bool SceneOrgPlausible(byte[] masked, (byte, byte, byte, byte) key4)
    {
        if (masked.Length < 8) return false;
        uint org = (uint)((masked[4] ^ key4.Item1) |
                          ((masked[5] ^ key4.Item2) << 8) |
                          ((masked[6] ^ key4.Item3) << 16) |
                          ((masked[7] ^ key4.Item4) << 24));
        uint maxOrg = (uint)Math.Min(MaxLzOutputBound(masked.Length), MaxReasonableDecompressed);
        return org >= SceneHeaderSize && org <= maxOrg;
    }

    private static bool GameOrgPlausible(byte[] masked, (byte, byte, byte, byte) key4)
    {
        if (masked.Length < 8) return false;
        uint org = (uint)((masked[4] ^ key4.Item1) |
                          ((masked[5] ^ key4.Item2) << 8) |
                          ((masked[6] ^ key4.Item3) << 16) |
                          ((masked[7] ^ key4.Item4) << 24));
        uint maxOrg = (uint)Math.Min(MaxLzOutputBound(masked.Length), MaxReasonableDecompressed);
        return org >= 2 && org <= maxOrg && (org & 1) == 0;
    }

    private static bool AssignKey(byte?[] key, int index, byte value)
    {
        if (key[index] is { } existing) return existing == value;
        key[index] = value;
        return true;
    }

    private static int MaxLzOutputBound(int compLength)
    {
        if (compLength < 10) return 0;
        int remaining = compLength - 8;
        int output = 0;
        remaining -= 1;
        if (remaining == 0) return 0;
        remaining -= 1;
        output = 1;
        int slots = 7;
        while (slots > 0 && remaining > 0)
        {
            if (remaining >= 2)
            {
                remaining -= 2;
                output += 17;
            }
            else
            {
                remaining -= 1;
                output += 1;
            }
            slots--;
        }
        while (remaining >= 2)
        {
            remaining -= 1;
            slots = 8;
            while (slots > 0 && remaining > 0)
            {
                if (remaining >= 2)
                {
                    remaining -= 2;
                    output += 17;
                }
                else
                {
                    remaining -= 1;
                    output += 1;
                }
                slots--;
            }
        }
        return output;
    }
}
