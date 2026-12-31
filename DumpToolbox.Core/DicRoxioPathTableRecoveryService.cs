using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Tests Easy CD Creator path-table buffers retaining logged descriptors or reconstructed directories beyond the table's logical end.</summary>
public sealed class DicRoxioPathTableRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string path,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        ImageCrc32Patches? crcScreen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var overlay = (metadataPatches ?? []).ToDictionary(p => p.Offset);
        using var stream = File.OpenRead(path);
        byte[]? Read(long lba, bool applyOverlay = true)
        {
            long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
            if (offset < 0 || offset + inspection.SectorSize > stream.Length) return null;
            var frame = new byte[inspection.SectorSize]; stream.Position = offset; stream.ReadExactly(frame);
            if (!applyOverlay || !overlay.TryGetValue(offset, out var patch)) return frame;
            return frame.AsSpan().SequenceEqual(patch.Original) ? patch.Replacement : null;
        }
        static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
        byte[]? pvd = null, svd = null; long pvdLba = -1, svdLba = -1;
        for (long lba = inspection.BaseLba + 16; lba < inspection.BaseLba + 64; lba++)
        {
            var frame = Read(lba); if (frame is null) continue; int user = User(frame);
            if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) continue;
            if (frame[user] == 1 && pvd is null) { pvd = frame; pvdLba = lba; }
            if (frame[user] == 2 && frame[user + 88] == 37 && frame[user + 89] == 47 && svd is null) { svd = frame; svdLba = lba; }
        }
        if (pvd is null || svd is null || !Encoding.ASCII.GetString(pvd, User(pvd) + 574, 128).Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase)) return null;
        int pvdUser = User(pvd), svdUser = User(svd);
        uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(svdUser + 132));
        if (bytes == 0 || bytes > 8 * 1024 * 1024 || bytes != BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(svdUser + 136)) || bytes % 2048 == 0) return null;
        int tail = (int)(bytes % 2048);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = path }, cancellationToken);
        var seeds = new List<(byte[] Data, string Label)>();
        void CapturedSeed(long lba, byte[] frame, int user, string label)
        {
            if (evidence.TryGetValue(lba, out var captured) &&
                Enumerable.Range(tail, 2048 - tail).All(n => captured.Known[n] && captured.Data[n] == frame[user + n]))
                seeds.Add((captured.Data, label));
        }
        CapturedSeed(pvdLba, pvd, pvdUser, "logged PVD");
        CapturedSeed(svdLba, svd, svdUser, "logged SVD");
        var tableSectors = new HashSet<long>();
        foreach (var descriptor in new[] { pvd, svd })
        {
            int user = User(descriptor);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(user + 132));
            foreach (int field in new[] { 140, 144, 148, 152 })
            {
                uint start = field < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(user + field)) : BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(user + field));
                if (start > 0 && length <= 8 * 1024 * 1024)
                    for (long n = 0; n < (length + 2047L) / 2048; n++) tableSectors.Add(start + n);
            }
        }
        foreach (long lba in DicLogImportService.ReadFilesystemProtection(inspection with { SkeletonPath = path }, cancellationToken)
                     .Where(lba => !tableSectors.Contains(lba)).OrderDescending().Take(4096))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = Read(lba); if (frame is null) continue;
            int user = User(frame); if (user < 0) continue;
            int record = frame[user];
            if (record < 34 || 33 + frame[user + 32] > record) continue;
            seeds.Add((frame.AsSpan(user, 2048).ToArray(), $"reconstructed directory at LBA {lba}"));
        }
        // Each endian table is written through its own reused page. Their
        // residual tails need not have the same source, and either may remain
        // initialized. Keep logical table bytes and captured bytes authoritative.
        List<(string Label, IReadOnlyList<ImageBytePatch> Patches)> EndianRecipes(bool big)
        {
            var recipes = new List<(string, IReadOnlyList<ImageBytePatch>)> { ("unchanged", []) };
            var seen = new HashSet<string>(StringComparer.Ordinal) { DicCombinedMetadata.CandidateFingerprint([]) };
            foreach (var seed in seeds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var patches = new List<ImageBytePatch>(); bool valid = true;
                foreach (int field in big ? new[] { 148, 152 } : new[] { 140, 144 })
                {
                    uint table = big ? BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(svdUser + field)) : BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(svdUser + field));
                    if (table == 0) continue;
                    long lba = table + (bytes - 1) / 2048;
                    if (primary.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                        inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                        inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
                        inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                        inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                        inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                            ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                            : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) { valid = false; break; }
                    var before = Read(lba, false); var current = Read(lba); if (before is null || current is null || User(current) < 0) { valid = false; break; }
                    int user = User(current);
                    if (evidence.TryGetValue(lba, out var known) && Enumerable.Range(tail, 2048 - tail).Any(n => known.Known[n] && known.Data[n] != seed.Data[n])) { valid = false; break; }
                    var after = (byte[])current.Clone(); seed.Data.AsSpan(tail).CopyTo(after.AsSpan(user + tail));
                    if (inspection.SectorSize == 2352)
                    {
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(after, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, after);
                    }
                    if (!before.AsSpan().SequenceEqual(after)) patches.Add(new((lba - inspection.BaseLba) * inspection.SectorSize, before, after));
                }
                var distinct = patches.GroupBy(p => p.Offset).Select(g => g.First()).ToArray();
                if (valid && seen.Add(DicCombinedMetadata.CandidateFingerprint(distinct))) recipes.Add((seed.Label, distinct));
            }
            return recipes;
        }
        var littleRecipes = EndianRecipes(false); var bigRecipes = EndianRecipes(true);
        if (littleRecipes.Count == 1 && bigRecipes.Count == 1) return null;
        stream.Dispose();
        if (crcScreen is null)
        {
            if (baseline?.Hashes.ContainsKey("CRC32") != true)
                baseline = await new HashCalculationService().CalculateAsync(path,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new(new FileInfo(path).Length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        }
        var eof = SkeletonResurrectionService.PreviewEofSlackCandidates(inspection, matches, path, cancellationToken);
        // CRC contributions of disjoint replacements combine by XOR. Index one
        // endian's contributions instead of materializing the seed cross product.
        // This is only a screen; every candidate still needs all supplied hashes.
        uint originalCrc = crcScreen.Calculate([]);
        var bigByDelta = bigRecipes.GroupBy(r => crcScreen.Calculate(r.Patches) ^ originalCrc).ToDictionary(g => g.Key, g => g.ToArray());
        string candidate = path + "." + Guid.NewGuid().ToString("N") + ".roxio-table-candidate";
        try
        {
            foreach (var tailRecipe in eof)
            foreach (var little in littleRecipes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!DicCombinedMetadata.TryCombine(metadataPatches ?? [], tailRecipe.Patches, out var context) ||
                    !DicCombinedMetadata.TryCombine(context, little.Patches, out var left)) continue;
                uint needed = expected ^ crcScreen.Calculate(left);
                if (!bigByDelta.TryGetValue(needed, out var rightRecipes)) continue;
                foreach (var big in rightRecipes)
                {
                    if (!DicCombinedMetadata.TryCombine(left, big.Patches, out var combined) || combined.Count == 0 || crcScreen.Calculate(combined) != expected) continue;
                    await new DicLogImportService().MaterializeJolietPreviewAsync(path, candidate, new(new(true, 0, 0, 0, "Roxio path-table buffer residue", []), combined), cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                    if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                    File.Move(candidate, path, true);
                    progress?.Report($"ROXIO: Type-L tail from {little.Label}; Type-M tail from {big.Label}; {tailRecipe.Pattern}. Size and every original image hash match.");
                    return hashes with { FilePath = path };
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
