namespace DumpToolbox.Core;

public sealed record DicKnownSystemAreaRecoveryResult(
    string Pattern, int ChangedSectors, HashCalculationResult Hashes);

/// <summary>Tests formatter and logged Toast/HFS candidates without donor disc information.</summary>
public sealed class DicKnownSystemAreaRecoveryService
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token = default)
    {
        var result = new List<(string, IReadOnlyList<ImageBytePatch>)> { ("unchanged", Array.Empty<ImageBytePatch>()) };
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352)) return result;
        var original = new byte[16][];
        using var stream = File.OpenRead(imagePath);
        if (stream.Length < 16L * inspection.SectorSize) return result;
        for (int lba = 0; lba < 16; lba++)
        {
            original[lba] = new byte[inspection.SectorSize];
            stream.ReadExactly(original[lba]);
        }
        result.AddRange(DicLoggedSystemAreaRepetition.Preview(inspection, original, token));
        foreach (string text in SkeletonResurrectionService.KnownRepeatedSystemAreaTexts)
        foreach (bool lineFeed in new[] { false, true })
        for (int first = 0; first < 16; first++)
        {
            token.ThrowIfCancellationRequested();
            var patches = BuildPatches(inspection, original, SkeletonResurrectionService.BuildRepeatedTextSystemArea(text, first, lineFeed));
            if (patches is { Count: > 0 }) result.Add(($"{text}; {(lineFeed ? "LF" : "default terminator")}; sectors {first}-15", patches));
        }
        result.AddRange(DicToastHfsRecovery.Preview(inspection, imagePath, token));
        if (inspection.BaseLba == 0)
        {
            var personalScribe = new byte[16 * 2048];
            "Produced by Meridian Data, Inc. Personal Scribe v1.1 copyright 1993"u8.CopyTo(personalScribe.AsSpan(15 * 2048));
            var patches = BuildPatches(inspection, original, personalScribe);
            if (patches is { Count: > 0 }) result.Add(("Meridian Personal Scribe v1.1 system-area signature", patches));
        }
        result.AddRange(DicMeridianRecovery.Preview(inspection, imagePath, token));
        result.AddRange(DicRockRidgeRecovery.Preview(inspection, imagePath, token));
        result.AddRange(DicAplixEmptyTreeRecovery.Preview(inspection, imagePath, token));
        result.AddRange(DicNeroChunkTailRecovery.Preview(inspection, imagePath, token));
        return result;
    }
    public async Task<DicKnownSystemAreaRecoveryResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection, string rebuiltImagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.SectorSize is not (2048 or 2352) ||
            new FileInfo(rebuiltImagePath).Length != checked(inspection.SectorCount * inspection.SectorSize) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint expectedCrc) ||
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)))
            return null;

        if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
            baselineHashes = await new HashCalculationService().CalculateAsync(rebuiltImagePath,
                new HashCalculationOptions(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        uint baselineCrc = Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16);
        if (baselineCrc == expectedCrc) return null;
        var screen = new ImageCrc32Patches(new FileInfo(rebuiltImagePath).Length, baselineCrc);
        string candidatePath = rebuiltImagePath + "." + Guid.NewGuid().ToString("N") + ".system-area-candidate";
        try
        {
            foreach (var preview in Preview(inspection, rebuiltImagePath, cancellationToken))
                {
                    var patches = preview.Patches;
                    if (patches.Count == 0 || screen.Calculate(patches) != expectedCrc) continue;
                    progress?.Report("SYSTEM AREA/HFS: A recovery candidate matches CRC32; verifying every original whole-image hash.");
                    var update = new DicJolietNameUpdateResult(true, 0, 0, 0, "formatter system area", []);
                    await new DicLogImportService().MaterializeJolietPreviewAsync(rebuiltImagePath, candidatePath,
                        new(update, patches), cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidatePath,
                        new HashCalculationOptions(Crc32: true, Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                            Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken: cancellationToken);
                    if (!Matches("CRC32", inspection.ExpectedImageCrc32) ||
                        !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(candidatePath, rebuiltImagePath, true);
                    string pattern = preview.Pattern;
                    progress?.Report($"SYSTEM AREA: Recovered {pattern}. Every original whole-image hash matches.");
                    return new(pattern, patches.Count, hashes);

                    bool Matches(string algorithm, string? expected) => string.IsNullOrWhiteSpace(expected) ||
                        hashes.Hashes.TryGetValue(algorithm, out string? actual) && actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
                }
            return null;
        }
        finally { if (File.Exists(candidatePath)) File.Delete(candidatePath); }
    }

    internal static List<ImageBytePatch>? BuildPatches(SkeletonInspectionResult inspection,
        IReadOnlyList<byte[]> original, byte[] payload)
    {
        var patches = new List<ImageBytePatch>();
        for (int lba = 0; lba < 16; lba++)
        {
            long physicalLba = inspection.BaseLba + lba;
            byte[] sector = original[lba];
            int offset = inspection.SectorSize == 2048 ? 0 : sector[15] == 1 ? 16 :
                sector[15] == 2 && (sector[18] & 0x20) == 0 ? 24 : -1;
            if (offset < 0) return null;
            var nextPayload = payload.AsSpan(lba * 2048, 2048);
            if (sector.AsSpan(offset, 2048).SequenceEqual(nextPayload)) continue;
            // Only zero-assumed, unoccupied sectors may be changed. Logs and
            // existing bytes remain authoritative even if a template fits.
            if (inspection.DicExactRawSectorOverrides?.ContainsKey(physicalLba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(physicalLba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(physicalLba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(physicalLba) == true ||
                sector.AsSpan(offset, 2048).ContainsAnyExcept((byte)0) ||
                inspection.Entries.Any(entry => entry.DataLength > 0 && (entry.Extents is { Count: > 0 }
                    ? entry.Extents.Any(extent => physicalLba >= extent.ExtentLba && physicalLba < extent.ExtentLba + (extent.DataLength + 2047) / 2048)
                    : physicalLba >= entry.ExtentLba && physicalLba < entry.ExtentLba + (entry.DataLength + 2047) / 2048))) return null;
            byte[] replacement = (byte[])sector.Clone();
            nextPayload.CopyTo(replacement.AsSpan(offset, 2048));
            if (inspection.SectorSize == 2352)
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement,
                    inspection.DicMode2Form1QFaultLbas?.Contains(physicalLba) == true);
            patches.Add(new((long)lba * inspection.SectorSize, sector, replacement));
        }
        return patches;
    }
}
