namespace DumpToolbox.Core;

/// <summary>Shared post-rebuild recovery used by the app and unattended verification.
/// Create one instance per operation. Candidates replace output only after all supplied hashes match.</summary>
public sealed class DicRebuildRecoveryService
{
    private readonly DicUniformJolietXaRecoveryService _dicUniformXaRecovery = new();
    private readonly DicJolietRootPathTableRecoveryService _dicRootPathTableRecovery = new();
    private readonly DicEofSlackRecoveryService _dicEofSlackRecovery = new();
    private readonly DicRoxioPathTableRecoveryService _dicRoxioPathTableRecovery = new();
    private readonly DicJolietParentTimeRecoveryService _dicParentTimeRecovery = new();
    private readonly DicJolietRootPaddingRecoveryService _dicZeroPaddingRecovery = new();
    private readonly DicJolietDirectoryVisibilityRecoveryService _dicDirectoryVisibilityRecovery = new();
    private readonly DicJolietIdentifierPaddingRecoveryService _dicIdentifierPaddingRecovery = new();

    private readonly DicLogImportService _dicLogImportService = new();
    private readonly DicDonorImageService _dicDonorImageService = new();
    private readonly HashCalculationService _hashCalculationService = new();
    private IReadOnlyDictionary<string,SkeletonSourceMatch> _dicMatches = null!;
    private string _sourceDirectory = "";
    private string? _donorImagePath;
    private IProgress<string>? _log;
    private IProgress<DicDonorProgress> _donorProgress = null!;
    private bool _referenceVerifiedIsoMetadataMatches;
    private void AppendDicLog(string text) => _log?.Report(text);
    public async Task<bool?> TryRecoverAsync(SkeletonInspectionResult inspection, SkeletonResurrectionResult result,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches, string sourceDirectory,
        DicJolietNameUpdateResult defaultJolietUpdate, bool forceMatchedJolietNames,
        HashCalculationResult baselineHashes, IProgress<string>? progress = null,
        IProgress<DicDonorProgress>? donorProgress = null,
        string? donorImagePath = null, CancellationToken cancellationToken = default,
        bool referenceVerifiedFileEndSlackOnly = false,
        bool referenceVerifiedIsoMetadataMatches = false,
        IReadOnlyList<string>? companionStampPaths = null)
    {
        _dicMatches=matches; _sourceDirectory=sourceDirectory; _log=progress;
        _donorProgress=donorProgress ?? new InlineProgress<DicDonorProgress>(_ => {});
        _donorImagePath=donorImagePath;
        _referenceVerifiedIsoMetadataMatches = referenceVerifiedIsoMetadataMatches;
        bool? rebuiltHashesMatch=DicTargetVerification.HasExpectedHashes(inspection) ? LogDicExpectedHashComparison("DIC VERIFY",inspection,baselineHashes) : null;
        HashCalculationResult? rebuiltImageHashes=baselineHashes;
        bool sourceFolderAvailable = !string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory);
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && !sourceFolderAvailable &&
            !string.IsNullOrWhiteSpace(donorImagePath) && File.Exists(donorImagePath))
        {
            string scratch = result.OutputPath + ".donor-files-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(scratch);
            try
            {
                AppendDicLog("DIC DONOR: No source-files folder was supplied. Testing the shared log-and-file rebuild using ordinary files extracted from the donor; donor ISO metadata is excluded.");
                var recovered = await DicSourceFileRecoveryService.TryRecoverAsync(inspection, donorImagePath,
                    result.OutputPath, scratch, progress, cancellationToken);
                if (recovered is not null) return true;
            }
            finally
            {
                string parent = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(result.OutputPath))!).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string owned = Path.GetFullPath(scratch);
                if (!owned.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || owned.Length <= parent.Length)
                    throw new InvalidDataException("Donor recovery cleanup escaped its output folder");
                if (Directory.Exists(owned)) Directory.Delete(owned, true);
            }
        }
        if (!sourceFolderAvailable && rebuiltHashesMatch == false)
            AppendDicLog("DIC RECOVERY: No source-files folder is available; skipping stages that require a complete ordinary-file tree.");
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false)
        {
            if (sourceFolderAvailable)
            {
                var duplicateRecords = await new DicDuplicateRecordSourceRecoveryService().TryRecoverAsync(inspection,
                    matches, sourceDirectory, result.OutputPath, baselineHashes, progress, cancellationToken);
                if (duplicateRecords is not null) return true;
                var partialPrimary = await new DicPartialPrimaryRecoveryService().TryRecoverAsync(inspection,
                    matches, sourceDirectory, result.OutputPath, baselineHashes, progress, cancellationToken);
                if (partialPrimary is not null) return true;
                if (!defaultJolietUpdate.Updated && !referenceVerifiedFileEndSlackOnly && !referenceVerifiedIsoMetadataMatches)
                {
                    var sourceLayout = await new DicJolietSourcePayloadLayoutRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
                    if (sourceLayout is not null) return true;
                }
            }
            var repeatedTail = await new DicRepeatedAddressTailRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (repeatedTail is not null) return true;
            var ppsHistory = await new DicPpsReadHistoryRecoveryService().TryRecoverAsync(inspection, matches,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (ppsHistory is not null) return true;
            if (!referenceVerifiedFileEndSlackOnly)
            {
                var pathPadding = await new DicPathTablePaddingRecoveryService().TryRecoverAsync(inspection,
                    result.OutputPath, baselineHashes, progress, cancellationToken);
                if (pathPadding is not null) return true;
                var pathOverflow = await new DicPathTableOverflowRecoveryService().TryRecoverAsync(inspection,
                    result.OutputPath, baselineHashes, progress, cancellationToken);
                if (pathOverflow is not null) return true;
                var eof = await _dicEofSlackRecovery.TryRecoverAsync(inspection, matches, result.OutputPath,
                    baselineHashes, progress, cancellationToken);
                if (eof is not null) return true;
            }
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && sourceFolderAvailable && !referenceVerifiedFileEndSlackOnly)
        {
            var recordNowCompound = await new DicJolietRecordNowCompoundRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (recordNowCompound is not null) return true;
            var aplixInitializer = await new DicAplixEmptyInitializerRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (aplixInitializer is not null) return true;
            var retainedWidths = await new DicJolietRetainedRecordWidthRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (retainedWidths is not null) return true;
            var nativePlacement = await new DicJolietNativePlacementRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (nativePlacement is not null) return true;
            var lowercaseNative = await new DicJolietLowercaseNativeLayoutRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (lowercaseNative is not null) return true;
            var tailAndNames = await new DicLoggedTailNamespaceRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes,
                forceMatchedJolietNames, progress, cancellationToken);
            if (tailAndNames is not null) return true;
            var fileVersions = await new DicJolietVersionSuffixRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress,
                cancellationToken, forceMatchedJolietNames);
            if (fileVersions is not null) return true;
            var zeroSystemUse = await new DicJolietZeroSystemUseRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, baselineHashes, progress, cancellationToken);
            if (zeroSystemUse is not null) return true;
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && !referenceVerifiedFileEndSlackOnly &&
            companionStampPaths is { Count: > 0 })
        {
            var companion = await new DicCompanionStampRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, companionStampPaths, baselineHashes, progress, cancellationToken);
            if (companion is not null) return true;
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && !referenceVerifiedFileEndSlackOnly)
        {
            var nativeTail = await new DicPostVolumeReplayRecoveryService().TryRecoverNativeTailAsync(inspection,
                result.OutputPath, matches, sourceDirectory, baselineHashes, progress, cancellationToken);
            if (nativeTail is not null) return true;
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && sourceFolderAvailable && !referenceVerifiedFileEndSlackOnly)
        {
            var physicalWindow = await new DicPostVolumeReplayRecoveryService().TryRecoverPhysicalWindowAsync(inspection,
                result.OutputPath, matches, sourceDirectory, baselineHashes, progress, cancellationToken);
            if (physicalWindow is not null) return true;
            var multiFileWindow = await new DicPostVolumeReplayRecoveryService().TryRecoverMultiFileWindowAsync(inspection,
                result.OutputPath, matches, sourceDirectory, baselineHashes, progress, cancellationToken);
            if (multiFileWindow is not null) return true;
            var capturedPrimaryWindow = await new DicPostVolumeReplayRecoveryService().TryRecoverCapturedPrimaryWindowAsync(inspection,
                result.OutputPath, matches, sourceDirectory, baselineHashes, progress, cancellationToken);
            if (capturedPrimaryWindow is not null) return true;
            var primoEofGap = await new DicPrimoEofGapRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, matches, sourceDirectory, baselineHashes, progress, cancellationToken);
            if (primoEofGap is not null) return true;
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false && !referenceVerifiedFileEndSlackOnly)
        {
            var descriptorPadding = await new DicDescriptorPaddingRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (descriptorPadding is not null) return true;
            var allocationFooter = await new DicCeQuadratAllocationFooterRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (allocationFooter is not null) return true;
            var preFilePadding = await new DicPreFilePaddingRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (preFilePadding is not null) return true;
            var dataPadding = await new DicDataPaddingFillRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (dataPadding is not null) return true;
            var personalScribe = await new DicPersonalScribeRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (personalScribe is not null) return true;
        }
        if (result.MissingEntries == 0 && rebuiltHashesMatch == false)
        {
            var uniformTail = await new DicUniformTailFillRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, baselineHashes, progress, cancellationToken);
            if (uniformTail is not null) return true;
        }
        if (referenceVerifiedFileEndSlackOnly && result.MissingEntries == 0 && rebuiltHashesMatch == false)
        {
            AppendDicLog("DIC REFERENCE ASSESSMENT: Only file-end slack and derived protection differ; testing supported EOF recipes with the current metadata. Reference bytes are not used to generate repairs.");
            var slack = await _dicEofSlackRecovery.TryRecoverAsync(inspection, matches, result.OutputPath,
                baselineHashes, new InlineProgress<string>(AppendDicLog), cancellationToken);
            if (slack is not null) return true;
            AppendDicLog("JOLIET VARIATIONS SKIPPED: Complete reference comparison proves metadata and live file bytes already match. Supported EOF-slack recipes did not match every target hash; output remains unverified.");
            return false;
        }
            if (result.MissingEntries == 0 && rebuiltHashesMatch == false)
            {
                var encoderInput = await new DicMode1PayloadXorOverheadRecoveryService().TryRecoverAsync(inspection,
                    result.OutputPath, rebuiltImageHashes, progress, cancellationToken);
                if (encoderInput is not null) return true;
                var masterMaker = await new DicMasterMakerGuardRecoveryService().TryRecoverAsync(inspection,
                    result.OutputPath, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                if (masterMaker is not null) return true;
                if (!_referenceVerifiedIsoMetadataMatches && sourceFolderAvailable)
                {
                    var writerNamespace = await new DicWriterNamespaceRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (writerNamespace is not null) return true;
                    var cp932Aliases = await new DicJolietCp932AliasRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (cp932Aliases is not null) return true;
                    var sourceLinebreak = await new DicJolietEscapedLinebreakRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (sourceLinebreak is not null) return true;
                    var sourceDirectoryTimes = await new DicJolietSourceDirectoryTimeRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (sourceDirectoryTimes is not null) return true;
                    var primaryExtents = await new DicJolietPrimaryExtentRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (primaryExtents is not null) return true;
                    var sourcePaired = await new DicJolietSourcePairedRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (sourcePaired is not null) return true;
                    var sourceNull = await new DicJolietSourceNullRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (sourceNull is not null) return true;
                    var tablePrefix = await new DicJolietTablePrefixRecoveryService().TryRecoverAsync(inspection,
                        result.OutputPath, matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (tablePrefix is not null) return true;
                }
                // The reserved PowerISO marker is outside ISO metadata, so it
                // may still be absent when the supplementary tree already matches.
                var powerIso = sourceFolderAvailable ? await new DicPowerIsoRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                    matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken,
                    forceMatchedJolietNames) : null;
                if (powerIso is not null) return true;
                if (!_referenceVerifiedIsoMetadataMatches && sourceFolderAvailable)
                {
                    var prassiCdRep = await new DicPrassiCdRepRecoveryService().TryRecoverAsync(inspection,
                        matches, sourceDirectory, result.OutputPath, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (prassiCdRep is not null) return true;
                }
                if (!_referenceVerifiedIsoMetadataMatches && sourceFolderAvailable)
                {
                    var knownEmptyAa = await new DicKnownEmptyAaRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (knownEmptyAa is not null) return true;
                    var typeMRoot = await new DicJolietTypeMRootPaddingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (typeMRoot is not null) return true;
                    var primaryPlacement = await new DicJolietPrimaryPlacementRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (primaryPlacement is not null) return true;
                    var recordOnly = await new DicJolietRecordOnlyRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (recordOnly is not null) return true;
                    var caseFold = await new DicJolietCaseFoldRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (caseFold is not null) return true;
                    var loggedParentOrder = await new DicJolietLoggedParentOrderingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (loggedParentOrder is not null) return true;
                    var nativeLinks = await new DicJolietNativeLinkRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (nativeLinks is not null) return true;
                    var nativeOrder = await new DicJolietNativeOrderRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (nativeOrder is not null) return true;
                    var bridgeXa = await new DicJolietBridgeXaRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (bridgeXa is not null) return true;
                    var stemOrder = await new DicJolietStemOrderingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (stemOrder is not null) return true;
                }
                AppendDicLog("DIC RECOVERY: Native role and stem candidates exhausted; continuing other bounded recovery.");
                var rawRecovery = await new DicRawErrorRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, rebuiltImageHashes,
                    new InlineProgress<string>(AppendDicLog), cancellationToken, matches);
                if (rawRecovery is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = rawRecovery; }
                var runoutRecovery = rebuiltHashesMatch == false ? await new DicScrambledRunoutRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (runoutRecovery is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = runoutRecovery; }
                var runoutIslandRecovery = rebuiltHashesMatch == false ? await new DicRunoutIslandRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (runoutIslandRecovery is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = runoutIslandRecovery; }
                var runoutTransitions = rebuiltHashesMatch == false ? await new DicRunoutTransitionRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (runoutTransitions is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = runoutTransitions; }
                var periodicFill = rebuiltHashesMatch == false ? await new DicPeriodicFillRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (periodicFill is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = periodicFill; }
                var staleDirectories = rebuiltHashesMatch == false ? await new DicStaleDirectoryRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (staleDirectories is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = staleDirectories; }
                // A hash mismatch alone does not enable the 8 MiB repetition fallback.
                var postVolumeReplay = rebuiltHashesMatch == false && result.MissingEntries == 0
                    ? await new DicPostVolumeReplayRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (postVolumeReplay is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = postVolumeReplay; }
                var parentIdentifiers = rebuiltHashesMatch == false ? await _dicDirectoryVisibilityRecovery.TryRecoverParentIdentifiersAsync(
                    inspection, result.OutputPath, rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (parentIdentifiers is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = parentIdentifiers; }
                var systemAreaRecovery = rebuiltHashesMatch == false ? await new DicKnownSystemAreaRecoveryService().TryRecoverAsync(
                    inspection, result.OutputPath, rebuiltImageHashes,
                    new InlineProgress<string>(AppendDicLog), cancellationToken) : null;
                if (systemAreaRecovery is not null)
                {
                    rebuiltHashesMatch = true;
                    rebuiltImageHashes = systemAreaRecovery.Hashes;
                }
                else if (rebuiltHashesMatch == false)
                {
                    var uniformXa = await _dicRootPathTableRecovery.TryRecoverAsync(inspection, result.OutputPath,
                        rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken)
                        ?? await _dicUniformXaRecovery.TryRecoverAsync(inspection, result.OutputPath,
                            rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken);
                    if (uniformXa is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = uniformXa; }
                    var rootXa = uniformXa is null ? await new DicRootXaRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken)
                        : null;
                    if (rootXa is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = rootXa.Hashes; }
                    else if (uniformXa is null)
                    {
                        var padding = await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                            rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken);
                        if (padding is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = padding; }
                        else
                        {
                            var fill = await new DicNumberedFillRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                                new InlineProgress<string>(AppendDicLog), cancellationToken);
                            if (fill is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = fill; }
                        }
                    }
                }
            }

            if (rebuiltHashesMatch == false && !_referenceVerifiedIsoMetadataMatches && sourceFolderAvailable)
            {
                var exactFit = await new DicJolietExactFitRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                    matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                if (exactFit is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = exactFit; }
                if (rebuiltHashesMatch == false)
                {
                    var joint = await new DicJolietPathTableTerminatorRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (joint is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = joint; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var pathTableOrder = await new DicJolietPathTableOrderingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (pathTableOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = pathTableOrder; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var pairedLayout = await new DicJolietPairedLayoutRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (pairedLayout is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = pairedLayout; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var accentOrder = await new DicJolietAccentOrderingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (accentOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = accentOrder; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var primaryOrder = await new DicJolietPrimaryOrderRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (primaryOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = primaryOrder; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var padusOrder = await new DicJolietPadusOrderingRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (padusOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = padusOrder; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var childTables = await new DicPrimaryChildPathTableRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken);
                    if (childTables is not null) return true;
                    var packed = await new DicJolietPackedOrderRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, rebuiltImageHashes ?? baselineHashes, progress, cancellationToken,
                        forceMatchedJolietNames);
                    if (packed is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = packed; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var aliasOrder = await new DicLoggedAliasOrderRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, progress, cancellationToken);
                    if (aliasOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = aliasOrder; }
                }
                if (rebuiltHashesMatch == false)
                {
                    var localOrder = await new DicMultibyteAliasOrderRecoveryService().TryRecoverAsync(inspection, result.OutputPath,
                        matches, sourceDirectory, defaultJolietUpdate, progress, cancellationToken);
                    if (localOrder is not null) { rebuiltHashesMatch = true; rebuiltImageHashes = localOrder; }
                }
            }
            rebuiltHashesMatch = await TryTestDicCurrentLayoutRecoveryAsync(
                inspection,
                result,
                defaultJolietUpdate,
                forceMatchedJolietNames,
                rebuiltHashesMatch,
                cancellationToken,
                rebuiltImageHashes);


        return rebuiltHashesMatch;
    }
    private bool LogDicExpectedHashComparison(string prefix,SkeletonInspectionResult i,HashCalculationResult h)
    {
        bool match = DicTargetVerification.MatchesSize(i, h) && DicTargetVerification.MatchesHashes(i, h);
        AppendDicLog(prefix+": size and supplied hashes "+(match?"MATCH":"DIFFER"));return match;
    }
    private sealed class InlineProgress<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
    private async Task<bool?> TryTestDicCurrentLayoutRecoveryAsync(
        SkeletonInspectionResult inspection, SkeletonResurrectionResult result,
        DicJolietNameUpdateResult defaultJolietUpdate, bool forceMatchedJolietNames,
        bool? rebuiltHashesMatch, CancellationToken cancellationToken,
        HashCalculationResult? rebuiltImageHashes = null)
    {
        if (result.MissingEntries > 0 || rebuiltHashesMatch != false || !DicTargetVerification.HasExpectedHashes(inspection))
            return rebuiltHashesMatch;
        DicCeQuadratFooterPreviews footers;
        try
        {
            footers = await _dicDonorImageService.PreviewCeQuadratFooterLayoutsAsync(
                inspection, result.OutputPath, _donorImagePath, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException)
        {
            // An unsupported footer geometry must not suppress independent metadata candidates.
            AppendDicLog("CEQUADRAT FOOTER: unavailable; continuing other recovery stages: " + ex.Message);
            footers = new(false, [new(null, "unchanged footer", [])], []);
        }
        foreach (string warning in footers.Warnings) AppendDicLog("CEQUADRAT FOOTER: " + warning);
        var rawErrorPatches = DicRawErrorRecoveryService.PreviewCapturedSectorPatches(inspection, result.OutputPath, cancellationToken);
        long? impossibleModeLba = DicJolietSearchFeasibility.FindMissingBlockIndicator(inspection, result.OutputPath,
            rawErrorPatches.Concat(footers.Candidates.SelectMany(f => f.Patches)), cancellationToken);
        if (impossibleModeLba is long blockedLba)
        {
            AppendDicLog($"JOLIET VARIATIONS SKIPPED: EccEdc requires upper Mode-byte Block Indicators at LBA {blockedLba}, " +
                "but the rebuilt frame is canonical and no available raw capture/header or footer candidate supplies those bits. " +
                "Joliet naming/layout variations cannot repair this independent raw-sector mismatch. Exact raw evidence or a supported raw-sector recovery is required; output remains unverified.");
            return false;
        }
        AppendDicLog(footers.Eligible
            ? $"CEQUADRAT FOOTER: Detected eligible CeQuadrat/WinOnCD mastering; {footers.Candidates.Count - 1} safe footer layout(s). Testing the current Joliet layout first."
            : "CEQUADRAT FOOTER: No applicable missing-footer layouts; Joliet candidates can still be combined with matching file-tail recipes.");
        ImageCrc32Patches? crcScreen = null;
        uint? expectedCrc = null;
        if (uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint parsedCrc))
        {
            expectedCrc = parsedCrc;
            if (rebuiltImageHashes?.Hashes.ContainsKey("CRC32") != true)
                rebuiltImageHashes = await _hashCalculationService.CalculateAsync(result.OutputPath,
                    new HashCalculationOptions(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new ImageCrc32Patches(new FileInfo(result.OutputPath).Length,
                Convert.ToUInt32(rebuiltImageHashes.Hashes["CRC32"], 16));
        }
        var progress = _donorProgress;
        var testedCandidates = new HashSet<string>(StringComparer.Ordinal);
        if (await _dicRoxioPathTableRecovery.TryRecoverAsync(inspection, _dicMatches, result.OutputPath,
                rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken) is not null)
            return true;
        // File-tail recovery does not require a different Joliet layout. Try it
        // against the current metadata before asking to broaden the search.
        {
            var current = new DicJolietMetadataPreview(new(true, 0, 0, 0, "current Joliet", Array.Empty<string>()), Array.Empty<ImageBytePatch>());
            if (await TryVerifyDicCombinedMetadataAsync(inspection, result.OutputPath, current,
                footers.Candidates, crcScreen, expectedCrc,
                "current Joliet layout", progress, cancellationToken, rebuiltImageHashes, rawErrorPatches, testedCandidates)) return true;
            var zeroBodies = DicRawErrorRecoveryService.PreviewLoggedZeroBodyPatches(inspection, result.OutputPath, cancellationToken);
            if (zeroBodies.Count > 0 && DicCombinedMetadata.TryCombine(rawErrorPatches, zeroBodies, out var zeroWithCaptures) &&
                await TryVerifyDicCombinedMetadataAsync(inspection, result.OutputPath, current,
                    footers.Candidates, crcScreen, expectedCrc, "current Joliet layout + logged bad zero bodies",
                    progress, cancellationToken, rebuiltImageHashes, zeroWithCaptures, testedCandidates)) return true;
        }
        if (_referenceVerifiedIsoMetadataMatches)
        {
            AppendDicLog("JOLIET VARIATIONS SKIPPED: Complete reference comparison proves ISO9660/Joliet descriptors, directory sectors and every declared path-table copy already match. Current-layout recovery did not match the target; remaining differences require other evidence or recovery rules. Reference bytes are not repair inputs.");
            return false;
        }
        // Retain the earlier evidence-selected single-policy routes. Only the
        // unresolved combination reaches this bounded composition fallback.
        if (!string.IsNullOrWhiteSpace(_sourceDirectory) && Directory.Exists(_sourceDirectory))
        {
            rebuiltImageHashes ??= await _hashCalculationService.CalculateAsync(result.OutputPath,
                new(), cancellationToken: cancellationToken);
            var stemTableLayout = await new DicJolietStemTableLayoutRecoveryService().TryRecoverAsync(inspection,
                result.OutputPath, _dicMatches, _sourceDirectory, defaultJolietUpdate,
                rebuiltImageHashes, new InlineProgress<string>(AppendDicLog), cancellationToken);
            if (stemTableLayout is not null) return true;
        }
        AppendDicLog("DIC RECOVERY: Supported current-layout repairs did not match every target hash. Joliet variation fallback has been removed; output remains unverified.");
        return false;
    }

    private async Task<bool> TryVerifyDicCombinedMetadataAsync(SkeletonInspectionResult inspection,
        string output, DicJolietMetadataPreview joliet, IReadOnlyList<DicCeQuadratFooterPreview> footers,
        ImageCrc32Patches? crcScreen, uint? expectedCrc, string description,
        IProgress<DicDonorProgress> progress, CancellationToken token, HashCalculationResult? baselineHashes = null,
        IReadOnlyList<ImageBytePatch>? rawErrorPatches = null, HashSet<string>? testedCandidates = null)
    {
        foreach (var footer in footers)
        {
            token.ThrowIfCancellationRequested();
            if (!DicCombinedMetadata.TryCombine(joliet.Patches, footer.Patches, out var patches))
            {
                AppendDicLog($"JOLIET/FOOTER: Skipped overlapping metadata for {footer.Description}."); continue;
            }
            if (rawErrorPatches is { Count: > 0 } && !DicCombinedMetadata.TryCombine(patches, rawErrorPatches, out patches))
            {
                AppendDicLog("JOLIET/FOOTER: Skipped a layout conflicting with an error-log capture."); continue;
            }
            var metadataBase = patches;
            var neroVariants = crcScreen is null ? Array.Empty<ImageBytePatch>() :
                SkeletonResurrectionService.PreviewDicNeroSystemAreaPatches(inspection, output, patches, crcScreen, token);
            foreach (var nero in neroVariants.Cast<ImageBytePatch?>().DefaultIfEmpty())
            {
                patches = metadataBase;
                if (nero is not null && !DicCombinedMetadata.TryCombine(patches, [nero], out patches)) continue;
                if (testedCandidates is not null && !testedCandidates.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                string name = $"{description} + {footer.Description}";
                if (crcScreen is not null)
                {
                    bool prefixMatches = await crcScreen.MatchesPrefixAsync(output, expectedCrc!.Value,
                        joliet.Patches, patches, token);
                    uint crc = crcScreen.Calculate(patches);
                    AppendDicLog($"JOLIET/FOOTER: {name}: CRC32 {crc:x8} from {patches.Count} changed sector(s).");
                if (!prefixMatches)
                {
                        var bridgeReplay = await new DicCeQuadratBridgeReplayRecoveryService().TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (bridgeReplay is not null) return true;
                        var alignment = await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches);
                        if (alignment is not null) return true;
                        var visibility = await _dicDirectoryVisibilityRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (visibility is not null) return true;
                        var residue = await _dicIdentifierPaddingRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (residue is not null) return true;
                        var parentTime = await _dicParentTimeRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (parentTime is not null) return true;
                        var padding = await _dicZeroPaddingRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (padding is not null) return true;
                        var eof = await _dicEofSlackRecovery.TryRecoverAsync(inspection, _dicMatches, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (eof is not null) return true;
                        var roxioTable = await _dicRoxioPathTableRecovery.TryRecoverAsync(inspection, _dicMatches, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (roxioTable is not null) return true;
                        var rootIdentifier = await _dicRootPathTableRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (rootIdentifier is not null) return true;
                        var uniformXa = await _dicUniformXaRecovery.TryRecoverAsync(inspection, output,
                            baselineHashes, new InlineProgress<string>(AppendDicLog), token, patches, crcScreen);
                        if (uniformXa is not null) return true;
                        continue;
                    }
                }
                string candidate = output + $".{Guid.NewGuid():N}.combined-metadata-candidate";
                try
                {
                    await _dicLogImportService.MaterializeJolietPreviewAsync(output, candidate,
                        new(joliet.Update, patches), progress, token);
                    var hashes = await _hashCalculationService.CalculateAsync(candidate,
                        new HashCalculationOptions(Crc32: !string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32),
                            Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5), Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)),
                        cancellationToken: token);
                    if (!LogDicExpectedHashComparison("JOLIET/FOOTER", inspection, hashes)) continue;
                    token.ThrowIfCancellationRequested();
                    File.Move(candidate, output, true);
                    AppendDicLog($"JOLIET/FOOTER: BYTE-EXACT match confirmed using {name}. The verified candidate replaced the rebuilt BIN.");
                    return true;
                }
                finally { TryDeleteDicJolietOrderingCandidate(candidate); }
            }
        }
        return false;
    }

    private static void TryDeleteDicJolietOrderingCandidate(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Candidate cleanup must not hide the rebuild or verification result.
        }
    }
}
