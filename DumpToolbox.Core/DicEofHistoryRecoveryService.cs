using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-only recovery of one underflowing cached-sector prefix from earlier file data.</summary>
public sealed class DicEofHistoryRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(inspection, matches, imagePath, baselineHashes, progress, cancellationToken), cancellationToken);

    private sealed record Search(EofSlackRule Rule, IReadOnlyList<ImageBytePatch> Patches,
        ImageBytePatch Destination, long Lba, long FileStart, int Eof, int Prefix, uint WantedDelta, uint[][] Contributions);

    private static async Task<HashCalculationResult?> RecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath, HashCalculationResult? baseline,
        IProgress<string>? progress, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.SectorCount > 450_000 || new FileInfo(imagePath).Length != inspection.SectorCount * 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath,
                out var system, out var application, out var preparer, token) ||
            !application.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase)) return null;
        var set = EofSlackRuleService.Load();
        var rules = EofSlackRuleService.FindMatches(set, system, application, preparer)
            .Concat(EofSlackRuleService.FindFamilyHashTrialFallbacks(set, system, application, preparer))
            .Where(r => r.BufferSectorCount > 0 && r.BufferSectorOffsetStep == -4 && r.TailBlockSize == 2048)
            .DistinctBy(r => (r.DeltaSectors, r.BufferSectorCount)).ToArray();
        if (rules.Length == 0) return null;
        var files = inspection.Entries.Where(e => !e.IsSpecial && e.RequiresSource && matches.ContainsKey(e.Path))
            .Select(e => matches[e.Path].Entry).Where(e => e.DataLength > 0 && !e.ContainsMode2Form2 &&
                e.Extents is not { Count: > 1 } &&
                (e.PhysicalSectorCount == 0 || e.PhysicalSectorCount == (e.DataLength + 2047) / 2048)).ToArray();
        if (files.Length == 0) return null;
        baseline ??= await new HashCalculationService().CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: token);
        var crc = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        var searches = new List<Search>();
        foreach (var rule in rules)
        {
            token.ThrowIfCancellationRequested();
            var eligible = files.Select(e => (Entry: e, Start: e.Extents is { Count: 1 } ? e.Extents[0].ExtentLba : e.ExtentLba))
                .Where(p => p.Entry.DataLength % 2048 > 0).Select(p =>
                    (p.Entry, p.Start, Lba: p.Start + p.Entry.DataLength / 2048, Eof: (int)(p.Entry.DataLength % 2048)))
                .Select(p => (p.Entry, p.Start, p.Lba, p.Eof, Prefix: (int)(p.Lba % rule.BufferSectorCount) * 4 - p.Eof))
                .Where(p => p.Prefix is > 12 and <= 128 && p.Lba - rule.DeltaSectors >= inspection.BaseLba)
                .DistinctBy(p => p.Lba).ToArray();
            // Only one unknown prefix is changed at a time. Decline large independent
            // products rather than silently treating a partial component as a match.
            if (eligible.Length is 0 or > 4) continue;
            var patches = SkeletonResurrectionService.PreviewMasteringEofResidueRule(inspection, matches, imagePath, rule, token, out _);
            uint recipeCrc = crc.Calculate(patches);
            foreach (var item in eligible)
            {
                if (inspection.DicExactRawSectorOverrides?.ContainsKey(item.Lba) == true ||
                    inspection.DicExactMainInfoLbas?.Contains(item.Lba) == true ||
                    DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, item.Lba) != item.Eof ||
                    files.Any(e => e != item.Entry && e.ExtentLba <= item.Lba &&
                        e.ExtentLba * 2048 + e.DataLength > item.Lba * 2048 + item.Eof)) continue;
                var destination = patches.FirstOrDefault(p => p.Offset == (item.Lba - inspection.BaseLba) * 2352);
                if (destination is null || User(destination.Replacement) != 24) continue;
                int count = item.Prefix - 12;
                var zero = destination.Replacement;
                if (zero.AsSpan(24 + item.Eof, count + 4).ContainsAnyExcept((byte)0)) continue;
                var screen = new ImageCrc32Patches(new FileInfo(imagePath).Length, recipeCrc);
                var tables = new uint[count][];
                for (int index = 0; index < count; index++)
                {
                    var bits = new uint[8];
                    for (int bit = 0; bit < 8; bit++)
                    {
                        byte[] variant = (byte[])zero.Clone(); variant[24 + item.Eof + index] = (byte)(1 << bit);
                        Protect(inspection, item.Lba, variant);
                        bits[bit] = recipeCrc ^ screen.Calculate([new(destination.Offset, zero, variant)]);
                    }
                    var table = tables[index] = new uint[256];
                    for (int value = 1; value < 256; value++)
                        for (int bit = 0; bit < 8; bit++) if ((value & (1 << bit)) != 0) table[value] ^= bits[bit];
                }
                searches.Add(new(rule, patches, destination, item.Lba, item.Start, item.Eof, item.Prefix, expected ^ recipeCrc, tables));
            }
        }
        if (searches.Count == 0) return null;
        progress?.Report($"EOF HISTORY: Screening {searches.Count} bounded shifted-cache prefix case(s) against earlier full file sectors; every supplied hash is required.");
        string candidate = imagePath + $".{Guid.NewGuid():N}.eof-history-candidate";
        long tested = 0;
        try
        {
            // A cache generation can leave a partial word before an older payload
            // window. Bound both the generation distance and the trailing window;
            // CRC determines the 16-bit word, not any reference-sector bytes.
            using (var history = File.OpenRead(imagePath))
            {
                byte[] frame = new byte[2352];
                foreach (var job in searches.Where(s => s.Prefix - 12 >= 4))
                {
                    int count = job.Prefix - 12;
                    var words = new Dictionary<uint, ushort>(65536);
                    for (int word = 0; word < 65536; word++)
                        words.TryAdd(job.Contributions[0][word & 255] ^ job.Contributions[1][word >> 8], (ushort)word);
                    for (int generation = 1; generation <= 16; generation++)
                    {
                        token.ThrowIfCancellationRequested();
                        long lba = job.Lba - generation * job.Rule.DeltaSectors - 1;
                        if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount ||
                            !files.Any(e =>
                            {
                                long start = e.Extents is { Count: 1 } ? e.Extents[0].ExtentLba : e.ExtentLba;
                                return lba >= start && lba < start + e.DataLength / 2048;
                            })) continue;
                        history.Position = (lba - inspection.BaseLba) * 2352; history.ReadExactly(frame);
                        if (User(frame) != 24) continue;
                        for (int offset = 2048 - 128; offset + count <= 2048; offset++)
                        {
                            uint required = job.WantedDelta;
                            for (int index = 2; index < count; index++)
                                required ^= job.Contributions[index][frame[24 + offset + index]];
                            tested++;
                            if (!words.TryGetValue(required, out ushort word)) continue;
                            byte[] prefix = frame.AsSpan(24 + offset, count).ToArray();
                            prefix[0] = (byte)word; prefix[1] = (byte)(word >> 8);
                            var verified = await VerifyAsync(job, prefix, $"generation {generation}, history LBA {lba}, payload offset {offset}, leading bytes {Convert.ToHexString(prefix.AsSpan(0, 2))}");
                            if (verified is null) continue;
                            history.Dispose(); File.Move(candidate, imagePath, true);
                            progress?.Report("EOF HISTORY: Bounded cache history and partial leading word match every supplied target hash.");
                            return verified;
                        }
                    }
                }
            }
            using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 2352 * 256, FileOptions.SequentialScan);
            byte[] batch = new byte[2352 * 256];
            long sector = inspection.BaseLba;
            while (input.Position < input.Length)
            {
                token.ThrowIfCancellationRequested();
                int bytes = (int)Math.Min(batch.Length, input.Length - input.Position); input.ReadExactly(batch.AsSpan(0, bytes));
                for (int at = 0; at < bytes; at += 2352, sector++)
                {
                    if (User(batch.AsSpan(at, 2352)) != 24) continue;
                    foreach (var job in searches)
                    {
                        // The history comes only from earlier, complete sectors of
                        // the same restored ordinary file, never metadata or EOF slack.
                        if (sector < job.FileStart || sector >= job.Lba) continue;
                        uint delta = 0; int count = job.Prefix - 12, start = at + 24 + 2048 - (job.Prefix - 8);
                        for (int index = 0; index < count; index++) delta ^= job.Contributions[index][batch[start + index]];
                        tested++;
                        if (delta != job.WantedDelta) continue;
                        var hashes = await VerifyAsync(job, batch.AsSpan(start, count).ToArray(), $"same-file history LBA {sector}");
                        if (hashes is null) continue;
                        input.Dispose(); File.Move(candidate, imagePath, true);
                        progress?.Report($"EOF HISTORY: Same-file prefix history and shifted EOF recipe match every supplied target hash ({tested:N0} source/recipe checks).");
                        return hashes;
                    }
                }
            }
            progress?.Report($"EOF HISTORY: No all-hash match after {tested:N0} source/recipe checks; original rebuild retained.");
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }

        async Task<HashCalculationResult?> VerifyAsync(Search job, byte[] prefix, string detail)
        {
            byte[] replacement = (byte[])job.Destination.Replacement.Clone();
            prefix.CopyTo(replacement, 24 + job.Eof); Protect(inspection, job.Lba, replacement);
            var patches = job.Patches.Where(p => p.Offset != job.Destination.Offset)
                .Append(new ImageBytePatch(job.Destination.Offset, job.Destination.Original, replacement)).ToArray();
            if (crc.Calculate(patches) != expected) return null;
            progress?.Report($"EOF HISTORY: CRC32 candidate, delta {job.Rule.DeltaSectors}, period {job.Rule.BufferSectorCount}, destination LBA {job.Lba}; {detail}; checking all supplied hashes.");
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "bounded cache-prefix history", []), patches), cancellationToken: token);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string name, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[name].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            return hashes.FileLength == inspection.SectorCount * 2352 && Match("CRC32", inspection.ExpectedImageCrc32) &&
                Match("MD5", inspection.ExpectedImageMd5) && Match("SHA-1", inspection.ExpectedImageSha1) ? hashes : null;
        }
    }

    private static int User(ReadOnlySpan<byte> frame) => frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
    private static void Protect(SkeletonInspectionResult inspection, long lba, byte[] frame)
    {
        SkeletonResurrectionService.RebuildForm1ProtectionFields(frame, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, frame);
    }
}
