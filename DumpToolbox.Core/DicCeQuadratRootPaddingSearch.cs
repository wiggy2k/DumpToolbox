using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Bounded candidates for nonstandard root-record alignment padding.
/// Callers must verify every original whole-image hash before accepting any bytes.</summary>
internal sealed class DicCeQuadratRootPaddingSearch
{
    private readonly SkeletonInspectionResult inspection;
    private readonly ImageCrc32Patches crc;
    private readonly uint baselineCrc;
    private readonly long rootLba, frameOffset;
    private readonly byte[] original;
    private readonly bool[] known;
    private readonly Dictionary<string, PaddingIndex> indexes = new();
    private sealed record PaddingIndex(int[] Slots, Dictionary<uint, List<(int Slot, byte Value)>> Arbitrary,
        List<(uint Delta, int[] Slots)> Flags);

    private DicCeQuadratRootPaddingSearch(SkeletonInspectionResult inspection, ImageCrc32Patches crc,
        uint baselineCrc, long rootLba, byte[] original, bool[] known)
    {
        this.inspection = inspection; this.crc = crc; this.baselineCrc = baselineCrc;
        this.rootLba = rootLba; frameOffset = (rootLba - inspection.BaseLba) * 2352;
        this.original = original; this.known = known;
    }

    internal static DicCeQuadratRootPaddingSearch? Create(SkeletonInspectionResult inspection,
        string path, ImageCrc32Patches crc, uint baselineCrc, CancellationToken token, bool primaryRoot = false)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return null;
        using var stream = File.OpenRead(path); var frame = new byte[2352]; bool ceQuadrat = false; long root = -1;
        for (int n = 16; n < Math.Min(64, inspection.SectorCount); n++)
        {
            token.ThrowIfCancellationRequested(); stream.Position = n * 2352L; stream.ReadExactly(frame);
            int user = DicLogImportService.CeQuadratBridgePayloadOffset(frame); if (user < 0) continue;
            var payload = frame.AsSpan(user, 2048); if (!payload.Slice(1, 5).SequenceEqual("CD001"u8)) continue;
            if (payload[0] == 1)
            {
                string preparer = Encoding.ASCII.GetString(payload.Slice(446, 128));
                ceQuadrat = preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) ||
                    preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);
                if (primaryRoot)
                {
                    uint length = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(166));
                    uint lba = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(158));
                    if (length > 0 && length <= 2048 && length == BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(170)) &&
                        lba == BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(162))) root = lba;
                }
            }
            if (!primaryRoot && payload[0] == 2 && payload[88] == '%' && payload[89] == '/')
            {
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(166));
                uint lba = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(158));
                if (length > 0 && length <= 2048 && length == BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(170)) &&
                    lba == BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(162))) root = lba;
            }
        }
        if (!ceQuadrat || root < inspection.BaseLba || root >= inspection.BaseLba + inspection.SectorCount ||
            inspection.DicExactMainInfoLbas?.Contains(root) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(root) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(root) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(root) == true) return null;
        if (inspection.Entries.Any(e => e.SpecialKind == SkeletonSpecialKind.None && e.DataLength > 0 &&
            (e.Extents is { Count: > 0 } ? e.Extents.Any(x => root >= x.ExtentLba && root < x.ExtentLba + (x.DataLength + 2047) / 2048)
                : root >= e.ExtentLba && root < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        stream.Position = (root - inspection.BaseLba) * 2352; stream.ReadExactly(frame);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        bool[] known = evidence.TryGetValue(root, out var logged) ? logged.Known : new bool[2048];
        return new(inspection, crc, baselineCrc, root, frame, known);
    }

    internal IEnumerable<IReadOnlyList<ImageBytePatch>> Find(IReadOnlyList<ImageBytePatch> naming,
        uint requiredDelta, CancellationToken token)
    {
        var patch = naming.FirstOrDefault(p => p.Offset == frameOffset);
        var frame = patch?.Replacement ?? original;
        int user = DicLogImportService.CeQuadratBridgePayloadOffset(frame); if (user < 0) yield break;
        var slots = ReadSlots(frame.AsSpan(user, 2048), known);
        if (slots.Length is 0 or > 24) yield break;
        string key = string.Join(',', slots);
        if (!indexes.TryGetValue(key, out var index)) indexes[key] = index = BuildIndex(slots, token);
        foreach (var flags in index.Flags)
        {
            token.ThrowIfCancellationRequested(); uint remaining = requiredDelta ^ flags.Delta;
            if (remaining == 0 && flags.Slots.Length > 0) yield return Change(null, 0, flags.Slots);
            if (!index.Arbitrary.TryGetValue(remaining, out var arbitrary)) continue;
            foreach (var choice in arbitrary)
                if (!flags.Slots.Contains(choice.Slot)) yield return Change(choice.Slot, choice.Value, flags.Slots);
        }

        IReadOnlyList<ImageBytePatch> Change(int? arbitrarySlot, byte value, int[] flags)
        {
            byte[] replacement = (byte[])frame.Clone();
            foreach (int slot in flags) replacement[user + slot] = 1;
            if (arbitrarySlot is int position) replacement[user + position] = value;
            Rebuild(replacement);
            return naming.Where(p => p.Offset != frameOffset).Append(new ImageBytePatch(frameOffset, original, replacement)).ToArray();
        }
    }

    internal static int[] ReadSlots(ReadOnlySpan<byte> payload, bool[] known)
    {
        var slots = new List<int>();
        if (payload.Length < 68 || payload[0] < 34 || payload[25] != 2 || payload[32] != 1 || payload[33] != 0) return [];
        int position = 0;
        while (position < payload.Length && payload[position] != 0)
        {
            int length = payload[position]; if (length < 34 || position + length > payload.Length) return [];
            int identifier = payload[position + 32]; int padding = position + 33 + identifier;
            if (identifier <= 0 || padding > position + length) return [];
            if (identifier > 1 && identifier % 2 == 0 && padding < position + length &&
                payload[padding] == 0 && (padding >= known.Length || !known[padding])) slots.Add(padding);
            position += length;
        }
        return slots.ToArray();
    }

    private PaddingIndex BuildIndex(int[] slots, CancellationToken token)
    {
        int user = DicLogImportService.CeQuadratBridgePayloadOffset(original);
        var deltas = new Dictionary<int, uint[]>();
        var arbitrary = new Dictionary<uint, List<(int, byte)>>();
        foreach (int slot in slots)
        {
            token.ThrowIfCancellationRequested(); var bits = new uint[8];
            for (int bit = 0; bit < 8; bit++)
            {
                var replacement = (byte[])original.Clone(); replacement[user + slot] ^= (byte)(1 << bit); Rebuild(replacement);
                bits[bit] = baselineCrc ^ crc.Calculate([new(frameOffset, original, replacement)]);
            }
            deltas[slot] = bits;
            for (int value = 2; value <= 255; value++)
            {
                uint delta = 0; for (int bit = 0; bit < 8; bit++) if ((value & (1 << bit)) != 0) delta ^= bits[bit];
                if (!arbitrary.TryGetValue(delta, out var choices)) arbitrary[delta] = choices = new();
                choices.Add((slot, (byte)value));
            }
        }
        var flags = new List<(uint, int[])> { (0, []) };
        // Bound the sparse pattern to three binary residue bytes plus one arbitrary
        // residue byte. This is a candidate model, never evidence by itself.
        for (int a = 0; a < slots.Length; a++)
        {
            uint da = deltas[slots[a]][0]; flags.Add((da, [slots[a]]));
            for (int b = a + 1; b < slots.Length; b++)
            {
                uint db = da ^ deltas[slots[b]][0]; flags.Add((db, [slots[a], slots[b]]));
                for (int c = b + 1; c < slots.Length; c++) flags.Add((db ^ deltas[slots[c]][0], [slots[a], slots[b], slots[c]]));
            }
        }
        return new(slots, arbitrary, flags);
    }

    private void Rebuild(byte[] frame)
    {
        SkeletonResurrectionService.RebuildForm1ProtectionFields(frame, inspection.DicMode2Form1QFaultLbas?.Contains(rootLba) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, rootLba, frame);
    }
}
