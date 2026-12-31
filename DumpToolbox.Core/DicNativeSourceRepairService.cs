namespace DumpToolbox.Core;

/// <summary>Shared native-log repairs for immutable raw sources. Only a complete
/// target match is returned; callers own the returned temporary copy.</summary>
internal static class DicNativeSourceRepairService
{
    internal static async Task<HashCalculationResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection, string sourcePath, string cacheRoot,
        IProgress<string>? progress, CancellationToken token, bool recreateC2 = false)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorCount < 0 ||
            inspection.SectorCount > long.MaxValue / 2352) return null;
        long size = inspection.SectorCount * 2352;
        var sourceInfo = new FileInfo(sourcePath);
        long sourceSize = sourceInfo.Length; DateTime sourceStamp = sourceInfo.LastWriteTimeUtc;
        if (inspection.SectorSize != 2352 || inspection.BaseLba != 0 ||
            sourceSize < size || sourceSize % 2352 != 0 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;

        bool Match(HashCalculationResult h) => h.FileLength == size &&
            h.Hashes["CRC32"].Equals(inspection.ExpectedImageCrc32, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) || h.Hashes["MD5"].Equals(inspection.ExpectedImageMd5, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) || h.Hashes["SHA-1"].Equals(inspection.ExpectedImageSha1, StringComparison.OrdinalIgnoreCase));

        var patches = new List<ImageBytePatch>();
        using (var input = File.OpenRead(sourcePath))
        {
            byte[] Read(long lba) { var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); return frame; }
            foreach (var pair in DicLogImportService.ReadFillEvidence(inspection, token))
            {
                token.ThrowIfCancellationRequested();
                if (pair.Key < 0 || pair.Key >= inspection.SectorCount ||
                    inspection.DicExactRawSectorOverrides?.ContainsKey(pair.Key) == true ||
                    inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(pair.Key) == true) continue;
                byte[] original = Read(pair.Key), frame = original.ToArray();
                int user = PayloadOffset(frame);
                if (user < 0) continue; // Preserve audio, Form 2 and unclassified frames.
                for (int b = 0; b < Math.Min(2048, Math.Min(pair.Value.Known.Length, pair.Value.Data.Length)); b++)
                    if (pair.Value.Known[b]) frame[user + b] = pair.Value.Data[b];
                if (frame.AsSpan().SequenceEqual(original)) continue;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame,
                    inspection.DicMode2Form1QFaultLbas?.Contains(pair.Key) == true);
                patches.Add(new(pair.Key * 2352, original, frame));
            }
            foreach (var pair in inspection.DicExactRawSectorOverrides ?? new Dictionary<long, byte[]>())
            {
                token.ThrowIfCancellationRequested();
                if (pair.Key < 0 || pair.Key >= inspection.SectorCount || pair.Value.Length != 2352) continue;
                byte[] original = Read(pair.Key);
                if (!original.AsSpan().SequenceEqual(pair.Value)) patches.Add(new(pair.Key * 2352, original, pair.Value));
            }
        }
        // Donor scans should not duplicate a whole-track hash pass when captures
        // already agree and no independently logged fault needs recovery.
        if (sourceSize == size && patches.Count == 0 && !recreateC2 && !DicPrngSignatureRecoveryService.HasLoggedAddressPattern(inspection) &&
            (inspection.DicUnresolvedEccEdcMismatchLbas?.Count ?? 0) == 0 &&
            inspection.DicBlockIndicatorLbas.Count == 0 &&
            DicRawErrorRecoveryService.PreviewCapturedSectorPatches(inspection, sourcePath, token).Count == 0 &&
            DicNativeFramingRecovery.Apply(inspection, sourcePath, token, probeOnly: true) == 0) return null;

        Directory.CreateDirectory(cacheRoot);
        string trial = Path.Combine(cacheRoot, $"verified-logged-source-{Guid.NewGuid():N}.bin");
        bool retained = false;
        try
        {
            progress?.Report($"DIC SOURCE: Testing shared native-log repairs with {patches.Count:N0} captured sector change(s); every supplied target hash is required.");
            if (sourceSize != size)
                progress?.Report($"DIC SOURCE: The source has {(sourceSize - size) / 2352:N0} extra raw sector(s). Testing the logged {inspection.SectorCount:N0}-sector boundary on a copy, together with captured error sectors; the source is unchanged.");
            using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var output = new FileStream(trial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024]; long remaining = size;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested(); int request = (int)Math.Min(buffer.Length, remaining);
                    int read = await input.ReadAsync(buffer.AsMemory(0, request), token);
                    if (read == 0) throw new EndOfStreamException("Source ended before the logged track boundary");
                    await output.WriteAsync(buffer.AsMemory(0, read), token); remaining -= read;
                }
            }
            using (var raw = File.OpenWrite(trial))
                foreach (var patch in patches) { token.ThrowIfCancellationRequested(); raw.Position = patch.Offset; raw.Write(patch.Replacement); }
            var captureTrial = new Dictionary<long, byte[]>();
            foreach (string log in (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p)))
                foreach (var capture in DicRawErrorRecoveryService.ReadCaptures(log, token))
                    if (capture.Key >= 0 && capture.Key < inspection.SectorCount && captureTrial.Count < 4096 && inspection.DicExactRawSectorOverrides?.ContainsKey(capture.Key) != true)
                        captureTrial[capture.Key] = capture.Value;
            var beforeCaptures = new Dictionary<long, byte[]>();
            SkeletonInspectionResult framing = inspection;
            if (captureTrial.Count > 0)
            {
                progress?.Report($"DIC SOURCE: Testing {captureTrial.Count:N0} complete error-log sector capture(s) together with the logged track boundary before other repairs.");
                using var raw = new FileStream(trial, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                foreach (var capture in captureTrial)
                {
                    token.ThrowIfCancellationRequested(); var before = new byte[2352]; raw.Position = capture.Key * 2352; raw.ReadExactly(before);
                    beforeCaptures[capture.Key] = before; raw.Position = capture.Key * 2352; raw.Write(capture.Value);
                }
                var protectedFrames = new Dictionary<long, byte[]>(inspection.DicExactRawSectorOverrides ?? new Dictionary<long, byte[]>());
                foreach (var capture in captureTrial) protectedFrames[capture.Key] = capture.Value;
                framing = inspection with { DicExactRawSectorOverrides = protectedFrames };
            }
            int reframed = DicNativeFramingRecovery.Apply(framing, trial, token);
            if (reframed > 0) progress?.Report($"DIC SOURCE: Applied logged MSF, Mode, XA and EDC/ECC framing to {reframed:N0} speculative sector(s); checking every supplied target hash.");
            var hashService = new HashCalculationService();
            var hashes = await hashService.CalculateAsync(trial, new(), cancellationToken: token);
            if (!Match(hashes) && beforeCaptures.Count > 0)
            {
                // A mainError dump can describe an intermediate failed read.
                // Keep the source/native-framing candidate as an independent fallback.
                progress?.Report("DIC SOURCE: The complete error-capture candidate did not match every target hash; checking the retained source bytes with native framing.");
                using (var raw = File.OpenWrite(trial)) foreach (var before in beforeCaptures)
                { token.ThrowIfCancellationRequested(); raw.Position = before.Key * 2352; raw.Write(before.Value); }
                DicNativeFramingRecovery.Apply(inspection, trial, token);
                hashes = await hashService.CalculateAsync(trial, new(), cancellationToken: token);
            }
            if (!Match(hashes)) hashes = await new DicMode1XaMetadataRecoveryService().TryRecoverAsync(inspection, trial, sourcePath, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) hashes = await new DicPrngSignatureRecoveryService().TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) hashes = await new DicRawErrorRecoveryService { SourceCoversTrackPayload = true }.TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) hashes = await DicRotatedBlankRunoutRecoveryService.TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) hashes = await new DicScrambledRunoutRecoveryService { PreserveSourcePayload = true }.TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) hashes = await DicPartialStereoRunoutRecoveryService.TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            long last = inspection.SectorCount - 1;
            bool LoggedFault(long lba) => inspection.DicBlockIndicatorLbas.Contains(lba) ||
                inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true;
            if (!Match(hashes) && inspection.SectorCount >= 19 && LoggedFault(last) && LoggedFault(last - 1) &&
                inspection.DicExactRawSectorOverrides?.ContainsKey(last) != true &&
                inspection.DicExactRawSectorOverrides?.ContainsKey(last - 1) != true)
            {
                int rawMode;
                using (var input = File.OpenRead(trial)) { input.Position = last * 2352 + 15; rawMode = input.ReadByte() & 3; }
                if (rawMode is 1 or 2 && await Iso2BinService.TryMatchScrambledRunoutAsync(trial, inspection.SectorCount,
                    rawMode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1,
                    new HashTarget(size, Convert.ToUInt32(inspection.ExpectedImageCrc32, 16), inspection.ExpectedImageMd5,
                        Sha1: inspection.ExpectedImageSha1), progress, token, retainedLoggedFraming: true))
                    hashes = await hashService.CalculateAsync(trial, new(), cancellationToken: token);
            }
            if (!Match(hashes)) hashes = await new DicMode1PayloadXorOverheadRecoveryService().TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes) && recreateC2)
            {
                string? missing = DicPlextorC2RecoveryService.GetMissingBitmapPath(inspection);
                if (missing is not null) progress?.Report(DicPlextorC2RecoveryService.MissingBitmapMessage(missing));
                else hashes = await new DicPlextorC2RecoveryService().TryCreateVersionsAsync(inspection, trial, progress, token) ?? hashes;
            }
            if (!Match(hashes)) hashes = await new DicPostVolumeReplayRecoveryService().TryRecoverAsync(inspection, trial, hashes, progress, token) ?? hashes;
            if (!Match(hashes)) return null;
            if (new FileInfo(sourcePath).Length != sourceSize || File.GetLastWriteTimeUtc(sourcePath) != sourceStamp)
            { progress?.Report("DIC SOURCE: Source changed during verification; the speculative repair was discarded."); return null; }
            token.ThrowIfCancellationRequested();
            retained = true;
            progress?.Report("DIC SOURCE: Shared native-log repairs matched size and every supplied target hash; the original source is unchanged.");
            return hashes with { FilePath = trial };
        }
        finally { if (!retained && File.Exists(trial)) File.Delete(trial); }
    }

    internal static int PayloadOffset(byte[] frame)
    {
        if (!frame.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern)) return -1;
        return (frame[15] & 0x1f) switch { 1 => 16, 2 when (frame[18] & 0x20) == 0 => 24, _ => -1 };
    }
}
