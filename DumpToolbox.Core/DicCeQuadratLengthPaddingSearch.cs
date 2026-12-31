using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Hash-screened hypotheses for a reused Joliet identifier buffer.
/// Its alignment byte depends on identifier length, not pathname or directory.</summary>
internal sealed class DicCeQuadratLengthPaddingSearch
{
    private sealed record Frame(long Lba, byte[] Original, byte[] Named, int User);
    private sealed record Slot(Frame Frame, int Offset, int Length, long Directory);
    private readonly SkeletonInspectionResult inspection;
    private readonly ImageCrc32Patches crc;
    private readonly IReadOnlyList<ImageBytePatch> naming;
    private readonly Slot[][] groups;
    private readonly uint[][] effects;
    private readonly uint required;
    private readonly bool directoryLocal;
    private readonly bool completeFourGlobalClasses;

    private DicCeQuadratLengthPaddingSearch(SkeletonInspectionResult inspection, ImageCrc32Patches crc,
        IReadOnlyList<ImageBytePatch> naming, Slot[][] groups, uint required, bool directoryLocal, bool completeFourGlobalClasses)
    {
        this.inspection = inspection; this.crc = crc; this.naming = naming; this.groups = groups; this.required = required;
        this.directoryLocal = directoryLocal;
        this.completeFourGlobalClasses = completeFourGlobalClasses;
        uint baseline = crc.Calculate(naming);
        effects = groups.Select(group => Enumerable.Range(0, 8)
            .Select(bit => baseline ^ crc.Calculate(Change([group], [(byte)(1 << bit)]))).ToArray()).ToArray();
    }

    internal static DicCeQuadratLengthPaddingSearch? Create(SkeletonInspectionResult inspection, string path,
        ImageCrc32Patches crc, IReadOnlyList<ImageBytePatch> naming, uint expected, CancellationToken token, bool directoryLocal = false,
        int? startupReuseLimit = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return null;
        using var stream = File.OpenRead(path);
        Frame Read(long lba)
        {
            if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount) throw new InvalidDataException();
            var original = new byte[2352]; long offset = (lba - inspection.BaseLba) * 2352;
            stream.Position = offset; stream.ReadExactly(original); var named = (byte[])original.Clone();
            foreach (var patch in naming)
            {
                long start = Math.Max(offset, patch.Offset), end = Math.Min(offset + 2352, patch.Offset + patch.Replacement.Length);
                if (end > start) patch.Replacement.AsSpan((int)(start - patch.Offset), (int)(end - start)).CopyTo(named.AsSpan((int)(start - offset)));
            }
            int user = DicLogImportService.CeQuadratBridgePayloadOffset(named);
            if (user < 0) throw new InvalidDataException();
            return new(lba, original, named, user);
        }
        try
        {
            var pvd = Read(inspection.BaseLba + 16);
            var payload = pvd.Named.AsSpan(pvd.User, 2048);
            string preparer = Encoding.ASCII.GetString(payload.Slice(446, 128));
            if (!payload.Slice(1, 5).SequenceEqual("CD001"u8) ||
                !(preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase))) return null;
            var pending = new Queue<(long Lba, uint Length)>();
            for (int n = 17; n < 64 && n < inspection.SectorCount; n++)
            {
                var vd = Read(inspection.BaseLba + n); var data = vd.Named.AsSpan(vd.User, 2048);
                if (data[0] == 255) break;
                if (data[0] == 2 && data.Slice(1, 5).SequenceEqual("CD001"u8) && data[88] == '%' && data[89] == '/')
                { pending.Enqueue((U(data, 158), U(data, 166))); break; }
            }
            var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
            var visited = new HashSet<long>(); var slots = new List<Slot>(); int sectors = 0;
            var identifiers = new List<(long Lba, int Position, int Length, long Directory)>();
            while (pending.TryDequeue(out var directory))
            {
                token.ThrowIfCancellationRequested(); if (!visited.Add(directory.Lba)) continue;
                if (directory.Length == 0 || directory.Length > 512 * 2048 || sectors + (directory.Length + 2047) / 2048 > 512) return null;
                for (int n = 0; n < (directory.Length + 2047) / 2048; n++)
                {
                    sectors++; var frame = Read(directory.Lba + n); var data = frame.Named.AsSpan(frame.User, 2048);
                    bool protectedSector = inspection.DicExactMainInfoLbas?.Contains(frame.Lba) == true ||
                        inspection.DicExactRawSectorOverrides?.ContainsKey(frame.Lba) == true ||
                        inspection.DicExactZeroSectorLbas?.Contains(frame.Lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(frame.Lba) == true ||
                        inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                            ? e.Extents.Any(x => frame.Lba >= x.ExtentLba && frame.Lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                            : frame.Lba >= e.ExtentLba && frame.Lba < e.ExtentLba + (e.DataLength + 2047) / 2048));
                    evidence.TryGetValue(frame.Lba, out var logged);
                    for (int pos = 0; pos < 2048 && data[pos] != 0; pos += data[pos])
                    {
                        int length = data[pos], id = pos + 32 < 2048 ? data[pos + 32] : 0;
                        if (length < 34 || pos + length > 2048 || id == 0 || 33 + id > length) return null;
                        if (id > 1) identifiers.Add((frame.Lba, pos, id, directory.Lba));
                        if ((data[pos + 25] & 2) != 0 && id > 1) pending.Enqueue((U(data, pos + 2), U(data, pos + 10)));
                        int pad = pos + 33 + id;
                        if (!protectedSector && id > 1 && id % 2 == 0 && pad < pos + length && data[pad] == 0 && (logged.Known is null || !logged.Known[pad]))
                            slots.Add(new(frame, pad, id, directory.Lba));
                    }
                }
            }
            // A reused buffer's initial byte survives only until a longer
            // identifier overwrites that position. Physical directory emission
            // order, including continuation sectors, determines that boundary.
            var initialSlots = new HashSet<(long Lba, int Offset)>(); int longest = 0;
            foreach (var scope in identifiers.GroupBy(id => directoryLocal ? id.Directory : 0))
            {
                longest = 0;
                foreach (var id in scope.OrderBy(id => id.Lba).ThenBy(id => id.Position))
                {
                    if (id.Length >= longest) initialSlots.Add((id.Lba, id.Position + 33 + id.Length));
                    longest = Math.Max(longest, id.Length);
                }
            }
            var groups = slots.Where(s => initialSlots.Contains((s.Frame.Lba, s.Offset)))
                .GroupBy(s => (Directory: directoryLocal ? s.Directory : 0, s.Length))
                .OrderBy(g => g.Key.Directory).ThenBy(g => g.Key.Length)
                .Select(g => startupReuseLimit is int reuses
                    ? g.OrderBy(s => s.Frame.Lba).ThenBy(s => s.Offset).Take(checked(reuses + 1)).ToArray()
                    : g.ToArray()).ToArray();
            if (groups.Length == 0 || groups.Length > (directoryLocal ? 64 : 16)) return null;
            // Four bytes consume the full CRC32 syndrome. Admit that larger
            // candidate only for the complete global startup model, including
            // unchanged-zero classes and every repeated startup position.
            // Captured/nonzero slots cannot be removed to manufacture four.
            var eligible = slots.Select(s => (s.Frame.Lba, s.Offset)).ToHashSet();
            bool completeFour = !directoryLocal && startupReuseLimit is null && groups.Length == 4 &&
                initialSlots.IsSubsetOf(eligible) &&
                identifiers.Where(id => initialSlots.Contains((id.Lba, id.Position + 33 + id.Length)))
                    .Select(id => id.Length).Distinct().Count() == 4;
            return new(inspection, crc, naming, groups, crc.Calculate(naming) ^ expected, directoryLocal, completeFour);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException) { return null; }
        static uint U(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(offset, 4));
    }

    internal IEnumerable<IReadOnlyList<ImageBytePatch>> Find(CancellationToken token)
    {
        foreach (var patches in Trial([], [])) yield return patches;
        // Formatter startup bytes can seed any root length class. Verify the remaining bytes against every
        // strong hash.
        if (!directoryLocal && groups.Length >= 4)
        {
            // A root directory can span several sectors. Its continuation records
            // use the same startup buffer; the owning directory extent, rather
            // than the sector containing a slot, proves their common scope.
            long root = groups.SelectMany(g => g).Min(s => s.Directory);
            var seeds = Enumerable.Range(0, groups.Length).Where(n => groups[n].Any(s => s.Directory == root)).ToArray();
            if (seeds.Length <= 8)
            {
                // Allow three arbitrary shared class bytes. A fourth class must use a known startup seed.
                foreach (int a in seeds) foreach (byte value in new byte[] { 0xbf, 1 })
                    foreach (var patches in Trial([a], [value])) yield return patches;
                if (groups.Length >= 5)
                    foreach (int a in seeds) foreach (int b in seeds.Where(b => b != a))
                        foreach (var patches in Trial([a, b], [0xbf, 1])) yield return patches;
            }
        }
        IEnumerable<IReadOnlyList<ImageBytePatch>> Trial(int[] fixedGroups, byte[] fixedValues)
        {
            uint delta = required;
            for (int n = 0; n < fixedGroups.Length; n++)
                for (int bit = 0; bit < 8; bit++) if ((fixedValues[n] & 1 << bit) != 0) delta ^= effects[fixedGroups[n]][bit];
            // Local scopes supply more possible classes. Limit them to two
            // unknown bytes to avoid a large population of CRC collisions.
            int maximum = directoryLocal ? 2 : fixedGroups.Length == 0 && completeFourGlobalClasses ? 4 : 3;
            for (int count = 1; count <= maximum; count++)
            foreach (int[] selection in Select(count, 0, []))
            {
                token.ThrowIfCancellationRequested();
                if (selection.Any(fixedGroups.Contains)) continue;
                var bits = selection.SelectMany(index => effects[index]).ToArray();
                foreach (uint solution in Crc32PatchSolver.Solve(bits, delta))
                {
                    byte[] values = Enumerable.Range(0, count).Select(n => (byte)(solution >> (8 * n))).ToArray();
                    if (values.Any(value => value == 0)) continue;
                    var chosen = fixedGroups.Concat(selection).Select(index => groups[index]).ToArray();
                    var patches = Change(chosen, fixedValues.Concat(values).ToArray());
                    if (crc.Calculate(patches) == (crc.Calculate(naming) ^ required)) yield return patches;
                }
            }
        }
        IEnumerable<int[]> Select(int remaining, int start, int[] chosen)
        {
            if (remaining == 0) { yield return chosen; yield break; }
            for (int n = start; n <= groups.Length - remaining; n++)
                foreach (var selection in Select(remaining - 1, n + 1, [..chosen, n])) yield return selection;
        }
    }
    private IReadOnlyList<ImageBytePatch> Change(Slot[][] chosen, byte[] values)
    {
        var frames = new Dictionary<long, (Frame Frame, byte[] Bytes)>();
        for (int n = 0; n < chosen.Length; n++) foreach (var slot in chosen[n])
        {
            if (!frames.TryGetValue(slot.Frame.Lba, out var frame)) frames[slot.Frame.Lba] = frame = (slot.Frame, (byte[])slot.Frame.Named.Clone());
            frame.Bytes[slot.Frame.User + slot.Offset] = values[n];
        }
        var changes = new List<ImageBytePatch>();
        foreach (var frame in frames.Values)
        {
            SkeletonResurrectionService.RebuildForm1ProtectionFields(frame.Bytes, inspection.DicMode2Form1QFaultLbas?.Contains(frame.Frame.Lba) == true);
            SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, frame.Frame.Lba, frame.Bytes);
            changes.Add(new((frame.Frame.Lba - inspection.BaseLba) * 2352, frame.Frame.Original, frame.Bytes));
        }
        // Metadata candidates may span several frames. Split their retained
        // portions instead of overlapping the regenerated sector replacements.
        var sectors = changes.OrderBy(p => p.Offset).ToArray();
        foreach (var patch in naming)
        {
            long cursor = patch.Offset, end = patch.Offset + patch.Original.Length;
            foreach (var change in sectors)
            {
                if (change.Offset + 2352 <= cursor || change.Offset >= end) continue;
                if (change.Offset > cursor) Add(cursor, change.Offset);
                cursor = Math.Min(end, change.Offset + 2352);
            }
            if (cursor < end) Add(cursor, end);
            void Add(long start, long finish) => changes.Add(new(start,
                patch.Original.AsSpan((int)(start - patch.Offset), (int)(finish - start)).ToArray(),
                patch.Replacement.AsSpan((int)(start - patch.Offset), (int)(finish - start)).ToArray()));
        }
        return changes;
    }
}
