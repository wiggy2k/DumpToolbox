using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Hash-verified CeQuadrat closing blocks immediately after allocated extents.
/// A declared volume can include unused space beyond the formatter's closing block.</summary>
public sealed class DicCeQuadratAllocationFooterRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested(); string? trial = null;
        bool Valid(string? value, int length) => string.IsNullOrWhiteSpace(value) || Regex.IsMatch(value, "^[0-9A-Fa-f]{" + length + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount is < 32 or > 450000 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(x => x.BlocksResurrection) == true ||
            !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? text) || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var known = DicLogImportService.ReadFillEvidence(active, token); string nativeStamp = Stamp(known);
            var errorCaptures = (active.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .SelectMany(p => DicRawErrorRecoveryService.ReadCaptures(p, token).Keys).ToHashSet();
            var metadata = DicLogImportService.ReadFilesystemProtection(active, token);
            long end = metadata.Count == 0 ? 0 : metadata.Max() + 1; bool anyFile = false;
            foreach (var entry in active.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0))
            {
                if (entry.Extents is { Count: > 0 }) foreach (var extent in entry.Extents) Add(extent.ExtentLba, extent.DataLength, extent.PhysicalSectorCount);
                else Add(entry.ExtentLba, entry.DataLength, entry.PhysicalSectorCount);
            }
            void Add(long lba, long length, long physical)
            {
                if (lba < 0 || length < 0 || physical < 0) throw new InvalidDataException("Invalid native extent");
                long count = Math.Max(physical, checked((length + 2047) / 2048));
                if (count == 0) return;
                long finish = checked(lba + count); if (finish > active.SectorCount) throw new InvalidDataException("Native extent crosses image end");
                end = Math.Max(end, finish); anyFile = true;
            }
            var frames = new Dictionary<long, byte[]>();
            using (var input = File.OpenRead(imagePath))
            {
                byte[] Read(long lba) { var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); return frame; }
                byte[] first = Read(16); int user = CanonicalUser(first, 16); if (user < 0) return null;
                byte[] pvd = first.AsSpan(user, 2048).ToArray(); string preparer = Encoding.ASCII.GetString(pvd, 446, 128);
                uint volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
                if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1 ||
                    volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) || volume > active.SectorCount ||
                    !known.TryGetValue(16, out var capture) || Enumerable.Range(0, 2048).Any(n => !capture.Known[n] || capture.Data[n] != pvd[n]) ||
                    !(preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase)) ||
                    !anyFile || end < 20 || end >= volume) return null;
                for (long lba = end; lba <= end + 1 && lba < volume; lba++) frames[lba] = Read(lba);
            }
            var variants = new List<(string Description, (long Lba, byte[] Payload)[] Sectors)>
                { ("text", [(end, CeQuadratFooterCodec.BuildTextPayload(end))]) };
            if (frames.ContainsKey(end + 1)) foreach (var variant in Enum.GetValues<CeQuadratBinaryFooterVariant>())
                variants.Add(($"text plus {variant} binary", [(end, CeQuadratFooterCodec.BuildTextPayload(end)), (end + 1, CeQuadratFooterCodec.BuildBinaryPayload(end + 1, variant))]));
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            foreach (var variant in variants)
            {
                token.ThrowIfCancellationRequested(); var patches = new List<ImageBytePatch>(); bool safe = true;
                foreach (var cell in variant.Sectors)
                {
                    byte[] before = frames[cell.Lba]; int user = CanonicalUser(before, cell.Lba);
                    if (user < 0 || metadata.Contains(cell.Lba) || errorCaptures.Contains(cell.Lba) || before.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0 ||
                        active.DicExactRawSectorOverrides?.ContainsKey(cell.Lba) == true || active.DicExactMainInfoLbas?.Contains(cell.Lba) == true ||
                        active.DicExactZeroSectorLbas?.Contains(cell.Lba) == true || active.DicFill55ExceptHeaderLbas?.Contains(cell.Lba) == true ||
                        active.DicLoggedFill55ExceptHeaderLbas?.Contains(cell.Lba) == true || active.DicUnresolvedEccEdcMismatchLbas?.Contains(cell.Lba) == true ||
                        active.DicMode2Form1QFaultLbas?.Contains(cell.Lba) == true || active.NoEdcLbas?.Contains(cell.Lba) == true ||
                        active.DicBlockIndicatorLbas.Contains(cell.Lba) || active.DicMode1ReservedOverrides.ContainsKey(cell.Lba) ||
                        known.TryGetValue(cell.Lba, out var capture) && Enumerable.Range(0, 2048).Any(n => capture.Known[n] && capture.Data[n] != cell.Payload[n]))
                    { safe = false; break; }
                    byte[] after = before.ToArray(); cell.Payload.CopyTo(after, user); SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                    patches.Add(new(cell.Lba * 2352, before, after));
                }
                if (!safe) continue;
                progress?.Report($"ALLOCATION FOOTER: Testing CeQuadrat {variant.Description} after allocated extents at LBA {end:N0}, retaining declared volume size and existing padding candidates.");
                token.ThrowIfCancellationRequested();
                if (trial is null) { trial = imagePath + "." + Guid.NewGuid().ToString("N") + ".allocation-footer-trial"; File.Copy(imagePath, trial); }
                var probe = active with { SkeletonPath = trial };
                HashCalculationResult? actual = null;
                if (screen.Calculate(patches) == wanted)
                    actual = await DicPowerIsoRecoveryService.VerifyCandidateAsync(probe, trial, baseline,
                        new(true, 0, 0, 0, "CeQuadrat allocation-end footer", []), patches, token);
                actual ??= await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(probe, trial, baseline, progress, token, patches);
                if (actual is null) continue;
                bool Match(string algorithm, string? value) => string.IsNullOrWhiteSpace(value) || actual.Hashes.TryGetValue(algorithm, out var hash) && hash.Equals(value, StringComparison.OrdinalIgnoreCase);
                if (actual.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) || !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1)) return null;
                if (nativeStamp != Stamp(DicLogImportService.ReadFillEvidence(active, token))) return null;
                var unchanged = await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
                if (unchanged.FileLength != baseline.FileLength || baseline.Hashes.Any(pair => !unchanged.Hashes.TryGetValue(pair.Key, out var value) || !value.Equals(pair.Value, StringComparison.OrdinalIgnoreCase))) return null;
                token.ThrowIfCancellationRequested(); File.Move(trial, imagePath, true); trial = null;
                progress?.Report($"ALLOCATION FOOTER MATCHED: CeQuadrat {variant.Description} at LBA {end:N0}; size and every supplied target hash match.");
                return actual with { FilePath = imagePath };
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or OverflowException)
        { progress?.Report("ALLOCATION FOOTER declined: " + error.Message); return null; }
        finally { if (trial is not null && File.Exists(trial)) File.Delete(trial); }
    }

    private static int CanonicalUser(byte[] frame, long lba)
    {
        int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
        if (user < 0) return -1; var header = new byte[2352]; CdRawSectorCodec.InitializeSector(header, lba, frame[15]);
        if (!header.AsSpan(0, 16).SequenceEqual(frame.AsSpan(0, 16)) || user == 16 && frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            user == 24 && !frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4))) return -1;
        byte[] canonical = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
        return canonical.AsSpan().SequenceEqual(frame) ? user : -1;
    }
    private static string Stamp(IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var pair in known.OrderBy(p => p.Key)) { hash.AppendData(BitConverter.GetBytes(pair.Key)); hash.AppendData(pair.Value.Data); hash.AppendData(pair.Value.Known.Select(x => x ? (byte)1 : (byte)0).ToArray()); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
