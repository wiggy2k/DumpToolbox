using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Bounded record-order depth-first allocation candidates for an exactly packed supplementary window.</summary>
public sealed class DicJolietPackedOrderRecoveryService
{
    internal static IReadOnlyList<(JolietRecordOrdering Records, JolietPathTableOrdering Tables)> CandidatePolicies(
        JolietRecordOrdering records, JolietPathTableOrdering tables, bool anonymous, bool foldedShiftJisEvidence = false)
    {
        var policies = new List<(JolietRecordOrdering, JolietPathTableOrdering)> { (records, tables) };
        if (!anonymous || records is not (JolietRecordOrdering.PreservePrimaryRecordOrder or
            JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier)) return policies;
        policies.Add((records == JolietRecordOrdering.CaseSensitiveUcs2Identifier
            ? JolietRecordOrdering.CaseInsensitiveUcs2Identifier : JolietRecordOrdering.CaseSensitiveUcs2Identifier, tables));
        policies.Add((JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier));
        policies.Add((JolietRecordOrdering.CaseInsensitiveUcs2Identifier, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier));
        // A sorted short alias can move a long-name prefix before its literal
        // sibling. Native record and table sequences remain independent evidence.
        policies.Add((JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.PreservePrimaryDirectoryOrder));
        if (foldedShiftJisEvidence)
            policies.Add((JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder, JolietPathTableOrdering.PreservePrimaryRecordDirectoryOrder));
        return policies.Distinct().ToArray();
    }
    internal static bool HasFoldedShiftJisEvidence(IReadOnlyDictionary<string, SkeletonSourceMatch> matches)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var aliases = new HashSet<string>(StringComparer.Ordinal); var siblings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        try
        {
            foreach (var match in matches.Values)
            {
                if (string.IsNullOrWhiteSpace(match.SourceRelativePath)) return false;
                string[] names = match.SourceRelativePath.Replace('\\', '/').Trim('/').Split('/');
                string[] primary = (match.Entry.IsoOriginalPath ?? match.Entry.Path).Trim('/').Split('/');
                string parent = "";
                for (int n = 0; n < names.Length; n++)
                {
                    string name = names[n];
                    if (!encoding.GetString(encoding.GetBytes(name)).Equals(name, StringComparison.Ordinal) ||
                        !encoding.GetString(encoding.GetBytes(name.ToUpperInvariant())).Equals(name.ToUpperInvariant(), StringComparison.Ordinal)) return false;
                    if (!siblings.TryGetValue(parent, out var group)) siblings[parent] = group = new(StringComparer.Ordinal);
                    group.Add(name); parent += "/" + name;
                    if (primary.Length != names.Length || !primary[n].Any(c => c > 127) || primary[n].Any(c => c > 255)) continue;
                    string decoded;
                    try { decoded = encoding.GetString(Encoding.Latin1.GetBytes(primary[n])); }
                    catch (DecoderFallbackException) { continue; }
                    int tilde = decoded.IndexOf('~'); string prefix = tilde >= 0 ? decoded[..tilde] : System.Text.RegularExpressions.Regex.Replace(decoded, @";\d+$", "");
                    if (prefix.Length >= 2 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) aliases.Add(prefix);
                }
            }
            if (aliases.Count < 2) return false;
            // An actual encoded/Unicode inversion makes this a relevant candidate.
            foreach (var group in siblings.Values)
            {
                var names = group.Order(StringComparer.OrdinalIgnoreCase).ToArray();
                for (int n = 1; n < names.Length; n++)
                    if (Mastering.JolietNameComparers.CaseInsensitiveShiftJisByteOrder.Compare(names[n - 1], names[n]) > 0) return true;
            }
        }
        catch (EncoderFallbackException) { return false; }
        return false;
    }
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        bool forceMatchedJolietNames = false)
    {
        if (!current.Updated || current.RecordOrdering is not { } records || current.PathTableOrdering is not { } tables ||
            inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint expectedCrc) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long root = -1, needed = 0, limit = new FileInfo(imagePath).Length / 2352 + inspection.BaseLba;
        int exactFillDirectories = 0; var versions = new HashSet<bool>();
        using (var stream = File.OpenRead(imagePath))
        {
            byte[]? Read(long lba)
            {
                cancellationToken.ThrowIfCancellationRequested(); long offset = (lba - inspection.BaseLba) * 2352;
                if (offset < 0 || offset + 2352 > stream.Length) return null;
                var frame = new byte[2352]; stream.Position = offset; stream.ReadExactly(frame); return frame;
            }
            static int User(byte[] frame) => frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            var pending = new Queue<(long Lba, uint Length)>();
            for (long lba = 16; lba < 64; lba++)
            {
                var frame = Read(lba); if (frame is null) return null; int u = User(frame);
                if (u >= 0 && frame[u] == 2 && frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8))
                { root = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + 158));
                  foreach (int offset in new[] { 140, 144, 148, 152 }) { uint table = offset < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + offset)) : BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(u + offset)); if (table > root) limit = Math.Min(limit, table); }
                  pending.Enqueue((root, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + 166)))); break; }
            }
            var seen = new HashSet<long>();
            while (pending.TryDequeue(out var directory))
            {
                if (!seen.Add(directory.Lba)) continue;
                if (seen.Count > 100000 || directory.Length is 0 or > 8 * 1024 * 1024) return null; needed += (directory.Length + 2047L) / 2048;
                long lastRecordEnd = 0;
                for (int sector = 0; sector < (directory.Length + 2047L) / 2048; sector++)
                {
                    var frame = Read(directory.Lba + sector); if (frame is null) return null; int u = User(frame); if (u < 0) return null;
                    for (int p = 0; p < 2048 && frame[u + p] != 0;)
                    {
                        int length = frame[u + p], r = u + p;
                        if (length < 34 || p + length > 2048 || frame[r + 32] + 33 > length) return null;
                        int n = frame[r + 32]; bool special = n == 1 && frame[r + 33] <= 1;
                        if (!special)
                        {
                            if ((frame[r + 25] & 2) != 0)
                                pending.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 2)), BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 10))));
                            else
                            {
                                if ((n & 1) != 0) return null;
                                versions.Add(System.Text.Encoding.BigEndianUnicode.GetString(frame, r + 33, n).EndsWith(";1", StringComparison.Ordinal));
                            }
                        }
                        p += length; lastRecordEnd = sector * 2048L + p;
                    }
                }
                if (lastRecordEnd > 0 && lastRecordEnd % 2048 == 0) exactFillDirectories++;
            }
        }
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && e.ExtentLba >= root)) limit = Math.Min(limit, entry.ExtentLba);
        // Primary directories may have been written after the complete Joliet
        // tree. Their captured allocation also bounds the packed window.
        var nativePrimary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, cancellationToken);
        foreach (long lba in nativePrimary.Where(lba => lba > root))
            limit = Math.Min(limit, lba);
        long gap = limit - root - needed;
        bool appendBlankSector = gap > 0 && gap == exactFillDirectories && exactFillDirectories <= 64;
        if (root < 0 || needed <= 0 || gap != 0 && !appendBlankSector || versions.Count != 1 ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength) return null;
        var profile = JolietNamingRuleService.ResolveForInspection(inspection, out var identity, out _);
        // A publisher name or an opaque preparer token does not identify a formatter.
        // Explicit profiles remain authoritative for this bounded, hash-gated window.
        bool anonymous = profile is null;
        var importer = new DicLogImportService();
        var uniformXa = new DicUniformJolietXaRecoveryService();
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        var screen = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        var seenCandidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in CandidatePolicies(records, tables, anonymous, anonymous && HasFoldedShiftJisEvidence(matches)))
        foreach (var allocation in anonymous
            ? new[] { JolietDirectoryAllocation.ContiguousDepthFirst, JolietDirectoryAllocation.ContiguousPathTable }
            : new[] { JolietDirectoryAllocation.ContiguousDepthFirst })
        foreach (bool useLoggedParentLength in new[] { false, true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool encodedPlacement = policy.Records == JolietRecordOrdering.CaseInsensitiveShiftJisByteOrder;
            if (encodedPlacement && allocation != JolietDirectoryAllocation.ContiguousPathTable) continue;
            var variation = new JolietNamingVariation(policy.Records, policy.Tables, versions.Single(), JolietNameShortening.Preserve, false,
                DirectoryAllocation: allocation, AllocateDirectoriesInRecordOrder: true, AppendBlankSectorAfterExactFill: appendBlankSector,
                AllocateContiguousDirectoriesInRecordOrder: encodedPlacement, UseLoggedRootParentLength: useLoggedParentLength);
            var preview = await importer.PreviewMatchedJolietVariationAsync(active, matches, sourceDirectory, forceMatchedJolietNames, variation, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count == 0) continue;
            if (preview.Patches.Any(p => ProtectedMetadataCandidate(p))) continue;
            if (!seenCandidates.Add(DicCombinedMetadata.CandidateFingerprint(preview.Patches))) continue;
            progress?.Report($"JOLIET PACKED: exact {limit - root}-sector supplementary window; allocation={allocation}, records={policy.Records}, path-table policy={policy.Tables}, blank sector after exact fill={appendBlankSector}.");
            if (screen.Calculate(preview.Patches) != expectedCrc)
            {
                var combined = await uniformXa.TryRecoverAsync(inspection, imagePath, baseline, progress,
                    cancellationToken, preview.Patches, screen);
                if (combined is not null) return combined;
                continue;
            }
            string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".packed-record-order";
            try
            {
                await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
                if (new FileInfo(candidate).Length != new FileInfo(imagePath).Length) continue;
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Match(string algorithm, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[algorithm].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                File.Move(candidate, imagePath, true);
                progress?.Report($"JOLIET PACKED: {allocation} allocation matches every supplied target hash; path-table ordering remains independent.");
                return hashes;
            }
            finally { if (File.Exists(candidate)) File.Delete(candidate); }
        }
        return null;

        bool ProtectedMetadataCandidate(ImageBytePatch patch)
        {
            if (patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352) return true;
            long lba = inspection.BaseLba + patch.Offset / 2352;
            if (nativePrimary.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true) return true;
            int u = patch.Original[15] == 1 && patch.Replacement[15] == 1 ? 16 :
                patch.Original[15] == 2 && patch.Replacement[15] == 2 && (patch.Original[18] & 32) == 0 && (patch.Replacement[18] & 32) == 0 ? 24 : -1;
            if (u < 0) return true;
            if (!patch.Original.AsSpan(0, u).SequenceEqual(patch.Replacement.AsSpan(0, u))) return true;
            if (known.TryGetValue(lba, out var capture))
                for (int n = 0; n < 2048; n++) if (capture.Known[n] && patch.Replacement[u + n] != capture.Data[n]) return true;
            return inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
                (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048) :
                    lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048));
        }
    }
}
