using System.Text;

namespace DumpToolbox.Core;

public enum DicCeQuadratFooterLayout
{
    ExactDonorEndOfVolumeSectors,
    TextAtFinalVolumeSector,
    TextAtPenultimateWithBasicBinaryFinal,
    TextAtPenultimateWithExtendedBinaryFinal,
    TextAtPenultimateWithExtendedD454BinaryFinal,
    TextAtPenultimateWithExtended3C38BinaryFinal
}

public sealed record DicCeQuadratFooterAttempt(
    DicCeQuadratFooterLayout Layout,
    string Description,
    HashCalculationResult Hashes,
    bool MatchesTarget);

public sealed record DicCeQuadratFooterRecoveryResult(
    bool Eligible,
    bool Matched,
    DicCeQuadratFooterLayout? MatchedLayout,
    IReadOnlyList<DicCeQuadratFooterAttempt> Attempts,
    IReadOnlyList<string> Warnings);

public sealed record DicCeQuadratFooterPreview(DicCeQuadratFooterLayout? Layout, string Description, IReadOnlyList<ImageBytePatch> Patches);
public sealed record DicCeQuadratFooterPreviews(bool Eligible, IReadOnlyList<DicCeQuadratFooterPreview> Candidates, IReadOnlyList<string> Warnings);
public sealed partial class DicDonorImageService
{
    public async Task<DicCeQuadratFooterRecoveryResult> TryRecoverCeQuadratFooterAsync(
        SkeletonInspectionResult inspection, string rebuiltImagePath, string? donorImagePath = null,
        IProgress<DicDonorProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var previews = await PreviewCeQuadratFooterLayoutsAsync(inspection, rebuiltImagePath, donorImagePath, cancellationToken);
        var attempts = new List<DicCeQuadratFooterAttempt>();
        string candidatePath = rebuiltImagePath + $".{Guid.NewGuid():N}.cequadrat-footer-candidate";
        try
        {
            foreach (var preview in previews.Candidates.Where(p => p.Layout is not null))
            {
                var update = new DicJolietNameUpdateResult(true, 0, 0, 0, "footer candidate", Array.Empty<string>());
                await new DicLogImportService().MaterializeJolietPreviewAsync(rebuiltImagePath, candidatePath,
                    new(update, preview.Patches), progress, cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidatePath,
                    new HashCalculationOptions(Crc32: !string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32),
                        Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5), Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)),
                    cancellationToken: cancellationToken);
                bool match = hashes.FileLength == checked(inspection.SectorCount * inspection.SectorSize) &&
                    DicTargetVerification.MatchesHashes(inspection, hashes);
                attempts.Add(new(preview.Layout!.Value, preview.Description, hashes, match));
                if (!match) continue;
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(candidatePath, rebuiltImagePath, true);
                return new(true, true, preview.Layout, attempts, previews.Warnings);
            }
            return new(previews.Eligible, false, null, attempts, previews.Warnings);
        }
        finally { TryDeleteCandidate(candidatePath); }
    }

    public async Task<DicCeQuadratFooterPreviews> PreviewCeQuadratFooterLayoutsAsync(
        SkeletonInspectionResult inspection, string rebuiltImagePath, string? donorImagePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        string rebuiltPath = Path.GetFullPath(rebuiltImagePath);
        if (!File.Exists(rebuiltPath))
            throw new FileNotFoundException("The rebuilt image was not found.", rebuiltPath);

        var warnings = new List<string>();
        var previews = new List<DicCeQuadratFooterPreview> { new(null, "keep existing footer / no footer", Array.Empty<ImageBytePatch>()) };
        if (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) &&
            string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1))
        {
            warnings.Add("CeQuadrat footer variants were not tested because no target MD5 or SHA1 is available to verify a unique byte-exact result.");
            return new DicCeQuadratFooterPreviews(false, previews, warnings);
        }

        int sectorSize;
        long penultimateLba;
        long finalLba;
        byte[] rebuiltPvd;
        byte[] originalPenultimate;
        byte[] originalFinal;
        string? penultimateConflict;
        string? finalConflict;
        await using (DonorImageReader image = await DonorImageReader.OpenAsync(rebuiltPath, cancellationToken).ConfigureAwait(false))
        {
            DonorFilesystem filesystem = await ParseFilesystemAsync(image, cancellationToken).ConfigureAwait(false);
            // The formatter footer belongs to the volume, independently of
            // whether the writer also emitted a supplementary Joliet tree.
            if (filesystem.Pvd is null || !IsCeQuadratOrWinOnCd(filesystem.Pvd))
                return new DicCeQuadratFooterPreviews(false, previews, warnings);
            rebuiltPvd = filesystem.Pvd;

            uint volumeSectors = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(filesystem.Pvd.AsSpan(80, 4));
            if (volumeSectors < 2 || volumeSectors > image.SectorCount)
            {
                warnings.Add("CeQuadrat footer variants were not tested because the PVD volume size does not identify two valid end-of-volume sectors.");
                return new DicCeQuadratFooterPreviews(false, previews, warnings);
            }

            penultimateLba = volumeSectors - 2L;
            finalLba = volumeSectors - 1L;
            sectorSize = image.SectorSize;
            originalPenultimate = await image.ReadForm1SectorAsync(penultimateLba, cancellationToken).ConfigureAwait(false);
            originalFinal = await image.ReadForm1SectorAsync(finalLba, cancellationToken).ConfigureAwait(false);
            penultimateConflict = GetCeQuadratSectorConflict(inspection, filesystem, penultimateLba, originalPenultimate);
            finalConflict = GetCeQuadratSectorConflict(inspection, filesystem, finalLba, originalFinal);
        }


        var candidates = new List<(DicCeQuadratFooterLayout Layout, string Description, byte[] Penultimate, byte[] Final)>();
        bool AddCandidate(DicCeQuadratFooterLayout layout, string description, byte[] penultimate, byte[] final)
        {
            if (!penultimate.AsSpan().SequenceEqual(originalPenultimate) && penultimateConflict is not null)
            {
                warnings.Add($"Skipped CeQuadrat candidate '{description}': VSS-2 LBA {penultimateLba:N0} {penultimateConflict}.");
                return false;
            }
            if (!final.AsSpan().SequenceEqual(originalFinal) && finalConflict is not null)
            {
                warnings.Add($"Skipped CeQuadrat candidate '{description}': VSS-1 LBA {finalLba:N0} {finalConflict}.");
                return false;
            }
            if (penultimate.AsSpan().SequenceEqual(originalPenultimate) && final.AsSpan().SequenceEqual(originalFinal))
                return false;
            candidates.Add((layout, description, penultimate, final));
            return true;
        }

        DicCeQuadratFooterLayout? donorObservedLayout = null;
        if (!string.IsNullOrWhiteSpace(donorImagePath) && File.Exists(donorImagePath))
        {
            try
            {
                await using DonorImageReader donor = await DonorImageReader.OpenAsync(donorImagePath, cancellationToken).ConfigureAwait(false);
                DonorFilesystem donorFilesystem = await ParseFilesystemAsync(donor, cancellationToken).ConfigureAwait(false);
                uint donorVolumeSectors = donorFilesystem.Pvd is null
                    ? 0
                    : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(donorFilesystem.Pvd.AsSpan(80, 4));
                bool donorFooterReadable = donorFilesystem.Pvd is not null &&
                                           IsCeQuadratOrWinOnCd(donorFilesystem.Pvd) &&
                                           donorVolumeSectors >= 2 &&
                                           donorVolumeSectors <= donor.SectorCount;
                if (donorFooterReadable)
                {
                    long donorPenultimateLba = donorVolumeSectors - 2L;
                    long donorFinalLba = donorVolumeSectors - 1L;
                    byte[] donorPenultimate = await donor.ReadForm1SectorAsync(donorPenultimateLba, cancellationToken).ConfigureAwait(false);
                    byte[] donorFinal = await donor.ReadForm1SectorAsync(donorFinalLba, cancellationToken).ConfigureAwait(false);
                    bool sameFilesystemIdentity = donorVolumeSectors == finalLba + 1 &&
                                                  donorFilesystem.Pvd!.AsSpan().SequenceEqual(rebuiltPvd);
                    bool exactDonorAdded = false;
                    if (sameFilesystemIdentity &&
                        (donorPenultimate.Any(value => value != 0) || donorFinal.Any(value => value != 0)))
                    {
                        exactDonorAdded = AddCandidate(
                            DicCeQuadratFooterLayout.ExactDonorEndOfVolumeSectors,
                            "exact end-of-volume payload sectors from donor",
                            donorPenultimate,
                            donorFinal);
                    }

                    donorObservedLayout = IdentifyCeQuadratFooterLayout(
                        donorPenultimate,
                        donorFinal,
                        donorPenultimateLba,
                        donorFinalLba);
                    if (donorObservedLayout is not null && !exactDonorAdded)
                    {
                        (byte[] targetPenultimate, byte[] targetFinal) = BuildCeQuadratFooterLayout(
                            donorObservedLayout.Value,
                            penultimateLba,
                            finalLba);
                        if (donorObservedLayout == DicCeQuadratFooterLayout.TextAtFinalVolumeSector)
                            targetPenultimate = originalPenultimate;
                        AddCandidate(
                            donorObservedLayout.Value,
                            $"donor-observed {DescribeCeQuadratFooterLayout(donorObservedLayout.Value)}, regenerated for target LBAs",
                            targetPenultimate,
                            targetFinal);
                    }
                }
                else
                {
                    warnings.Add("The selected donor was checked for CeQuadrat footer sectors, but it does not contain a readable CeQuadrat/WinOnCD volume footer location.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"The selected donor could not be checked for CeQuadrat footer sectors: {ex.Message}");
            }
        }

        DicCeQuadratFooterLayout[] deterministicLayouts =
        {
            DicCeQuadratFooterLayout.TextAtFinalVolumeSector,
            DicCeQuadratFooterLayout.TextAtPenultimateWithBasicBinaryFinal,
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedBinaryFinal,
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal,
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal
        };
        foreach (DicCeQuadratFooterLayout layout in deterministicLayouts)
        {
            if (layout == donorObservedLayout)
                continue;
            (byte[] penultimate, byte[] final) = BuildCeQuadratFooterLayout(layout, penultimateLba, finalLba);
            if (layout == DicCeQuadratFooterLayout.TextAtFinalVolumeSector)
                penultimate = originalPenultimate;
            AddCandidate(layout, DescribeCeQuadratFooterLayout(layout), penultimate, final);
        }
        if (candidates.Count == 0)
            return new DicCeQuadratFooterPreviews(false, previews, warnings);
        using var stream = File.OpenRead(rebuiltPath);
        foreach (var candidate in candidates)
        {
            var patches = new List<ImageBytePatch>();
            foreach (var pair in new[] { (Lba: penultimateLba, Payload: candidate.Penultimate), (Lba: finalLba, Payload: candidate.Final) })
            {
                cancellationToken.ThrowIfCancellationRequested();
                long offset = checked(pair.Lba * sectorSize);
                stream.Position = offset;
                byte[] original = new byte[sectorSize]; stream.ReadExactly(original);
                byte[] replacement = (byte[])original.Clone();
                int payloadOffset = sectorSize == CookedSectorSize ? 0 : (replacement[15] & 3) == 1 ? 16 :
                    (replacement[15] & 3) == 2 && (replacement[18] & 0x20) == 0 ? 24 :
                    throw new InvalidOperationException("CeQuadrat footer is not a Form-1 sector.");
                pair.Payload.CopyTo(replacement, payloadOffset);
                if (sectorSize == RawSectorSize)
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(pair.Lba) == true);
                if (!original.AsSpan().SequenceEqual(replacement)) patches.Add(new(offset, original, replacement));
            }
            previews.Add(new(candidate.Layout, candidate.Description, patches));
        }
        return new(candidates.Count > 0, previews, warnings);
    }
    internal static (byte[] Penultimate, byte[] Final) BuildCeQuadratFooterLayout(
        DicCeQuadratFooterLayout layout,
        long penultimateLba,
        long finalLba)
        => layout switch
        {
            DicCeQuadratFooterLayout.ExactDonorEndOfVolumeSectors =>
                throw new ArgumentException("Exact donor sectors must be supplied by the donor image.", nameof(layout)),
            DicCeQuadratFooterLayout.TextAtFinalVolumeSector =>
                (new byte[CeQuadratFooterCodec.PayloadSize], CeQuadratFooterCodec.BuildTextPayload(finalLba)),
            DicCeQuadratFooterLayout.TextAtPenultimateWithBasicBinaryFinal =>
                (CeQuadratFooterCodec.BuildTextPayload(penultimateLba),
                    CeQuadratFooterCodec.BuildBinaryPayload(finalLba, CeQuadratBinaryFooterVariant.Basic)),
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedBinaryFinal =>
                (CeQuadratFooterCodec.BuildTextPayload(penultimateLba),
                    CeQuadratFooterCodec.BuildBinaryPayload(finalLba, CeQuadratBinaryFooterVariant.Extended)),
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal =>
                (CeQuadratFooterCodec.BuildTextPayload(penultimateLba),
                    CeQuadratFooterCodec.BuildBinaryPayload(finalLba, CeQuadratBinaryFooterVariant.ExtendedD454)),
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal =>
                (CeQuadratFooterCodec.BuildTextPayload(penultimateLba),
                    CeQuadratFooterCodec.BuildBinaryPayload(finalLba, CeQuadratBinaryFooterVariant.Extended3C38)),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };

    private static string DescribeCeQuadratFooterLayout(DicCeQuadratFooterLayout layout)
        => layout switch
        {
            DicCeQuadratFooterLayout.ExactDonorEndOfVolumeSectors => "exact end-of-volume payload sectors from donor",
            DicCeQuadratFooterLayout.TextAtFinalVolumeSector => "text block at VSS-1",
            DicCeQuadratFooterLayout.TextAtPenultimateWithBasicBinaryFinal => "text at VSS-2 plus basic binary at VSS-1",
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedBinaryFinal => "text at VSS-2 plus extended binary at VSS-1",
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal => "text at VSS-2 plus extended D454/436E96 binary at VSS-1",
            DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal => "text at VSS-2 plus extended 3C38/4371D6 binary at VSS-1",
            _ => layout.ToString()
        };

    internal static DicCeQuadratFooterLayout? IdentifyCeQuadratFooterLayout(
        ReadOnlySpan<byte> penultimate,
        ReadOnlySpan<byte> final,
        long penultimateLba,
        long finalLba)
    {
        if (CeQuadratFooterCodec.IsExactTextPayload(final, finalLba))
            return DicCeQuadratFooterLayout.TextAtFinalVolumeSector;

        if (!CeQuadratFooterCodec.IsExactTextPayload(penultimate, penultimateLba) ||
            !CeQuadratFooterCodec.TryClassifyExactBinaryPayload(final, finalLba, out CeQuadratBinaryFooterVariant variant))
            return null;
        return variant switch
        {
            CeQuadratBinaryFooterVariant.Basic => DicCeQuadratFooterLayout.TextAtPenultimateWithBasicBinaryFinal,
            CeQuadratBinaryFooterVariant.Extended => DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedBinaryFinal,
            CeQuadratBinaryFooterVariant.ExtendedD454 => DicCeQuadratFooterLayout.TextAtPenultimateWithExtendedD454BinaryFinal,
            CeQuadratBinaryFooterVariant.Extended3C38 => DicCeQuadratFooterLayout.TextAtPenultimateWithExtended3C38BinaryFinal,
            _ => null
        };
    }

    private static bool IsCeQuadratOrWinOnCd(byte[] pvd)
    {
        const int dataPreparerOffset = 446;
        const int dataPreparerLength = 128;
        string preparer = Encoding.ASCII.GetString(pvd, dataPreparerOffset, dataPreparerLength).TrimEnd(' ', '\0');
        return preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) ||
               preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) ||
               preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOccupiedByFilesystemEntry(IEnumerable<DicDonorFile> files, long lba)
    {
        foreach (DicDonorFile file in files)
        {
            IEnumerable<DicDonorExtent> extents = file.Extents ??
                new[] { new DicDonorExtent(file.ExtentLba, file.DataLength, file.ExtendedAttributeRecordLength) };
            foreach (DicDonorExtent extent in extents)
            {
                long sectors = extent.ExtendedAttributeRecordLength +
                               (extent.DataLength <= 0 ? 0 : (extent.DataLength + CookedSectorSize - 1) / CookedSectorSize);
                if (sectors > 0 && lba >= extent.ExtentLba && lba < extent.ExtentLba + sectors)
                    return true;
            }
        }
        return false;
    }

    private static string? GetCeQuadratSectorConflict(
        SkeletonInspectionResult inspection,
        DonorFilesystem filesystem,
        long lba,
        byte[] currentPayload)
    {
        if (inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true)
            return "has an authoritative exact raw-sector override";
        if (inspection.DicExactZeroSectorLbas?.Contains(lba) == true)
            return "is explicitly proven to be an all-zero raw sector";
        if (inspection.DicExactMainInfoLbas?.Contains(lba) == true)
            return "is preserved by exact mainInfo evidence";
        if (filesystem.MetadataLbas.Contains(lba))
            return "is occupied by primary filesystem metadata";
        if (IsOccupiedByFilesystemEntry(filesystem.Files, lba) ||
            IsOccupiedByFilesystemEntry(filesystem.JolietFiles, lba))
            return "is occupied by a filesystem entry";
        if (currentPayload.Any(value => value != 0))
            return "already contains non-zero payload bytes";
        return null;
    }
}
