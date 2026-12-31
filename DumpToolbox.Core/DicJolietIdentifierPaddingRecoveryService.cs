using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Bounded authoring-family record-buffer residue candidates. Identifier
/// length selects shared padding slots; original whole-image hashes alone accept them.</summary>
public sealed class DicJolietIdentifierPaddingRecoveryService
{
    private SkeletonInspectionResult? _inspection;
    private IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> _known = new Dictionary<long, (byte[], bool[])>();
    private IReadOnlySet<long> _primary = new HashSet<long>();
    private IReadOnlySet<long> _zeroPrimaryPaddingExtents = new HashSet<long>();
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? hashes = null, IProgress<string>? progress = null, CancellationToken token = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null, ImageCrc32Patches? screen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long imageLength = new FileInfo(imagePath).Length;
        if (inspection.SectorCount <= 0 || imageLength % 2352 != 0 || imageLength / 2352 != inspection.SectorCount) return null;
        var supplied = (metadataPatches ?? []).ToDictionary(p => p.Offset);
        if (supplied.Values.Any(p => p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352)) return null;
        if (!ReferenceEquals(_inspection, inspection))
        {
            _known = DicLogImportService.ReadFillEvidence(inspection, token);
            _primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
            _zeroPrimaryPaddingExtents = DicLogImportService.ReadZeroPrimaryIdentifierPaddingExtents(inspection, token);
            _inspection = inspection;
        }
        var known = _known; var primary = _primary;
        using var stream = File.OpenRead(imagePath);
        var originals = new Dictionary<long, byte[]>(); var frames = new Dictionary<long, byte[]>();
        byte[]? Read(long lba)
        {
            if (frames.TryGetValue(lba, out var cached)) return cached;
            long offset = (lba - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > stream.Length) return null;
            var frame = new byte[2352]; stream.Position = offset; stream.ReadExactly(frame); originals[lba] = frame;
            if (supplied.TryGetValue(offset, out var patch)) { if (!frame.AsSpan().SequenceEqual(patch.Original)) return null; frame = patch.Replacement; }
            return frames[lba] = frame;
        }
        int User(byte[] f) => DicLogImportService.CeQuadratBridgePayloadOffset(f);
        bool ceQuadrat = false, imapi = false; var queue = new Queue<(long Lba, long Length)>();
        for (long lba = 16; lba < 64; lba++)
        {
            var f = Read(lba); if (f is null) break; int u = User(f); if (u < 0 || !f.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) continue;
            if (f[u] == 1)
            {
                string preparer = Encoding.ASCII.GetString(f, u + 446, 128);
                ceQuadrat = preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);
                imapi = preparer.Contains("IMAPI ISO-9660 Formatter", StringComparison.OrdinalIgnoreCase);
            }
            if (f[u] == 2 && f[u + 88] == '%' && f[u + 89] == '/' && f[u + 90] is (byte)'@' or (byte)'C' or (byte)'E')
                queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 158)), BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 166))));
        }
        if ((!ceQuadrat && !imapi) || queue.Count != 1) return null;
        long supplementaryRoot = queue.Peek().Lba;
        if (imapi) progress?.Report("IMAPI DIRECTORY PADDING: checking unlogged supplementary directory identifier padding.");
        var classes = new Dictionary<int, List<(long Lba, int Position)>>();
        var rootClasses = new Dictionary<int, List<(long Lba, int Position)>>();
        var directoryRecords = new List<(long Start, List<(long Lba, int Position, byte[] Bytes)> Records)>();
        var zeroPrimaryClasses = new Dictionary<int, List<(long Lba, int Position)>>(); var visited = new HashSet<long>();
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested(); var d = queue.Dequeue(); if (!visited.Add(d.Lba)) continue;
            if (visited.Count > 4096 || d.Length <= 0 || d.Length > 8 * 1024 * 1024) return null;
            var records = new List<(long Lba, int Position, byte[] Bytes)>();
            for (long sector = 0; sector < (d.Length + 2047) / 2048; sector++)
            {
                long lba = d.Lba + sector; var f = Read(lba);
                if (f is null || primary.Contains(lba) || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                    inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                    inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true)
                {
                    if (imapi) progress?.Report($"IMAPI DIRECTORY PADDING: directory LBA {lba} is unavailable or protected by native evidence.");
                    return null;
                }
                int u = User(f); if (u < 0) return null;
                if (inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
                    (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048) : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
                for (int p = 0; p < Math.Min(2048, d.Length - sector * 2048);)
                {
                    int r = u + p, length = f[r]; if (length == 0) break;
                    if (length < 34 || p + length > 2048) return null;
                    int id = f[r + 32]; if (id < 1 || 33 + id > length) return null;
                    bool dot = id == 1 && f[r + 33] is 0 or 1;
                    if (imapi) records.Add((lba, r, f.AsSpan(r, length).ToArray()));
                    if ((f[r + 25] & 2) != 0 && !dot) queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(r + 2)), BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(r + 10))));
                    bool applicableRecord = imapi ? (f[r + 25] & 2) != 0 : (f[r + 25] & 2) == 0;
                    if (!dot && applicableRecord && id % 2 == 0 && 33 + id < length && f[r + 33 + id] == 0 &&
                        !(known.TryGetValue(lba, out var evidence) && evidence.Known[p + 33 + id]))
                    {
                        if (!classes.TryGetValue(id, out var slots)) classes[id] = slots = [];
                        slots.Add((lba, r + 33 + id));
                        if (imapi && d.Lba == supplementaryRoot)
                        {
                            if (!rootClasses.TryGetValue(id, out var rootSlots)) rootClasses[id] = rootSlots = [];
                            rootSlots.Add((lba, r + 33 + id));
                        }
                        if (!imapi && _zeroPrimaryPaddingExtents.Contains(BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(r + 2))))
                        {
                            if (!zeroPrimaryClasses.TryGetValue(id, out var zeroSlots)) zeroPrimaryClasses[id] = zeroSlots = [];
                            zeroSlots.Add((lba, r + 33 + id));
                        }
                    }
                    p += length;
                }
            }
            if (imapi) directoryRecords.Add((d.Lba, records));
        }
        if (classes.Count == 0 || classes.Count > 64) return null;
        if (imapi) progress?.Report($"IMAPI DIRECTORY PADDING: {classes.Count} identifier-length classes; {classes.Values.Sum(g => g.Count)} unlogged child-directory slots.");
        hashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
        screen ??= new(stream.Length, Convert.ToUInt32(hashes.Hashes["CRC32"], 16));
        uint current = screen.Calculate(supplied.Values.ToArray());
        if (imapi)
        {
            // Replay one record scratch buffer in physical directory order.
            // Special records seed it twelve bytes later than ordinary rows;
            // identifier alignment padding is not written. All seed fields and
            // ordinary identifiers come from the generated native/source tree.
            var scratch = new byte[512];
            var eligible = classes.Values.SelectMany(g => g).ToHashSet();
            var predicted = new Dictionary<byte, List<(long Lba, int Position)>>();
            foreach (var directory in directoryRecords.OrderBy(d => d.Start))
            foreach (var row in directory.Records)
            {
                token.ThrowIfCancellationRequested();
                var record = row.Bytes; int id = record[32], padding = 33 + id;
                bool dot = id == 1 && record[33] is 0 or 1;
                bool hasPadding = (id & 1) == 0 && padding < record.Length;
                var slot = (row.Lba, row.Position + padding);
                if (!dot && (record[25] & 2) != 0 && hasPadding && eligible.Contains(slot) && scratch[padding] != 0)
                {
                    if (!predicted.TryGetValue(scratch[padding], out var slots)) predicted[scratch[padding]] = slots = [];
                    slots.Add(slot);
                }
                int displacement = dot ? 12 : 0;
                for (int n = 0; n < record.Length; n++)
                    if (!hasPadding || n != padding) scratch[n + displacement] = record[n];
            }
            if (predicted.Count > 0)
            {
                var patches = Change(predicted.Select(p => (p.Value, p.Key)).ToArray());
                if (screen.Calculate(patches) == expected)
                {
                    string candidate = imagePath + $".{Guid.NewGuid():N}.imapi-scratch-candidate";
                    try
                    {
                        await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                            new(new(true, 0, 0, 0, "IMAPI shifted special-record scratch history", []), patches), cancellationToken: token);
                        var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
                        bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || actual.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                        if (actual.FileLength == imageLength && Match("CRC32", inspection.ExpectedImageCrc32) &&
                            Match("MD5", inspection.ExpectedImageMd5) && Match("SHA-1", inspection.ExpectedImageSha1))
                        {
                            token.ThrowIfCancellationRequested(); stream.Dispose(); File.Move(candidate, imagePath, true);
                            progress?.Report("IMAPI SCRATCH PADDING: Shifted special-record history matches size and every supplied target hash; names, dates, extents and file data were retained.");
                            return actual with { FilePath = imagePath };
                        }
                    }
                    finally { if (File.Exists(candidate)) File.Delete(candidate); }
                }
            }
        }
        var groups = classes.Values.Concat(zeroPrimaryClasses.Values).Concat(rootClasses.Values).Where(g => g.Count >= (imapi ? 1 : 2))
            .DistinctBy(g => string.Join(';', g)).ToArray();
        var deltas = groups.Select(group => Enumerable.Range(0, 8)
            .Select(bit => current ^ screen.Calculate(Change([(group, (byte)(1 << bit))]))).ToArray()).ToArray();
        for (int g = 0; g < groups.Length; g++)
        {
            var group = groups[g]; var bits = deltas[g];
            // At most one arbitrary residue class plus one binary residue class.
            // Never solve unrestricted bytes or use CRC alone as acceptance.
            for (int flag = -1; flag < groups.Length; flag++)
            {
                if (flag == g) continue;
                if (flag >= 0 && groups[flag].Intersect(group).Any()) continue;
            for (int value = 1; value <= 255; value++)
            {
                uint delta = 0; for (int bit = 0; bit < 8; bit++) if ((value & (1 << bit)) != 0) delta ^= bits[bit];
                if (flag >= 0) delta ^= deltas[flag][0];
                if ((current ^ delta) != expected) continue;
                var choices = new List<(List<(long Lba, int Position)> Group, byte Value)> { (group, (byte)value) };
                if (flag >= 0) choices.Add((groups[flag], 1));
                var patches = Change(choices); if (screen.Calculate(patches) != expected) continue;
                stream.Dispose(); string candidate = imagePath + $".{Guid.NewGuid():N}.identifier-padding-candidate";
                try
                {
                    string family = imapi ? "IMAPI directory" : "CeQuadrat";
                    await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(new(true, 0, 0, 0, $"{family} shared identifier padding residue", []), patches), cancellationToken: token);
                    var verified = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
                    bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || verified.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                    if (verified.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                    File.Move(candidate, imagePath, true); progress?.Report($"{family.ToUpperInvariant()}: {choices.Sum(c => c.Group.Count)} shared identifier padding bytes recovered; every original image hash verifies."); return verified;
                }
                finally { if (File.Exists(candidate)) File.Delete(candidate); }
            }
            }
        }
        return null;

        IReadOnlyList<ImageBytePatch> Change(IReadOnlyList<(List<(long Lba, int Position)> Group, byte Value)> choices)
        {
            var patches = supplied.Values.ToDictionary(p => p.Offset);
            foreach (var sector in choices.SelectMany(c => c.Group.Select(s => (s.Lba, s.Position, c.Value))).GroupBy(s => s.Lba))
            {
                byte[] replacement = (byte[])frames[sector.Key].Clone(); foreach (var slot in sector) replacement[slot.Position] = slot.Value;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(sector.Key) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, sector.Key, replacement);
                long offset = (sector.Key - inspection.BaseLba) * 2352; patches[offset] = new(offset, originals[sector.Key], replacement);
            }
            return patches.Values.ToArray();
        }
    }
}
