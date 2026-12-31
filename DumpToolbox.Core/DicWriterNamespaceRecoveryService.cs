using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One native-writer-selected namespace policy, optionally composed with the existing root identifier convention.</summary>
public sealed class DicWriterNamespaceRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryWriterNamespaceAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);

    internal static (string Name, JolietNamingVariation Variation, bool RootToggle)? SelectPolicy(IsoMasteringIdentity identity)
    {
        if (identity.DataPreparerId.Trim().Equals("CD Wizard (c) VoB 1997", StringComparison.OrdinalIgnoreCase))
            return ("VOB CD Wizard 1997 lowercase-folded source-paired namespace",
                new(JolietRecordOrdering.LowercaseFoldedUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                    false, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.PairedSourceAncestry), false);
        if (identity.DataPreparerId.Trim().StartsWith("MagicISO v5.00 COPYRIGHT (C) ", StringComparison.OrdinalIgnoreCase))
            return ("MagicISO 5.00 captured primary record order",
                new(JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                    false, JolietNameShortening.Preserve, false), true);
        if (identity.DataPreparerId.Trim().Equals("WinISO software", StringComparison.OrdinalIgnoreCase))
            return ("WinISO native single-table contiguous namespace",
                new(JolietRecordOrdering.CaseInsensitiveUcs2Identifier, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier,
                    false, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousPathTable), false);
        return null;
    }
}

internal sealed partial class DicJolietNativeNamespace
{
    internal async Task<HashCalculationResult?> TryWriterNamespaceAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var text) || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            !JolietNamingRuleService.Load().Enabled) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            JolietNamingRuleService.ResolveForInspection(active, out var identity, out _);
            var selected = DicWriterNamespaceRecoveryService.SelectPolicy(identity); if (selected is not { } policy) return null;
            var known = DicLogImportService.ReadFillEvidence(active, token);
            bool captured = known.Any(p => p.Key >= 16 && p.Key < 80 && p.Value.Data[0] == 1 &&
                p.Value.Data.AsSpan(1, 5).SequenceEqual("CD001"u8) && Enumerable.Range(446, 256).All(n => p.Value.Known[n]) &&
                Encoding.ASCII.GetString(p.Value.Data, 446, 128).Trim(' ', '\0') == identity.DataPreparerId &&
                Encoding.ASCII.GetString(p.Value.Data, 574, 128).Trim(' ', '\0') == identity.ApplicationId);
            if (!captured) { progress?.Report("DIC WRITER NAMESPACE declined: complete captured formatter identity unavailable."); return null; }
            bool winIso = identity.DataPreparerId.Trim().Equals("WinISO software", StringComparison.OrdinalIgnoreCase);
            if (winIso && !known.Values.Any(p => p.Known.All(b => b) && p.Data[0] == 1 &&
                known.Values.Any(s => s.Known.All(b => b) && s.Data[0] == 2 &&
                    DicLogImportService.HasWinIsoRewriteFingerprint(identity, p.Data, s.Data))))
            { progress?.Report("DIC WRITER NAMESPACE declined: complete native WinISO geometry fingerprint unavailable."); return null; }
            bool repairAncestry = policy.RootToggle || winIso;
            var before = ReadFoldView(active, [], token, allowSingleTable: winIso);
            if (before is null || before.Versions) { progress?.Report("DIC WRITER NAMESPACE declined: complete unversioned supplementary view unavailable."); return null; }
            var sourceStamp = FoldSourceStamp(active, matches, sources, before, token);
            if (sourceStamp is null && !repairAncestry) return null;
            // MagicISO's physical directory cells can be assigned to the wrong
            // visible ancestors by the initial layout. Validate the repaired
            // namespace against ordinary sources, while retaining every file
            // record and allocated cell. Keep the earlier policy as a fallback.
            var plans = new List<(string Name, JolietNamingVariation Variation)>();
            if (policy.RootToggle) plans.Add(("MagicISO 5.00 source-paired namespace with folded path tables",
                policy.Variation with { DirectoryAllocation = JolietDirectoryAllocation.PairedSourceAncestry,
                    PathTableOrdering = JolietPathTableOrdering.CaseInsensitiveUcs2Identifier }));
            plans.Add((policy.Name, policy.Variation));
            var choices = new List<(string Name, DicJolietNameUpdateResult Update, IReadOnlyList<ImageBytePatch> Patches)>();
            foreach (var plan in plans)
            {
                var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, matches, sources, false, plan.Variation, token);
                if (!preview.Update.Updated || preview.Patches.Count > SectorBudget)
                { progress?.Report("DIC WRITER NAMESPACE declined: bounded source layout preview unavailable."); continue; }
                choices.Add((plan.Name, preview.Update, preview.Patches));
                if (policy.RootToggle && ToggleWriterRootIdentifier(active, preview.Patches, token) is { } composed)
                    choices.Add((plan.Name, preview.Update, composed));
            }
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, token);
            var faults = UnsupportedRawRecipes(active); var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var choice in choices)
            {
                var patches = choice.Patches;
                token.ThrowIfCancellationRequested(); if (patches.Count is 0 or > SectorBudget) continue;
                uint crc = new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches);
                if (!seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                if (crc != wanted) { progress?.Report($"DIC WRITER NAMESPACE CRC: {choice.Name} CRC32 {crc:x8} differs from target."); continue; }
                var after = ReadFoldView(active, patches, token, allowSingleTable: winIso);
                if (after is null || after.Versions != before.Versions || !winIso && !after.Cells.SetEquals(before.Cells) ||
                    after.Directories.Count != before.Directories.Count && !(winIso && before.Directories.IsSubsetOf(after.Directories) &&
                        after.Directories.Except(before.Directories).All(d => !after.Files.Keys.Any(f => f.StartsWith(d + "/", StringComparison.Ordinal)))) ||
                    after.Files.Count != before.Files.Count ||
                    !before.Files.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal)
                        .SequenceEqual(after.Files.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal)) ||
                    !repairAncestry && (!after.Directories.SetEquals(before.Directories) ||
                        before.Files.Any(p => !after.Files.TryGetValue(p.Key, out var row) || !row.AsSpan().SequenceEqual(p.Value))) ||
                    patches.Any(p => faults.Contains(p.Offset / 2352) || !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p,
                        winIso ? before.Cells.Union(after.Cells).ToHashSet() : before.Cells, primary, known)))
                {
                    progress?.Report($"DIC WRITER NAMESPACE declined: supplementary view {(after is null ? "unavailable" : "available")}; " +
                        $"directories {before.Directories.Count}/{after?.Directories.Count}, files {before.Files.Count}/{after?.Files.Count}; " +
                        $"unchanged file records {after is not null && before.Files.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal).SequenceEqual(after.Files.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal))}; " +
                        "capture, allocation and raw-recipe guards remain required."); continue;
                }
                var sourceView = repairAncestry ? after : before;
                var verifiedSourceStamp = FoldSourceStamp(active, matches, sources, sourceView, token);
                if (verifiedSourceStamp is null) { progress?.Report("DIC WRITER NAMESPACE declined: ordinary source namespace does not close."); continue; }
                var contents = FoldSourceContents(active, matches, token);
                if (contents is null) { progress?.Report("DIC WRITER NAMESPACE declined: ordinary source bytes disagree with native file assignments."); return null; }
                progress?.Report("DIC WRITER NAMESPACE: Testing " + choice.Name + "; native captures and ordinary source ownership are retained.");
                candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".writer-namespace-candidate";
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(choice.Update, patches), cancellationToken: token);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
                bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
                if (hashes.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) ||
                    !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1)) { File.Delete(candidate); candidate = null; continue; }
                var fresh = ReadFoldView(active, [], token, allowSingleTable: winIso);
                if (fresh is null || FoldViewStamp(fresh) != FoldViewStamp(before) || verifiedSourceStamp != FoldSourceStamp(active, matches, sources, sourceView, token) ||
                    contents != FoldSourceContents(active, matches, token) || NativeWriterEvidenceStamp(known) != NativeWriterEvidenceStamp(DicLogImportService.ReadFillEvidence(active, token))) return null;
                using (var input = File.OpenRead(imagePath)) foreach (var patch in patches)
                { var original = new byte[2352]; input.Position = patch.Offset; input.ReadExactly(original); if (!original.AsSpan().SequenceEqual(patch.Original)) return null; }
                token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true); candidate = null;
                progress?.Report("DIC WRITER NAMESPACE MATCHED: " + choice.Name + "; size and every supplied target hash match.");
                return hashes with { FilePath = imagePath };
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("DIC WRITER NAMESPACE declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static string NativeWriterEvidenceStamp(IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in known.OrderBy(p => p.Key)) { hash.AppendData(BitConverter.GetBytes(p.Key)); hash.AppendData(p.Value.Data); hash.AppendData(p.Value.Known.Select(b => b ? (byte)1 : (byte)0).ToArray()); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IReadOnlyList<ImageBytePatch>? ToggleWriterRootIdentifier(SkeletonInspectionResult inspection, IReadOnlyList<ImageBytePatch> context, CancellationToken token)
    {
        var patches = context.ToDictionary(p => p.Offset); using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? Read(long lba)
        { if (lba < 0 || lba >= inspection.SectorCount) return null; if (patches.TryGetValue(lba * 2352, out var patch)) return patch.Replacement; var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
        byte[]? descriptor = null;
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++) { var b = Read(lba); if (b is null) return null; int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(b); if (u >= 0 && b[u] == 2 && b.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) { descriptor = b.AsSpan(u, 2048).ToArray(); break; } }
        if (descriptor is null || !Both(descriptor, 158)) return null;
        uint root = Le(descriptor, 158); byte? initial = null; int copies = 0; var visited = new HashSet<long>();
        foreach ((int at, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            token.ThrowIfCancellationRequested(); uint lba = big ? BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(at)) : Le(descriptor, at); if (lba == 0 || !visited.Add(lba)) continue;
            var frame = Read(lba); if (frame is null) return null; int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame); if (u < 0) return null;
            byte length = frame[u]; uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(u + 2)) : Le(frame, u + 2);
            ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(u + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(u + 6));
            if (length is not (1 or 2) || frame[u + 1] != 0 || frame[u + 8] != 0 || frame[u + 9] != 0 || extent != root || parent != 1 || initial is byte previous && previous != length) return null;
            initial = length; var replacement = (byte[])frame.Clone(); replacement[u] = length == 1 ? (byte)2 : (byte)1; SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
            long offset = lba * 2352; patches[offset] = new(offset, patches.TryGetValue(offset, out var prior) ? prior.Original : frame, replacement); copies++;
        }
        return copies >= 2 ? patches.Values.OrderBy(p => p.Offset).ToArray() : null;
    }
}
