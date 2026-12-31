using static DumpToolbox.Core.DicJolietNativeNamespace;
namespace DumpToolbox.Core;

public sealed partial class DicJolietPrimaryOrderRecoveryService
{
    // ReadNative proves that every complete primary file identifier omits a
    // version. This single candidate applies the same convention to the already
    // validated supplementary namespace, without changing order or allocation.
    private static async Task<HashCalculationResult?> TryOmitNativeVersionsAsync(
        SkeletonInspectionResult inspection, string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, NativeEvidence native, SourceEvidence sources, NamespaceView before,
        IReadOnlySet<long> allowed, HashCalculationResult baseline, uint initial, uint wanted,
        IProgress<string>? progress, CancellationToken token)
    {
        var patches = new List<ImageBytePatch>(); var unsupported = UnsupportedRawRecipes(inspection).ToHashSet();
        int files = 0;
        using (var input = File.OpenRead(imagePath))
            foreach (var node in before.Nodes)
            {
                token.ThrowIfCancellationRequested();
                var packed = new byte[before.Bodies[node.Path].Length]; int at = 0;
                foreach (var record in before.Records[node.Path])
                {
                    var row = record; int nameLength = row[32]; bool file = (row[25] & 2) == 0;
                    if (file)
                    {
                        if (nameLength < 6 || (nameLength & 1) != 0 ||
                            !row.AsSpan(33 + nameLength - 4, 4).SequenceEqual(new byte[] { 0, 59, 0, 49 })) return null;
                        var shortened = new byte[row.Length - 4];
                        row.AsSpan(0, 33 + nameLength - 4).CopyTo(shortened);
                        row.AsSpan(33 + nameLength).CopyTo(shortened.AsSpan(33 + nameLength - 4));
                        shortened[0] -= 4; shortened[32] -= 4; row = shortened; files++;
                    }
                    if (at % 2048 + row.Length > 2048) at += 2048 - at % 2048;
                    if (at + row.Length > packed.Length) return null;
                    row.CopyTo(packed, at); at += row.Length;
                }
                for (int sector = 0; sector < packed.Length / 2048; sector++)
                {
                    long lba = node.Extent + sector; var original = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(original);
                    int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(original); if (user < 0) return null;
                    var replacement = (byte[])original.Clone(); packed.AsSpan(sector * 2048, 2048).CopyTo(replacement.AsSpan(user));
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
                    if (original.AsSpan().SequenceEqual(replacement)) continue;
                    var patch = new ImageBytePatch(lba * 2352, original, replacement);
                    if (unsupported.Contains(lba) || !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(
                        inspection, patch, allowed, native.Primary, native.Known)) return null;
                    patches.Add(patch); if (patches.Count > SectorBudget) return null;
                }
            }
        if (files == 0 || patches.Count == 0 || new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) return null;
        var after = ReadNamespace(inspection, native, sources, patches, token);
        if (after is null || after.Versions || !before.Nodes.SequenceEqual(after.Nodes) || !SameLogicalRecords(before, after) ||
            before.Copies.Count != after.Copies.Count || before.Copies.Where((copy, n) =>
                copy.Lba != after.Copies[n].Lba || copy.Big != after.Copies[n].Big ||
                !copy.Pages.SelectMany(p => p).SequenceEqual(after.Copies[n].Pages.SelectMany(p => p))).Any()) return null;
        foreach (var pair in before.Records)
            if (!pair.Value.Select(row => Convert.ToHexString(NormalizeRecord(row, true)!))
                .SequenceEqual(after.Records[pair.Key].Select(row => Convert.ToHexString(NormalizeRecord(row, false)!)))) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".native-versions-candidate";
        progress?.Report($"JOLIET NATIVE VERSIONS: Complete logged primary identifiers omit versions; testing one uniform suffix-removal candidate for {files} validated files, retaining record order, directory extents and path tables.");
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "logged unversioned identifiers", []), patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || actual.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (actual.FileLength != baseline.FileLength || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            var freshNative = ReadNative(inspection, token);
            var freshSources = freshNative is null ? null : await ObserveSources(inspection, freshNative, matches, sourceDirectory, token);
            var freshBefore = freshSources is null ? null : ReadNamespace(inspection, freshNative!, freshSources, [], token);
            if (freshNative is null || freshSources is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                sources.Stamp != freshSources.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET NATIVE VERSIONS MATCHED: Uniform ;1 omission preserves names, record order and allocation; size and every supplied target hash match.");
            return actual with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
