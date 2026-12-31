using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;
using Avalonia.Threading;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DumpToolbox.Core;

namespace DumpToolbox;

public partial class MainWindow
{
    private async void DicResurrectButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_dicCts is not null || _dicInspection is null)
            return;

        SkeletonInspectionResult inspection = _dicInspection;
        bool rebuildCompleted = false;
        string? ambiguityCandidatePath = null;
        try
        {
            int donorRequirementCount = inspection.DonorRequirements?.Count(requirement => requirement.BlocksResurrection) ?? 0;
            if (donorRequirementCount > 0 && !_dicDonorRequirementsSatisfied)
            {
                if (DicDuplicateRecordSourceRecoveryService.CanAttempt(inspection, _dicMatches, DicSourceFolderBox.Text?.Trim() ?? ""))
                    AppendDicLog("DIC DUPLICATE RECORDS: Complete ordinary-file candidates are available. The rebuild will be accepted only if its size and every supplied target hash match.");
                else
                {
                    await ShowMessageAsync(
                        "DumpToolbox — DIC — additional source evidence required",
                        inspection.DonorRequirements!.Where(d => d.BlocksResurrection).All(d => d.Reason == "duplicate non-associated ISO pathname")
                            ? "A complete, bounded set of ordinary-file candidates could not be prepared for the duplicate ISO records. Supply all file versions and CRC32 plus MD5 or SHA-1 target evidence, or scan an exact same-disc ISO/BIN donor."
                            : $"Resurrection cannot continue because {donorRequirementCount:N0} on-disc ISO 9660 byte region(s) are still unavailable from ordinary extracted files. Scan an exact same-disc ISO/BIN donor first; only those unavailable regions will be restored from it.");
                    AppendDicLog($"ERROR: Resurrect blocked: {donorRequirementCount:N0} ISO 9660 payload region(s) still need source evidence.");
                    return;
                }
            }

            string output = DicOutputBox.Text?.Trim() ?? string.Empty;
            bool allowMissing = DicAllowMissingCheckBox.IsChecked == true;
            DicProgressBar.Value = 0;
            DicProgressText.Text = "Preparing...";
            AppendDicLog($"Rebuilding DIC image to: {output}");
            AppendDicLog(allowMissing
                ? "Partial DIC recovery enabled: newly found payloads will be committed to the cumulative working BIN and remaining payloads stay skeletonized."
                : "Complete DIC recovery required: all not-yet-applied payloads must be available before this rebuild.");

            _dicCts = new CancellationTokenSource();
            SetDicRunning(true);

            DicAmbiguousSourceRecoveryResult? ambiguityRecovery = null;
            // The service also checks metadata-only ambiguities (such as Windows-
            // trimmed trailing dots), even when every payload is already matched.
            if (Directory.Exists(DicSourceFolderBox.Text?.Trim()))
            {
                var ambiguityProgress = new Progress<string>(message =>
                {
                    AppendDicLog(message);
                    DicProgressText.Text = message;
                    SetWindowStatus("DIC — resolving ambiguous source files");
                });
                ambiguityRecovery = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(
                    inspection, _dicMatches, DicSourceFolderBox.Text!.Trim(),
                    DicForceMatchedJolietNamesCheckBox.IsChecked == true, ambiguityProgress, _dicCts.Token);
                if (ambiguityRecovery is not null)
                {
                    ambiguityCandidatePath = ambiguityRecovery.VerifiedImagePath;
                    foreach (var pair in ambiguityRecovery.Matches) _dicMatches[pair.Key] = pair.Value;
                }
            }

            // Reapply supplementary/Joliet metadata from all persisted/current Joliet
            // source matches before the payload pass.
            DicJolietNameUpdateResult jolietUpdate = ambiguityRecovery?.JolietUpdate ?? await _dicLogImportService.ApplyMatchedJolietNamesAsync(
                inspection,
                _dicMatches,
                DicSourceFolderBox.Text?.Trim() ?? string.Empty,
                DicForceMatchedJolietNamesCheckBox.IsChecked == true,
                _dicCts.Token);
            if (jolietUpdate.Updated)
                AppendDicLog($"Joliet metadata prepared from matched source names before resurrection: {jolietUpdate.SourcePathsUsed:N0} source pathname(s).");
            foreach (string warning in jolietUpdate.Warnings)
                AppendDicLog("JOLIET: " + warning);

            var stopwatch = Stopwatch.StartNew();
            var progress = new Progress<SkeletonResurrectionProgress>(p =>
            {
                DicProgressBar.Value = p.Fraction * 100;
                DicProgressText.Text = $"{p.Fraction:P0}  {p.Message}";
                SetWindowStatus($"DIC — {p.Message}");

                if (!string.IsNullOrWhiteSpace(p.EntryPath) &&
                    _dicNodes.TryGetValue(p.EntryPath, out SkeletonTreeNode? node))
                {
                    if (p.Kind == SkeletonResurrectionEventKind.RestoringEntry)
                        node.Status = "…";
                    else if (p.Kind == SkeletonResurrectionEventKind.EntryRestored)
                        node.Status = "✓R";
                }
            });
            var activity = new Progress<string>(AppendDicLog);

            Dictionary<string, SkeletonSourceMatch> activeMatches = _dicMatches
                .Where(pair => !_dicAppliedEntries.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            string[] newlyApplied = activeMatches.Keys.ToArray();
            SkeletonResurrectionResult result;
            if (ambiguityRecovery is not null)
            {
                string destination = Path.GetFullPath(output);
                if (destination.Equals(Path.GetFullPath(inspection.SkeletonPath), StringComparison.OrdinalIgnoreCase) ||
                    destination.Equals(Path.GetFullPath(inspection.EffectiveSkeletonPath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Choose an output filename different from the working skeleton.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                _dicCts.Token.ThrowIfCancellationRequested();
                File.Move(ambiguityRecovery.VerifiedImagePath, destination, true);
                result = new(destination, activeMatches.Count, 0, new FileInfo(destination).Length);
            }
            else result = await _skeletonService.ResurrectAsync(
                inspection,
                activeMatches,
                output,
                allowMissing,
                progress,
                activity,
                _dicCts.Token,
                ResolveEofSlackAmbiguityAsync);
            rebuildCompleted = true;

            foreach (string path in newlyApplied)
                _dicAppliedEntries.Add(path);

            if (_dicState is not null)
                _dicState.LastOutputPath = result.OutputPath;

            // The new output becomes the cumulative base image. Entries already
            // committed to it no longer require their original source file on future
            // sessions/folder scans.
            IReadOnlyList<SkeletonContentEntry> adjustedEntries = inspection.Entries
                .Select(entry => _dicAppliedEntries.Contains(entry.Path)
                    ? entry with { RequiresSource = false }
                    : entry)
                .ToArray();
            _dicInspection = inspection with { SkeletonPath = result.OutputPath, Entries = adjustedEntries };

            // Keep old source references in the state as a fallback in case the
            // cumulative BIN is later moved/deleted. Future rebuilds ignore matches
            // whose entries are already present in the working BIN.
            await PersistDicStateAsync(_dicCts.Token);

            stopwatch.Stop();
            MarkDicMissingStatuses();
            DicProgressBar.Value = 100;
            DicProgressText.Text = $"Complete — {_dicAppliedEntries.Count:N0} cumulatively applied";
            AppendDicLog($"Complete in {stopwatch.Elapsed}. This pass restored/satisfied {result.RestoredEntries:N0} entries; {result.MissingEntries:N0} remain missing.");
            AppendDicLog($"Cumulative working BIN: {result.OutputPath} ({result.OutputBytes:N0} bytes). {_dicAppliedEntries.Count:N0} file payload(s) are now permanently carried forward by that image.");

            bool? rebuiltHashesMatch = null;
            HashCalculationResult? rebuiltImageHashes = null;
            if (DicTargetVerification.HasExpectedHashes(inspection))
            {
                AppendDicLog(result.MissingEntries == 0
                    ? "DIC VERIFY: rebuild completed with all required payloads present; calculating the original whole-image hashes."
                    : $"DIC VERIFY: rebuild completed with {result.MissingEntries:N0} payload(s) still reported missing; calculating whole-image hashes anyway because the DIC hashes are the final exactness authority.");
                var verifyOptions = new HashCalculationOptions(
                    Crc32: !string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32),
                    Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                    Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1));
                HashCalculationResult imageHashes = await _hashCalculationService.CalculateAsync(
                    result.OutputPath,
                    verifyOptions,
                    cancellationToken: _dicCts.Token);
                rebuiltImageHashes = imageHashes;

                bool allHashesMatch = LogDicExpectedHashComparison("DIC VERIFY", inspection, imageHashes);
                rebuiltHashesMatch = allHashesMatch;

                if (allHashesMatch)
                {
                    AppendDicLog("DIC VERIFY: BYTE-EXACT whole-image match confirmed.");
                }
                else
                {
                    long assumedBytes = _dicCoverageAudit
                        .Where(item => item.Kind == DicRecoveryCoverageKind.AssumedZero)
                        .Sum(item => item.ByteCount);
                    AppendDicLog(assumedBytes > 0
                        ? $"DIC VERIFY: whole-image hash differs. The coverage audit still contains {assumedBytes:N0} zero-assumed/unproven user-data byte(s); an exact same-disc donor may resolve those regions."
                        : "DIC VERIFY: whole-image hash differs even though the coverage audit has no remaining zero-assumed user-data bytes; inspect source matches and sector metadata.");
                }
            }

            var c2Sectors = DicPlextorC2RecoveryService.FindAffectedSectors(inspection);
            string? missingC2 = DicPlextorC2RecoveryService.GetMissingBitmapPath(inspection);
            if (missingC2 is not null)
            {
                string message = DicPlextorC2RecoveryService.MissingBitmapMessage(missingC2);
                AppendDicLog("ERROR: " + message);
                await ShowMessageAsync("DIC — Missing C2 file", message);
            }
            if (c2Sectors.Count > 0 && missingC2 is null && result.MissingEntries == 0 &&
                await ShowConfirmationAsync("DIC — Logged sector error",
                    "Create both versions: one with the logged error and one corrected?\n\n" +
                    "The error version must match all target hashes.",
                    "Create both"))
            {
                var c2Hashes = await new DicPlextorC2RecoveryService().TryCreateVersionsAsync(
                    inspection, result.OutputPath, new Progress<string>(AppendDicLog), _dicCts.Token,
                    _dicState?.LastDonorImagePath);
                if (c2Hashes is not null)
                {
                    rebuiltImageHashes = c2Hashes;
                    rebuiltHashesMatch = LogDicExpectedHashComparison("DIC C2 VERIFY", inspection, c2Hashes);
                }
            }

            if (rebuiltImageHashes is not null && rebuiltHashesMatch == false)
                rebuiltHashesMatch = await new DicRebuildRecoveryService().TryRecoverAsync(
                    inspection, result, _dicMatches, DicSourceFolderBox.Text?.Trim() ?? string.Empty,
                    jolietUpdate, DicForceMatchedJolietNamesCheckBox.IsChecked == true, rebuiltImageHashes,
                    new Progress<string>(AppendDicLog),
                    new Progress<DicDonorProgress>(p => { DicProgressBar.Value = p.Fraction * 100; DicProgressText.Text = p.Message; }),
                    _dicState?.LastDonorImagePath, _dicCts.Token,
                    companionStampPaths: string.IsNullOrWhiteSpace(DicCompanionStampBox.Text)
                        ? null : new[] { DicCompanionStampBox.Text.Trim() });

            await TryTestDicDonorJolietPaddingAsync(
                inspection,
                result,
                rebuiltHashesMatch,
                _dicCts.Token);

            DicOutputBox.Text = _skeletonService.SuggestOutputPath(_dicInspection);
            SetWindowStatus();
        }
        catch (OperationCanceledException)
        {
            AppendDicLog(rebuildCompleted
                ? "DIC candidate verification cancelled. Temporary candidates were removed and the completed rebuilt BIN was left unchanged."
                : "DIC rebuild cancelled. Partial output removed; saved recovery state was not advanced.");
            DicProgressText.Text = "Cancelled";
            SetWindowStatus();
        }
        catch (Exception ex)
        {
            AppendDicLog($"ERROR: {ex.Message}");
            DicProgressText.Text = "Error";
            SetWindowStatus();
            await ShowMessageAsync("DumpToolbox — DIC", ex.Message);
        }
        finally
        {
            if (ambiguityCandidatePath is not null) TryDeleteDicJolietPaddingCandidate(ambiguityCandidatePath);
            _dicCts?.Dispose();
            _dicCts = null;
            SetDicRunning(false);
            UpdateDicActionButtons();
        }
    }

    private async void DicClearStateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_dicCts is not null || string.IsNullOrWhiteSpace(_dicStatePath))
            return;

        try
        {
            _dicRecoveryStateService.Clear(_dicStatePath);
            _dicMatches.Clear();
            _dicAppliedEntries.Clear();
            if (_dicState is not null)
            {
                _dicState.Matches.Clear();
                _dicState.AppliedEntries.Clear();
                _dicState.LastOutputPath = null;
                _dicState.LastDonorImagePath = null;
                _dicState.DonorRequirementsSatisfied = false;
                _dicState.TestDonorJolietPadding = false;
                _dicState.DonorJolietPaddingApplied = false;
                _dicState.DonorJolietPaddingSourcePath = null;
                _dicState.DonorJolietPaddingRecords.Clear();
            }
            _dicDonorRequirementsSatisfied = false;
            DicDonorImageBox.Text = string.Empty;
            ResetDicMatchStatuses();
            MarkDicMissingStatuses();
            AppendDicLog("Persistent DIC recovery state cleared. Reload the DIC logs to regenerate a pristine synthetic skeleton if the current session had already resumed from a cumulative rebuilt BIN.");
            DicProgressText.Text = "Saved matches cleared";
            UpdateDicActionButtons();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("DumpToolbox — DIC", ex.Message);
        }
    }

    private void DicCancelButton_Click(object? sender, RoutedEventArgs e) => _dicCts?.Cancel();

    private int CountQueuedDicMatches()
    {
        if (_dicInspection is null)
            return 0;

        var requiredPaths = _dicInspection.Entries
            .Where(IsRequiredDicSourceEntry)
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _dicMatches.Keys.Count(path =>
            requiredPaths.Contains(path) && !_dicAppliedEntries.Contains(path));
    }

    private int MergeDicMatches(IReadOnlyDictionary<string, SkeletonSourceMatch> newMatches)
    {
        int added = 0;
        foreach ((string path, SkeletonSourceMatch match) in newMatches)
        {
            if (!_dicMatches.TryGetValue(path, out SkeletonSourceMatch? existing))
            {
                // Applied entries no longer need payload data, but retaining their
                // source identity is still useful for rebuilding otherwise-unlogged
                // Joliet metadata after a restart.
                _dicMatches[path] = match;
                bool requiresPayload = _dicInspection?.Entries.Any(entry =>
                    entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                    IsRequiredDicSourceEntry(entry)) == true;
                if (requiresPayload && !_dicAppliedEntries.Contains(path))
                    added++;
                continue;
            }

            bool incomingHasJolietIdentity = match.MatchMethod.Contains("Joliet", StringComparison.OrdinalIgnoreCase);
            bool existingHasJolietIdentity = existing.MatchMethod.Contains("Joliet", StringComparison.OrdinalIgnoreCase);
            if (incomingHasJolietIdentity && !existingHasJolietIdentity)
                _dicMatches[path] = match;
        }
        return added;
    }

    private async Task PersistDicStateAsync(CancellationToken cancellationToken)
    {
        if (_dicState is null || string.IsNullOrWhiteSpace(_dicStatePath))
            return;

        _dicState.DonorRequirementsSatisfied = _dicDonorRequirementsSatisfied;
        await _dicRecoveryStateService.SaveAsync(
            _dicStatePath,
            _dicState,
            _dicMatches,
            _dicAppliedEntries,
            cancellationToken);
    }

}
