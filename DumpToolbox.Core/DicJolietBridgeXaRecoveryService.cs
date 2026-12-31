using System.Text;

namespace DumpToolbox.Core;

/// <summary>A closed paired CD-Bridge namespace and one uniform XA record group; never a writer default.</summary>
public sealed class DicJolietBridgeXaRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryNativeOrderAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken, bridgeXa: true);
}

internal sealed partial class DicJolietNativeNamespace
{
    private static HashSet<long>? DeclaredBridgeCells(SkeletonInspectionResult inspection, NativeEvidence native, NamespaceView view)
    {
        var cells = view.Cells.Concat(view.TableCells).ToHashSet();
        if (cells.Count > SectorBudget || cells.Overlaps(native.Primary) || cells.Any(l => l < 0 || l >= inspection.SectorCount) ||
            inspection.Entries.Any(e => e.DataLength > 0 && cells.Any(l => e.Extents is { Count: > 0 }
                ? e.Extents.Any(x => l >= x.ExtentLba && l < x.ExtentLba + (x.DataLength + 2047) / 2048)
                : l >= e.ExtentLba && l < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        return cells;
    }

    internal static int BridgeXaCrcRank(IEnumerable<uint> values)
    {
        var pivots = new uint[32]; int rank = 0;
        foreach (uint value in values)
        {
            uint v = value;
            for (int bit = 31; bit >= 0 && v != 0; bit--)
            {
                if ((v & (1u << bit)) == 0) continue;
                if (pivots[bit] != 0) v ^= pivots[bit];
                else { pivots[bit] = v; rank++; break; }
            }
        }
        return rank;
    }

    private static List<ImageBytePatch>? FindBridgeXaPatches(SkeletonInspectionResult inspection, string path, NativeEvidence native,
        NamespaceView after, IReadOnlyList<ImageBytePatch> metadata, IReadOnlySet<long> allowed, ImageCrc32Patches screen, uint target, CancellationToken token)
    {
        var sourceNumbers = new HashSet<byte>();
        foreach (var rows in native.PrimaryRecords.Values)
            foreach (var row in rows)
            {
                int tail = 33 + row[32] + (row[32] % 2 == 0 ? 1 : 0);
                var semantic = DicLogImportService.GetSemanticXaSystemUse(row.AsSpan(tail).ToArray());
                if (semantic is null || semantic.Length != 14) return null;
                sourceNumbers.Add(semantic[8]);
            }
        if (sourceNumbers.Count != 1) return null;
        var fields = new Dictionary<long, List<int>>(); int count = 0;
        foreach (var node in after.Nodes)
        {
            byte[] body = after.Bodies[node.Path];
            for (int sector = 0; sector < body.Length; sector += 2048)
                for (int at = sector; at < sector + 2048 && body[at] != 0; at += body[at])
                {
                    int length = body[at], id = body[at + 32], tail = at + 33 + id + (id % 2 == 0 ? 1 : 0);
                    var semantic = DicLogImportService.GetSemanticXaSystemUse(body.AsSpan(tail, at + length - tail).ToArray());
                    if (semantic is null || semantic.Length != 14 || semantic[8] != sourceNumbers.Single()) return null;
                    int field = at + length - 14 + 8;
                    long lba = node.Extent + sector / 2048;
                    if (!fields.TryGetValue(lba, out var list)) fields[lba] = list = [];
                    list.Add(field - sector); if (++count > 16384) return null;
                }
        }
        if (count < 4 || fields.Count > SectorBudget) return null;
        var originals = new Dictionary<long, byte[]>(); var staged = new Dictionary<long, byte[]>();
        var initial = metadata.ToDictionary(p => p.Offset);
        using (var raw = File.OpenRead(path))
            foreach (long lba in fields.Keys)
            {
                token.ThrowIfCancellationRequested(); var frame = new byte[2352]; raw.Position = lba * 2352; raw.ReadExactly(frame);
                originals[lba] = frame; staged[lba] = initial.TryGetValue(lba * 2352, out var p) ? p.Replacement : frame;
            }
        List<ImageBytePatch> Build(byte number)
        {
            var patches = initial.ToDictionary(p => p.Key, p => p.Value);
            foreach (var pair in fields)
            {
                byte[] old = originals[pair.Key], next = staged[pair.Key].ToArray(); int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(next);
                foreach (int field in pair.Value) next[user + field] = number;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(next);
                if (old.AsSpan().SequenceEqual(next)) patches.Remove(pair.Key * 2352);
                else patches[pair.Key * 2352] = new(pair.Key * 2352, old, next);
            }
            return patches.Values.OrderBy(p => p.Offset).ToList();
        }
        uint zero = screen.Calculate(Build(0));
        var basis = Enumerable.Range(0, 8).Select(bit => screen.Calculate(Build((byte)(1 << bit))) ^ zero).ToArray();
        // Rank eight proves the finite byte family has at most one CRC match,
        // so even a wrong strong hash cannot cause another image trial.
        if (BridgeXaCrcRank(basis) != 8) return null;
        for (int value = 0; value < 256; value++)
        {
            token.ThrowIfCancellationRequested(); uint candidate = zero;
            for (int bit = 0; bit < 8; bit++) if ((value & (1 << bit)) != 0) candidate ^= basis[bit];
            if (candidate != target) continue;
            var selected = Build((byte)value);
            if (selected.Count is 0 or > SectorBudget || selected.Any(p => UnsupportedRawRecipes(inspection).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection, p, allowed, native.Primary, native.Known)) ||
                screen.Calculate(selected) != target) return null;
            return selected;
        }
        return null;
    }
}
