using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Globalization;
using System.Security.Cryptography;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One source/log-derived CP932-order/depth-first candidate; never a writer default.</summary>
public sealed partial class DicJolietPadusOrderingRecoveryService
{
    private const int SectorBudget = 4096;

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.PathTableOrdering is not { } tables || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageMd5 ?? "", "^[0-9A-Fa-f]{32}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageSha1 ?? "", "^[0-9A-Fa-f]{40}$") ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        string? candidatePath = null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            if (JolietNamingRuleService.ResolveForInspection(active, out _, out _) is not null) return null;
            var native = ReadNative(active, cancellationToken); if (native is null || !HasLoggedPadusEvidence(active, native)) return null;
            var sources = await ObserveSources(active, native, matches, sourceDirectory, cancellationToken); if (sources is null) return null;
            var before = ReadNamespace(active, native, sources, [], cancellationToken); if (before is null) return null;
            var allowed = AllowedCells(active, native, before); if (allowed is null || !before.Versions || !HasSourceOrderingEvidence(sources)) return null;
            var importer = new DicLogImportService();
            var control = await importer.PreviewMatchedJolietNamesAsync(active, matches, sourceDirectory, false, cancellationToken);
            if (!control.Update.Updated || control.Patches.Count != 0 || control.Update.PathTableOrdering != tables) return null;
            // Keep the current path-table and version policy when emitting CP932 directory names.
            var variation = new JolietNamingVariation(JolietRecordOrdering.ShiftJisByteOrder, tables, true,
                JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: false,
                DirectoryAllocation: JolietDirectoryAllocation.ContiguousDepthFirst, AllocateDirectoriesInRecordOrder: true);
            var preview = await importer.PreviewMatchedJolietVariationAsync(active, matches, sourceDirectory, false, variation, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > SectorBudget ||
                preview.Patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                    !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
            var after = ReadNamespace(active, native, sources, preview.Patches, cancellationToken);
            if (after is null || !after.Versions || !SameLogicalRecords(before, after) ||
                !HasExpectedCp932OrderAndDepthFirst(after) || !SameTablesExceptExtents(before, after)) return null;
            progress?.Report("JOLIET PADUS DFS: Logged PFC version, complete lossless CP932 source names and a real UCS2/CP932 sibling inversion support one packed depth-first metadata candidate.");
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != wanted) return null;
            candidatePath = imagePath + "." + Guid.NewGuid().ToString("N") + ".padus-order-candidate";
            await importer.MaterializeJolietPreviewAsync(imagePath, candidatePath, preview, cancellationToken: cancellationToken);
            var actual = await new HashCalculationService().CalculateAsync(candidatePath, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) ||
                actual.Hashes.TryGetValue(key, out var value) && value.Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (actual.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) ||
                !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1)) return null;
            var freshNative = ReadNative(active, cancellationToken);
            var freshSources = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sourceDirectory, cancellationToken);
            var freshBefore = freshSources is null ? null : ReadNamespace(active, freshNative!, freshSources, [], cancellationToken);
            if (freshNative is null || freshSources is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                sources.Stamp != freshSources.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore) ||
                !HasLoggedPadusEvidence(active, freshNative) || !HasSourceOrderingEvidence(freshSources)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidatePath, imagePath, true);
            progress?.Report("JOLIET PADUS DFS: Only directory record order and eight extent bytes changed; current file versions, path-table order and logical records are preserved, and actual size/CRC32/MD5/SHA1 match.");
            return actual with { FilePath = imagePath };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET PADUS DFS: Candidate declined: " + error.Message); return null; }
        finally { if (candidatePath is not null && File.Exists(candidatePath)) File.Delete(candidatePath); }
    }

    private static IEnumerable<long> UnsupportedRawRecipes(SkeletonInspectionResult i) =>
        (i.DicExactZeroSectorLbas ?? new HashSet<long>()).Concat(i.DicFill55ExceptHeaderLbas ?? new HashSet<long>())
        .Concat(i.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(i.DicUnresolvedEccEdcMismatchLbas ?? new HashSet<long>())
        .Concat(i.DicMode2Form1QFaultLbas ?? new HashSet<long>()).Concat(i.NoEdcLbas ?? new HashSet<long>())
        .Concat(i.DicBlockIndicatorLbas).Concat(i.DicMode1ReservedOverrides.Keys);

    private static string NativeStamp(NativeEvidence n)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); hash.AppendData(n.Pvd); hash.AppendData(n.Svd);
        foreach (var pair in n.Known.OrderBy(p => p.Key))
        { hash.AppendData(BitConverter.GetBytes(pair.Key)); hash.AppendData(pair.Value.Data); hash.AppendData(pair.Value.Known.Select(v => v ? (byte)1 : (byte)0).ToArray()); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
