using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core;

public sealed record DicDonorProgress(long Completed, long Total, string Message)
{
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Completed / Total, 0, 1);
}

public sealed record DicDonorExtent(
    uint ExtentLba,
    long DataLength,
    int ExtendedAttributeRecordLength = 0,
    int FileUnitSize = 0,
    int InterleaveGapSize = 0);

public sealed record DicDonorFile(
    string Path,
    uint ExtentLba,
    long DataLength,
    DateTimeOffset? RecordingTime = null,
    byte FileFlags = 0,
    int ExtendedAttributeRecordLength = 0,
    int FileUnitSize = 0,
    int InterleaveGapSize = 0,
    IReadOnlyList<DicDonorExtent>? Extents = null,
    uint DirectoryExtentLba = 0,
    int DirectoryRecordOffset = -1,
    int DirectoryRecordIndex = -1,
    int DirectoryRecordLength = 0,
    int IdentifierLength = 0,
    byte? IdentifierPaddingValue = null,
    bool IsEmbeddedNeroProject = false,
    string? NeroIsoSignature = null,
    string? NeroDirectoryNamespaces = null)
{
    public bool IsAssociated => (FileFlags & 0x04) != 0;
    public bool IsDirectory => (FileFlags & 0x02) != 0;
    // Only a non-empty Associated File payload is inherently unavailable from a
    // normal mounted filesystem. EARs affect bytes before the file payload and
    // interleaving affects placement, but both can still be handled when extracting
    // the ordinary file data from a donor image.
    public bool RequiresExactDonorSemantics => IsAssociated && DataLength > 0;
}

public sealed record DicJolietPaddingEvidence(
    string Path,
    uint ExtentLba,
    long DataLength,
    byte FileFlags,
    uint DirectoryExtentLba,
    int DirectoryRecordOffset,
    int DirectoryRecordLength,
    int IdentifierLength,
    byte PaddingValue);

public sealed record DicJolietPaddingCandidateResult(
    string CandidatePath,
    int AppliedRecords,
    int AlreadyMatchingRecords,
    int SkippedRecords,
    IReadOnlyList<DicJolietPaddingEvidence> AppliedEvidence,
    IReadOnlyList<string> Warnings);

public sealed record DicDonorScanResult(
    string ImagePath,
    int SectorSize,
    string VolumeIdentifier,
    bool HasJoliet,
    bool HasUdf,
    bool PvdMatches,
    bool VolumeIdentifierMatches,
    bool SameDisc,
    int MetadataSectorsApplied,
    int RequiredPayloadsApplied,
    int OptionalExactnessRegionsApplied,
    bool DonorRequirementsSatisfied,
    IReadOnlyList<DicDonorFile> Files,
    IReadOnlyDictionary<string, SkeletonSourceMatch> Matches,
    IReadOnlyList<DicJolietPaddingEvidence> NonZeroJolietPaddingRecords,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Treats a cooked 2048-byte ISO or raw 2352-byte BIN/IMG as a donor filesystem for
/// DiscImageCreator recovery. ISO9660 and UDF-only files can supply logical payloads.
/// Primary ISO9660 records remain the physical reconstruction
/// authority. When a valid Joliet SVD is present, its namespace is also parsed so the ISO
/// Extractor can expose user-visible Joliet names and record their correspondence to the
/// primary records in the extraction manifest. A descriptor-matched donor (exact PVD + volume label)
/// may fill unproven filesystem metadata; explicit DIC captures remain authoritative.
/// Descriptor equality does not prove whole-image identity. A non-matching donor is still
/// useful as a recursively searched pool of file payloads.
/// </summary>
public sealed partial class DicDonorImageService
{
    private const int CookedSectorSize = SkeletonResurrectionService.CookedSectorSize;
    private const int RawSectorSize = SkeletonResurrectionService.RawSectorSize;
    private const int SystemAreaSectors = 16;
    private static readonly byte[] Cd001 = Encoding.ASCII.GetBytes("CD001");

    public async Task<IsoExtractionResult> ExtractAllAsync(
        string imagePath,
        string outputDirectory,
        IProgress<DicDonorProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException("Choose a 2048-byte ISO or 2352-byte BIN/IMG image.", nameof(imagePath));
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Choose an extraction folder.", nameof(outputDirectory));

        string sourcePath = Path.GetFullPath(imagePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Source image not found.", sourcePath);

        string root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        var warnings = new List<string>();

        progress?.Report(new DicDonorProgress(0, 1, "Reading disc filesystem"));
        DonorImageReader image;
        try
        {
            image = await DonorImageReader.OpenAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return await ExtractUdfAsync(sourcePath, root, progress, cancellationToken).ConfigureAwait(false);
        }

        await using DonorImageReader ownedImage = image;
        DonorFilesystem filesystem = await ParseFilesystemAsync(image, cancellationToken).ConfigureAwait(false);
        if (filesystem.Pvd is null)
            throw new InvalidOperationException("The source image does not contain a readable ISO9660 Primary Volume Descriptor.");

        // Empty folders carry ordinary pathname evidence too. Preserve the visible
        // namespace as host directories, without requiring the private manifest.
        var visibleRecords = filesystem.HasJoliet ? filesystem.JolietFiles : filesystem.Files;
        foreach (DicDonorFile directory in visibleRecords.Where(file => file.IsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(root, BuildFilesystemExtractionPath(directory.Path)));
        }

        DicDonorFile[] fileRecords = filesystem.Files.Where(file => !file.IsDirectory).ToArray();
        DicDonorFile[] jolietFileRecords = filesystem.JolietFiles.Where(file => !file.IsDirectory).ToArray();
        var jolietByPrimary = new Dictionary<DicDonorFile, DicDonorFile>();
        foreach (DicDonorFile primary in fileRecords)
        {
            DicDonorFile? joliet = FindUnambiguousJolietRecord(primary, jolietFileRecords);
            if (joliet is not null)
                jolietByPrimary[primary] = joliet;
        }

        // One host-visible file is selected per visible pathname. For a Joliet disc the
        // preferred visible pathname is the proven Joliet path; otherwise it is the primary
        // ISO9660 path. Associated and colliding records stay in the private manifest area.
        var normalWinner = new HashSet<DicDonorFile>();
        foreach (IGrouping<string, DicDonorFile> group in fileRecords
                     .Where(file => !file.IsAssociated && !file.IsEmbeddedNeroProject)
                     .GroupBy(file => NormalizePath(jolietByPrimary.TryGetValue(file, out DicDonorFile? joliet) ? joliet.Path : file.Path), StringComparer.OrdinalIgnoreCase))
        {
            DicDonorFile? visible = group.FirstOrDefault();
            if (visible is not null)
                normalWinner.Add(visible);
        }

        int associatedCount = fileRecords.Count(file => file.IsAssociated);
        int neroProjectCount = fileRecords.Count(file => file.IsEmbeddedNeroProject);
        int duplicateRecords = fileRecords.Length - normalWinner.Count - associatedCount - neroProjectCount;

        var manifest = new IsoExtractionManifest
        {
            SourceImageName = Path.GetFileName(sourcePath),
            SourceSectorSize = image.SectorSize,
            VolumeIdentifier = filesystem.VolumeIdentifier,
            PvdSha256 = Convert.ToHexString(SHA256.HashData(filesystem.Pvd)).ToLowerInvariant(),
            HasJoliet = filesystem.HasJoliet,
            VisibleNamespace = filesystem.HasJoliet ? "Joliet" : "ISO9660"
        };

        int extracted = 0;
        for (int i = 0; i < fileRecords.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DicDonorFile file = fileRecords[i];
            jolietByPrimary.TryGetValue(file, out DicDonorFile? jolietRecord);
            bool normalPath = normalWinner.Contains(file) && !file.IsAssociated;
            string visiblePath = jolietRecord?.Path ?? file.Path;
            string relativePath = file.IsEmbeddedNeroProject
                ? BuildPrivateNeroExtractionPath(file)
                : normalPath
                ? BuildFilesystemExtractionPath(visiblePath, isFile: true)
                : BuildPrivateExtractionPath(file);
            string destination = Path.Combine(root, relativePath);

            // Some mastered namespaces contain both a file and a directory with
            // the same name. Preserve both using a reversible host-only leaf escape.
            if (normalPath && Directory.Exists(destination))
            {
                string leaf = visiblePath.Replace('\\', '/').Split('/').Last();
                relativePath = Path.Combine(Path.GetDirectoryName(relativePath) ?? "", DiscExtractionHostNames.EncodeFileCollision(leaf));
                destination = Path.Combine(root, relativePath);
                if (File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException($"The escaped file/directory collision path is already occupied: {relativePath}");
            }

            try
            {
                await ExtractFileAsync(image, file, destination, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException ex)
            {
                // A split data track can have ISO records pointing into later
                // tracks. Keep the available files; never publish a partial file.
                warnings.Add($"Could not extract '{file.Path}': {ex.Message} Supply the containing track or complete image for this payload.");
                continue;
            }
            manifest.Files.Add(new IsoExtractionManifestFile
            {
                IsoPath = file.Path,
                JolietPath = jolietRecord?.Path,
                ExtractedRelativePath = relativePath.Replace('\\', '/'),
                PrimaryDirectoryExtentLba = file.DirectoryExtentLba,
                PrimaryDirectoryRecordOffset = file.DirectoryRecordOffset,
                PrimaryDirectoryRecordIndex = file.DirectoryRecordIndex,
                JolietDirectoryExtentLba = jolietRecord?.DirectoryExtentLba,
                JolietDirectoryRecordOffset = jolietRecord?.DirectoryRecordOffset,
                JolietDirectoryRecordIndex = jolietRecord?.DirectoryRecordIndex,
                ExtentLba = file.ExtentLba,
                DataLength = file.DataLength,
                FileFlags = file.FileFlags,
                ExtendedAttributeRecordLength = file.ExtendedAttributeRecordLength,
                FileUnitSize = file.FileUnitSize,
                InterleaveGapSize = file.InterleaveGapSize,
                Extents = (file.Extents ?? Array.Empty<DicDonorExtent>()).ToList(),
                IsEmbeddedNeroProject = file.IsEmbeddedNeroProject,
                NeroIsoSignature = file.NeroIsoSignature,
                NeroDirectoryNamespaces = file.NeroDirectoryNamespaces
            });

            if (file.IsEmbeddedNeroProject && file.NeroIsoSignature is { } neroSignature)
            {
                string sha1;
                await using (FileStream extractedNri = new(
                    destination,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    sha1 = Convert.ToHexString(
                        await SHA1.HashDataAsync(extractedNri, cancellationToken).ConfigureAwait(false))
                        .ToLowerInvariant();
                }

                NeroNriDetector.SystemAreaRecord? systemArea = filesystem.NeroSystemAreaRecord;
                bool matchingSystemArea = systemArea is not null &&
                    systemArea.FileName.Equals(Path.GetFileName(file.Path), StringComparison.OrdinalIgnoreCase) &&
                    systemArea.ExtentLba == file.ExtentLba &&
                    systemArea.DataLength == file.DataLength;
                manifest.NeroProjects.Add(new NeroNriProjectInfo(
                    Path.GetFileName(file.Path),
                    file.ExtentLba,
                    checked((uint)file.DataLength),
                    neroSignature,
                    sha1,
                    matchingSystemArea,
                    matchingSystemArea ? systemArea!.PrivateValue : null,
                    file.NeroDirectoryNamespaces ?? "ISO9660"));
            }
            extracted++;
            progress?.Report(new DicDonorProgress(i + 1, Math.Max(1, fileRecords.Length), $"Extracting filesystem records — {i + 1:N0}/{fileRecords.Length:N0}"));
        }

        if (filesystem.HasJoliet)
            warnings.Add("Joliet detected. The visible extraction tree uses proven Joliet pathnames where they map unambiguously to primary ISO9660 records; the manifest preserves both namespaces and their directory-record ordering evidence.");
        if (associatedCount > 0)
            warnings.Add($"Preserved {associatedCount:N0} ISO9660 Associated File record(s) under '{IsoExtractionManifestService.PrivateDirectoryName}'. They are linked to their original primary/Joliet identity and extent by the manifest and should not be renamed.");
        if (duplicateRecords > 0)
            warnings.Add($"Preserved {duplicateRecords:N0} additional colliding filesystem record(s) in the private record area instead of allowing the host filesystem to collapse them.");
        if (manifest.NeroProjects.Count > 0)
            warnings.Add($"Detected and preserved {manifest.NeroProjects.Count:N0} hidden Nero NRI project file(s), including their NeroISO signatures and source sectors.");
        foreach (NeroNriPayloadRequirement requirement in filesystem.NeroProjectRequirements)
        {
            bool present = manifest.NeroProjects.Any(project =>
                project.FileName.Equals(requirement.FileName, StringComparison.OrdinalIgnoreCase) &&
                project.ExtentLba == requirement.ExtentLba &&
                project.DataLength == requirement.DataLength);
            if (!present)
            {
                warnings.Add(
                    $"{requirement.Evidence} requires Nero project '{requirement.FileName}' at LBA {requirement.ExtentLba:N0} " +
                    $"({requirement.DataLength:N0} bytes), but this image does not contain a valid length-prefixed NeroISO payload there. " +
                    "The NRI file cannot be extracted or generated; supply an exact source image or NRI file.");
            }
        }
        if (image.SectorSize == CookedSectorSize)
            warnings.Add("This extraction came from a 2048-byte cooked ISO. It can supply ordinary/Form-1 filesystem payloads, but it cannot supply full 2324-byte Mode 2 Form 2 payloads if the DIC logs require them.");

        await IsoExtractionManifestService.SaveAsync(root, manifest, cancellationToken).ConfigureAwait(false);
        string manifestPath = Path.Combine(root, IsoExtractionManifestService.ManifestFileName);
        progress?.Report(new DicDonorProgress(fileRecords.Length, Math.Max(1, fileRecords.Length), "Extraction complete"));

        return new IsoExtractionResult(
            sourcePath,
            root,
            manifestPath,
            image.SectorSize,
            filesystem.VolumeIdentifier,
            extracted,
            associatedCount,
            duplicateRecords,
            filesystem.HasJoliet,
            jolietByPrimary.Count,
            false,
            manifest.NeroProjects,
        warnings);
    }

    private static string BuildFilesystemExtractionPath(string isoPath, bool isFile = false)
    {
        string[] parts = NormalizePath(isoPath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeHostName)
            .ToArray();
        string result = parts.Length == 0 ? "_root_file" : Path.Combine(parts);
        // Malformed-but-readable ISO records can have an empty decoded filename.
        // Preserve their payload as a file rather than targeting the parent folder.
        return isFile && isoPath.Replace('\\', '/').EndsWith('/') ? Path.Combine(result, "_") : result;
    }

    private static string BuildPrivateExtractionPath(DicDonorFile file)
    {
        string name = Path.GetFileName(NormalizePath(file.Path));
        name = SanitizeHostName(string.IsNullOrWhiteSpace(name) ? "payload.bin" : name);
        string recordIdentity = file.DirectoryRecordOffset >= 0
            ? $"DIR_{file.DirectoryExtentLba:D8}_OFF_{file.DirectoryRecordOffset:D8}_"
            : string.Empty;
        string fileName = $"{recordIdentity}LBA_{file.ExtentLba:D8}_FLAGS_{file.FileFlags:X2}_{name}";
        return Path.Combine(IsoExtractionManifestService.PrivateDirectoryName, "files", fileName);
    }

    private static string BuildPrivateNeroExtractionPath(DicDonorFile file)
    {
        string name = SanitizeHostName(Path.GetFileName(NormalizePath(file.Path)));
        return Path.Combine(
            IsoExtractionManifestService.PrivateDirectoryName,
            "nero",
            $"LBA_{file.ExtentLba:D8}_{name}");
    }

    internal static DicDonorFile? FindUnambiguousJolietRecord(
        DicDonorFile primary,
        IReadOnlyList<DicDonorFile> jolietFiles)
    {
        DicDonorFile[] candidates = jolietFiles
            .Where(candidate => candidate.IsEmbeddedNeroProject == primary.IsEmbeddedNeroProject)
            .Where(candidate => candidate.IsAssociated == primary.IsAssociated)
            .Where(candidate => candidate.IsDirectory == primary.IsDirectory)
            .Where(candidate => candidate.ExtentLba == primary.ExtentLba)
            .Where(candidate => candidate.DataLength == primary.DataLength)
            .Where(candidate => DonorExtentGeometryMatches(primary, candidate))
            .ToArray();

        if (candidates.Length == 1)
            return candidates[0];

        // Empty records commonly share a dummy extent. Their names still carry
        // identity: a unique whole-path projection is stronger than a shared
        // address or timestamp. Retain the Joliet spelling instead of exporting
        // an artificial parallel primary-name tree for these files.
        if (primary.DataLength == 0 && candidates.Length > 1)
        {
            var named = candidates.Where(candidate =>
                DicLogImportService.SourceJolietPathMatchesPrimaryEntry(candidate.Path, primary.Path)).ToArray();
            if (named.Length == 1) return named[0];
        }

        if (candidates.Length > 1 && primary.RecordingTime is DateTimeOffset primaryTime)
        {
            DicDonorFile[] timestampMatches = candidates
                .Where(candidate => candidate.RecordingTime is DateTimeOffset candidateTime && candidateTime.Equals(primaryTime))
                .ToArray();
            if (timestampMatches.Length == 1)
                return timestampMatches[0];
        }

        // Never invent a namespace correspondence when two Joliet records genuinely
        // share the same payload geometry. Those aliases remain represented by their
        // primary identities and can be disambiguated later from richer evidence.
        return null;
    }

    private static bool DonorExtentGeometryMatches(DicDonorFile left, DicDonorFile right)
    {
        IReadOnlyList<DicDonorExtent> leftExtents = left.Extents ?? Array.Empty<DicDonorExtent>();
        IReadOnlyList<DicDonorExtent> rightExtents = right.Extents ?? Array.Empty<DicDonorExtent>();
        if (leftExtents.Count == 0 && rightExtents.Count == 0)
            return true;
        if (leftExtents.Count != rightExtents.Count)
            return false;

        for (int i = 0; i < leftExtents.Count; i++)
        {
            DicDonorExtent a = leftExtents[i];
            DicDonorExtent b = rightExtents[i];
            if (a.ExtentLba != b.ExtentLba || a.DataLength != b.DataLength)
                return false;
        }
        return true;
    }

    private static string SanitizeHostName(string name)
    {
        if (DiscExtractionHostNames.RequiresEncoding(name)) return DiscExtractionHostNames.Encode(name);
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var builder = new StringBuilder(name.Length);
        foreach (char ch in name)
            builder.Append(invalid.Contains(ch) || ch == ':' ? '_' : ch);
        string result = builder.ToString().TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(result) ? "_" : result;
    }

    public Task<DicDonorScanResult> MatchAsync(
        SkeletonInspectionResult inspection,
        string donorImagePath,
        string cacheRoot,
        bool applySameDiscMetadata,
        IProgress<DicDonorProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => MatchCoreAsync(
                inspection,
                donorImagePath,
                cacheRoot,
                applySameDiscMetadata,
                progress,
                cancellationToken),
            cancellationToken);
    }

    // Image-input recovery can use the source's primary/Joliet correspondence
    // to identify files without promoting its sectors to target evidence.
    internal Task<DicDonorScanResult> MatchFileSourcesAsync(
        SkeletonInspectionResult inspection, string sourcePath, string cacheRoot,
        CancellationToken cancellationToken = default)
        => MatchCoreAsync(inspection, sourcePath, cacheRoot, false, null,
            cancellationToken, fileSourcesOnly: true);

    private async Task<DicDonorScanResult> MatchCoreAsync(
        SkeletonInspectionResult inspection,
        string donorImagePath,
        string cacheRoot,
        bool applySameDiscMetadata,
        IProgress<DicDonorProgress>? progress,
        CancellationToken cancellationToken, bool fileSourcesOnly = false)
    {
        if (string.IsNullOrWhiteSpace(donorImagePath))
            throw new ArgumentException("Choose an ISO, BIN/IMG, NRG, MDS/MDF or CDI source image.", nameof(donorImagePath));

        string donorPath = Path.GetFullPath(donorImagePath);
        if (!File.Exists(donorPath))
            throw new FileNotFoundException("Donor image not found.", donorPath);

        var warnings = new List<string>();
        progress?.Report(new DicDonorProgress(0, 1, "Opening donor image"));

        var capturedSource = fileSourcesOnly ? null : await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(
            inspection, donorPath, cacheRoot,
            new Progress<string>(message => progress?.Report(new DicDonorProgress(0, 1, message))),
            cancellationToken).ConfigureAwait(false);
        if (capturedSource is not null)
        {
            warnings.Add("A log-assisted raw source reconstruction matched every supplied target hash. " +
                "The verified copy is used as the donor; the supplied source image was not changed.");
            donorPath = capturedSource.FilePath;
        }

        DonorImageReader donor;
        try
        {
            donor = await DonorImageReader.OpenAsync(donorPath, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (!fileSourcesOnly)
        {
            var prepared = await SourceDiscImagePreparation.PrepareAsync(donorPath, cancellationToken).ConfigureAwait(false);
            var udfResult = await MatchUdfAsync(inspection, prepared.Path, cacheRoot, progress, cancellationToken).ConfigureAwait(false);
            return udfResult with { ImagePath = donorPath, Warnings = udfResult.Warnings.Concat(prepared.Warnings).ToArray() };
        }

        await using DonorImageReader ownedDonor = donor;
        DonorFilesystem filesystem = await ParseFilesystemAsync(donor, cancellationToken).ConfigureAwait(false);
        if (filesystem.Pvd is null)
            throw new InvalidOperationException("The donor image does not contain a readable ISO9660 Primary Volume Descriptor.");

        byte[]? targetPvd = await ReadTargetLogicalSectorAsync(inspection, SystemAreaSectors, cancellationToken).ConfigureAwait(false);
        bool pvdMatches = targetPvd is not null && targetPvd.AsSpan().SequenceEqual(filesystem.Pvd);
        // Empty ISO volume labels are valid. Exact PVD equality remains required
        // before the source can supply metadata or raw/exactness regions.
        bool volumeMatches = filesystem.VolumeIdentifier.Equals(inspection.VolumeIdentifier, StringComparison.OrdinalIgnoreCase);
        bool sameDisc = pvdMatches && volumeMatches;

        // A cooked 2048-byte ISO can be extremely useful when restoring a raw 2352-byte
        // CD, but it must never be promoted to raw-sector evidence. It has already lost
        // sync/MSF/mode/subheader/EDC/ECC bytes (and cannot carry 2324-byte Form-2 sectors).
        // In that combination treat the image strictly as a filesystem/file-payload source,
        // even when its PVD and volume identifier prove that it came from the same disc.
        bool payloadOnlySource = inspection.ImageKind == SkeletonImageKind.Raw2352 &&
                                 !donor.HasExactRawSectors;
        warnings.AddRange(donor.SourceWarnings);
        bool exactDonorEligible = sameDisc && !payloadOnlySource && !fileSourcesOnly;

        if (fileSourcesOnly)
        {
            warnings.Add("Used source ISO9660/Joliet correspondence to identify file contents only; source filesystem metadata and raw/exactness regions were not copied.");
        }
        else if (payloadOnlySource)
        {
            warnings.Add(
                "This ISO supplies file contents, but does not preserve original raw-sector headers or error-correction bytes. " +
                "Data outside files is not copied directly during donor scanning. Reconstruction can still test those bytes separately against the target hashes.");
        }
        else if (!sameDisc)
        {
            warnings.Add(
                $"Donor PVD/volume identity does not exactly match the DIC reconstruction " +
                $"(PVD {(pvdMatches ? "matches" : "differs")}, volume label {(volumeMatches ? "matches" : "differs")}). " +
                "The donor will therefore be used only as a recursive pool of candidate files; its filesystem metadata will not be copied into the rebuilt disc.");
        }

        int metadataApplied = 0;
        if (exactDonorEligible && applySameDiscMetadata)
        {
            progress?.Report(new DicDonorProgress(0, filesystem.MetadataLbas.Count, "Applying original ISO9660 metadata"));
            metadataApplied = await ApplyMetadataAsync(
                inspection.SkeletonPath,
                donor,
                filesystem.MetadataLbas,
                inspection,
                warnings,
                progress,
                cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<SkeletonDonorRequirement> donorRequirements =
            inspection.DonorRequirements ?? Array.Empty<SkeletonDonorRequirement>();
        SkeletonDonorRequirement[] mandatoryRequirements = donorRequirements
            .Where(requirement => requirement.BlocksResurrection)
            .ToArray();
        SkeletonDonorRequirement[] optionalExactnessRequirements = donorRequirements
            .Where(requirement => !requirement.BlocksResurrection)
            .ToArray();

        int requiredApplied = 0;
        int optionalApplied = 0;
        bool donorRequirementsSatisfied = mandatoryRequirements.Length == 0;

        if (mandatoryRequirements.Length > 0 && fileSourcesOnly)
        {
            warnings.Add($"File-only matching leaves {mandatoryRequirements.Length:N0} mandatory raw/exact donor region(s) unsatisfied.");
        }
        else if (mandatoryRequirements.Length > 0 && payloadOnlySource)
        {
            warnings.Add(
                $"This recovery still has {mandatoryRequirements.Length:N0} mandatory raw/exact donor region(s). " +
                "They were deliberately left unsatisfied because a cooked 2048-byte ISO is file-source evidence only for a raw-CD target. " +
                "Matched ordinary files from this ISO will still be queued; supply a matching 2352-byte BIN separately if those exact regions are needed.");
        }
        else if (mandatoryRequirements.Length > 0 && !sameDisc)
        {
            throw new InvalidOperationException(
                $"This DIC recovery contains {mandatoryRequirements.Length:N0} ISO 9660 region(s) that require an exact donor image. " +
                "The donor must match both the Primary Volume Descriptor and volume identifier before resurrection can continue.");
        }

        if (exactDonorEligible && mandatoryRequirements.Length > 0)
        {
            progress?.Report(new DicDonorProgress(0, mandatoryRequirements.Length, "Applying mandatory ISO9660 sectors from donor"));
            requiredApplied = await ApplyRequiredPayloadsAsync(
                inspection,
                donor,
                filesystem.Files,
                mandatoryRequirements,
                progress,
                cancellationToken,
                strict: true,
                warnings: warnings).ConfigureAwait(false);
            donorRequirementsSatisfied = requiredApplied == mandatoryRequirements.Length;
            if (!donorRequirementsSatisfied)
            {
                throw new InvalidOperationException(
                    $"The donor supplied only {requiredApplied:N0} of {mandatoryRequirements.Length:N0} required ISO 9660 payload region(s). " +
                    "Resurrection cannot continue with this donor.");
            }
        }

        if (optionalExactnessRequirements.Length > 0)
        {
            if (fileSourcesOnly)
            {
                warnings.Add($"File-only matching did not copy {optionalExactnessRequirements.Length:N0} optional metadata, slack or raw-sector region(s).");
            }
            else if (payloadOnlySource)
            {
                warnings.Add(
                    $"Used the ISO for file contents. Did not copy {optionalExactnessRequirements.Length:N0} additional regions, such as padding and metadata; these need separate reconstruction and hash checks.");
            }
            else if (!sameDisc)
            {
                warnings.Add(
                    $"{optionalExactnessRequirements.Length:N0} optional exactness region(s) (system-area/slack/post-volume/synthesized metadata) were not copied because this donor is not an exact same-disc match.");
            }
            else
            {
                progress?.Report(new DicDonorProgress(0, optionalExactnessRequirements.Length, "Applying optional exactness sectors from donor"));
                optionalApplied = await ApplyRequiredPayloadsAsync(
                    inspection,
                    donor,
                    filesystem.Files,
                    optionalExactnessRequirements,
                    progress,
                    cancellationToken,
                    strict: false,
                    warnings: warnings).ConfigureAwait(false);
            }
        }

        Directory.CreateDirectory(cacheRoot);
        if (capturedSource is not null && exactDonorEligible && applySameDiscMetadata)
            DicVerifiedDonorMetadata.Remember(inspection, donorPath, capturedSource, cancellationToken);
        string donorCache = Path.Combine(cacheRoot, BuildDonorCacheId(donorPath));
        Directory.CreateDirectory(donorCache);

        JolietNamingProfile? targetNamingProfile = JolietNamingRuleService.ResolveForInspection(inspection, out IsoMasteringIdentity targetMasteringIdentity, out IReadOnlyList<string> namingWarnings);
        foreach (string namingWarning in namingWarnings)
            warnings.Add($"JolietNamingRules.ini warning: {namingWarning}");
        if (targetNamingProfile is not null)
            warnings.Add($"Joliet naming profile '{targetNamingProfile.Name}' selected for target mastering application '{targetMasteringIdentity.ApplicationId}'.");

        SkeletonContentEntry[] required = inspection.Entries
            .Where(e => e.CanRestore && e.RequiresSource && !e.IsEmpty)
            .ToArray();

        DicDonorFile[] donorPrimaryFiles = filesystem.Files.Where(file => !file.IsDirectory).ToArray();
        DicDonorFile[] donorJolietFiles = filesystem.JolietFiles.Where(file => !file.IsDirectory).ToArray();
        var jolietByPrimary = new Dictionary<DicDonorFile, DicDonorFile>();
        foreach (DicDonorFile primary in donorPrimaryFiles)
        {
            DicDonorFile? joliet = FindUnambiguousJolietRecord(primary, donorJolietFiles);
            if (joliet is not null)
                jolietByPrimary[primary] = joliet;
        }

        Dictionary<long, List<DicDonorFile>> bySize = donorPrimaryFiles
            .GroupBy(f => f.DataLength)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Resolve every stronger path/Joliet projection match before attempting the
        // final alias-family order fallback. This prevents an early ambiguous family
        // member from stealing a donor record that a later member can prove directly.
        var strongSelections = new Dictionary<string, DonorPayloadSelection>(StringComparer.OrdinalIgnoreCase);
        foreach (SkeletonContentEntry candidateEntry in required)
        {
            DonorPayloadSelection? strong = FindStrongDonorPayloadMatch(candidateEntry, required, bySize, jolietByPrimary, targetNamingProfile);
            if (strong is not null)
                strongSelections[candidateEntry.Path] = strong;
        }

        var matches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
        long total = Math.Max(1, required.LongLength);
        long completed = 0;

        foreach (SkeletonContentEntry entry in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DonorPayloadSelection? chosen = strongSelections.TryGetValue(entry.Path, out DonorPayloadSelection? strong)
                ? strong
                : FindOrderedAliasFamilyMatch(entry, required, donorPrimaryFiles, jolietByPrimary, strongSelections);
            DicDonorFile? selected = chosen?.File;
            string method = chosen?.Method ?? string.Empty;

            // There is deliberately no size-only fallback. The last-stage family-order
            // rule still requires a proven Joliet/ISO alias family, exact size/timestamp,
            // matching cardinality and deterministic filesystem order.
            if (selected is not null && donor.SectorSize == CookedSectorSize && entry.ContainsMode2Form2)
            {
                warnings.Add($"'{entry.Path}' includes Mode 2 Form 2 sectors. A 2048-byte ISO donor cannot contain the full 2324-byte Form 2 payload, so this entry was not accepted from the cooked donor.");
                selected = null;
            }

            if (selected is not null)
            {
                string extractedPath = BuildCachedSourcePath(donorCache, entry, selected);
                try
                {
                    if (!File.Exists(extractedPath) || new FileInfo(extractedPath).Length != entry.DataLength)
                    {
                        await ExtractFileAsync(donor, selected, extractedPath, cancellationToken).ConfigureAwait(false);
                    }

                    string? sourceRelativePath = null;
                    if (jolietByPrimary.TryGetValue(selected, out DicDonorFile? mappedJoliet))
                    {
                        sourceRelativePath = NormalizePath(mappedJoliet.Path);
                        method = AddDonorJolietProvenance(method);
                    }

                    matches[entry.Path] = new SkeletonSourceMatch(
                        entry,
                        extractedPath,
                        string.Empty,
                        false,
                        method,
                        SourceRelativePath: sourceRelativePath);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Form 2", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"'{selected.Path}' could not be extracted from the donor as a normal 2048-byte filesystem file: {ex.Message}");
                }
            }

            completed++;
            progress?.Report(new DicDonorProgress(completed, total, $"Scanning donor ISO9660 filesystem — {completed:N0}/{total:N0}"));
        }

        return new DicDonorScanResult(
            donorPath,
            donor.SectorSize,
            filesystem.VolumeIdentifier,
            filesystem.HasJoliet,
            false,
            pvdMatches,
            volumeMatches,
            sameDisc,
            metadataApplied,
            requiredApplied,
            optionalApplied,
            donorRequirementsSatisfied,
            filesystem.Files,
            matches,
            BuildNonZeroJolietPaddingEvidence(filesystem.JolietFiles),
        warnings);
    }

    private static IReadOnlyList<DicJolietPaddingEvidence> BuildNonZeroJolietPaddingEvidence(
        IReadOnlyList<DicDonorFile> jolietFiles)
    {
        return jolietFiles
            .Where(file => file.IdentifierPaddingValue is > 0)
            .Select(file => new DicJolietPaddingEvidence(
                file.Path,
                file.ExtentLba,
                file.DataLength,
                file.FileFlags,
                file.DirectoryExtentLba,
                file.DirectoryRecordOffset,
                file.DirectoryRecordLength,
                file.IdentifierLength,
                file.IdentifierPaddingValue!.Value))
            .ToArray();
    }

}

