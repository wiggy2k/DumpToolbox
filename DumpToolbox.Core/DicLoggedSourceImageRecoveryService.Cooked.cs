namespace DumpToolbox.Core;

public sealed partial class DicLoggedSourceImageRecoveryService
{
    // A cooked donor remains file evidence unless native logs and a supported
    // reconstruction produce a complete, independently hash-verified raw image.
    private static async Task<HashCalculationResult?> TryRecoverCookedSourceAsync(
        SkeletonInspectionResult inspection, string sourcePath, string cacheRoot,
        IProgress<string>? progress, CancellationToken token)
    {
        if (inspection.DicRawHeaderOverrides is not { } headers || inspection.SectorCount < 17) return null;
        bool signature = DicPrngSignatureRecoveryService.HasLoggedAddressPattern(inspection);
        bool ordinaryMode1 = (inspection.DicUnresolvedEccEdcMismatchLbas?.Count ?? 0) == 0 &&
            headers.Count == inspection.SectorCount && headers.All(p => p.Key >= 0 && p.Key < inspection.SectorCount &&
                p.Value.Length == 4 && p.Value[3] == 1);
        if (!signature && !ordinaryMode1) return null;
        var converter = new Iso2BinService();
        var source = await converter.InspectAsync(sourcePath, token).ConfigureAwait(false);
        if (source.IsRaw2352 || source.SectorCount != inspection.SectorCount) return null;
        Directory.CreateDirectory(cacheRoot);
        string candidate = Path.Combine(cacheRoot, $"verified-logged-cooked-{Guid.NewGuid():N}.bin");
        bool retained = false;
        try
        {
            progress?.Report("DIC SOURCE: Testing cooked payloads with native Mode 1 framing and logged captures; every target hash is required.");
            await converter.ConvertAsync(sourcePath, candidate, Iso2BinModeSelection.Mode1,
                cancellationToken: token, tryTargetProfiles: false).ConfigureAwait(false);
            using (var raw = new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var captures = DicLogImportService.ReadFillEvidence(inspection, token);
                // A complete EccEdc map also includes canonical headers. The new
                // conversion already has those; avoid a read/write SMB round trip
                // for every unchanged sector in the track.
                var addresses = captures.Keys.Concat(headers
                    .Where(p => !IsCanonicalMode1Header(p.Key, p.Value)).Select(p => p.Key))
                    .Concat(inspection.DicExactRawSectorOverrides?.Keys ?? []).Distinct().Order();
                foreach (long lba in addresses)
                {
                    token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= inspection.SectorCount) continue;
                    var frame = new byte[2352]; raw.Position = lba * 2352; raw.ReadExactly(frame);
                    if (captures.TryGetValue(lba, out var capture))
                        for (int n = 0; n < 2048; n++) if (capture.Known[n]) frame[16 + n] = capture.Data[n];
                    SkeletonResurrectionService.ApplyDicLoggedFramingOverrides(inspection, lba, frame);
                    if (frame[15] != 1) return null;
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);
                    if (inspection.DicExactRawSectorOverrides?.TryGetValue(lba, out var exact) == true)
                    {
                        if (exact.Length != 2352) return null;
                        frame = exact.ToArray();
                    }
                    raw.Position = lba * 2352; raw.Write(frame);
                }
            }
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token).ConfigureAwait(false);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || actual.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (actual.FileLength == inspection.SectorCount * 2352 && Match("CRC32", inspection.ExpectedImageCrc32) &&
                Match("MD5", inspection.ExpectedImageMd5) && Match("SHA-1", inspection.ExpectedImageSha1))
            {
                retained = true;
                progress?.Report("DIC SOURCE: Native framing and captures matched size and every target hash. Using the verified raw copy; the supplied ISO is unchanged.");
                return actual;
            }
            var xa = await new DicMode1XaMetadataRecoveryService().TryRecoverAsync(inspection, candidate,
                sourcePath, actual, progress, token).ConfigureAwait(false);
            if (xa is not null) { retained = true; return xa; }
            if (!signature) return null;
            var recovered = await new DicPrngSignatureRecoveryService().TryRecoverAsync(
                inspection, candidate, actual, progress, token).ConfigureAwait(false);
            if (recovered is null) return null;
            retained = true;
            progress?.Report("DIC SOURCE: Hidden-payload recovery matched size and every target hash. Using the verified raw copy; the supplied ISO is unchanged.");
            return recovered;
        }
        finally { if (!retained && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static bool IsCanonicalMode1Header(long lba, byte[] header)
    {
        if (header.Length is not (3 or 4)) return false;
        var canonical = new byte[16]; canonical[15] = 1;
        CdRawSectorCodec.WriteSectorAddress(lba, canonical);
        return header.AsSpan().SequenceEqual(canonical.AsSpan(12, header.Length));
    }
}
