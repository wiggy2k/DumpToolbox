using System.Globalization;

namespace DumpToolbox.Core;

public sealed class DicCeQuadratPaddingRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string path,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null, CancellationToken token = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null, bool finiteStartupWindows = false)
    {
        if (!uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (baseline?.Hashes.ContainsKey("CRC32") != true)
            baseline = await new HashCalculationService().CalculateAsync(path, new(Crc32:true, Md5:false, Sha1:false), cancellationToken:token);
        uint current = Convert.ToUInt32(baseline.Hashes["CRC32"], 16);
        if (current == expected && metadataPatches is not { Count: > 0 }) return null;
        var crc = new ImageCrc32Patches(new FileInfo(path).Length, current);
        var searches = new[] { DicCeQuadratRootPaddingSearch.Create(inspection, path, crc, current, token),
            DicCeQuadratRootPaddingSearch.Create(inspection, path, crc, current, token, primaryRoot: true) }.Where(s => s is not null);
        uint combined = crc.Calculate(metadataPatches ?? []);
        string candidate = path + "." + Guid.NewGuid().ToString("N") + ".cequadrat-padding-candidate";
        try
        {
            var lengthSearch = DicCeQuadratLengthPaddingSearch.Create(inspection, path, crc, metadataPatches ?? [], expected, token);
            var candidates = searches.SelectMany(search => search!.Find(metadataPatches ?? [], combined ^ expected, token))
                .Select(patches => (Patches: patches, Description: "directory alignment padding"));
            if (lengthSearch is not null) candidates = candidates.Concat(lengthSearch.Find(token)
                .Select(patches => (Patches: patches, Description: "shared identifier-length startup padding")));
            var localSearch = DicCeQuadratLengthPaddingSearch.Create(inspection, path, crc, metadataPatches ?? [], expected, token, directoryLocal: true);
            if (localSearch is not null) candidates = candidates.Concat(localSearch.Find(token)
                .Select(patches => (Patches: patches, Description: "directory-local identifier startup padding")));
            if (finiteStartupWindows && lengthSearch is not null)
            {
                // Provisional bounded buffer-lifetime candidates, not a formatter
                // fingerprint. One shared seed per eligible identifier length is
                // retained initially and for a power-of-two number of subsequent
                // physical occurrences. Remaining slots keep their generated zero.
                foreach (int reuses in new[] { 1, 2, 4, 8, 16, 32, 64, 128 })
                {
                    var finite = DicCeQuadratLengthPaddingSearch.Create(inspection, path, crc,
                        metadataPatches ?? [], expected, token, startupReuseLimit: reuses);
                    if (finite is not null) candidates = candidates.Concat(finite.Find(token)
                        .Select(patches => (Patches: patches, Description: $"shared identifier-length startup seed plus {reuses} physical reuses")));
                }
            }
            var marker = lengthSearch is null ? null : PreviewPostVolumeMarker(inspection, path, token);
            if (marker is not null && DicCombinedMetadata.TryCombine(metadataPatches ?? [], [marker], out var withMarker))
            {
                var markedSearch = DicCeQuadratLengthPaddingSearch.Create(inspection, path, crc, withMarker, expected, token);
                if (markedSearch is not null) candidates = candidates.Concat(markedSearch.Find(token)
                    .Select(patches => (Patches: patches, Description: "identifier startup padding and post-volume marker")));
            }
            foreach (var trial in candidates)
            {
                var patches = trial.Patches;
                if (crc.Calculate(patches) != expected) continue;
                await new DicLogImportService().MaterializeJolietPreviewAsync(path, candidate,
                    new(new(true,0,0,0,"CeQuadrat root alignment padding",[]), patches), cancellationToken:token);
                var hashes = await new HashCalculationService().CalculateAsync(candidate,
                    new(Crc32:true, Md5:!string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                        Sha1:!string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken:token);
                if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) ||
                    !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                token.ThrowIfCancellationRequested(); File.Move(candidate, path, true);
                progress?.Report($"CEQUADRAT: {trial.Description} recovered; every original whole-image hash matches.");
                return hashes with { FilePath = path };
                bool Matches(string algorithm, string? expectedHash) => string.IsNullOrWhiteSpace(expectedHash) ||
                    hashes.Hashes.TryGetValue(algorithm, out string? actual) && actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    internal static ImageBytePatch? PreviewPostVolumeMarker(SkeletonInspectionResult inspection, string path, CancellationToken token)
    {
        // Optional CeQuadrat closing marker immediately before a 150-sector
        // zero-payload tail. Geometry supplies the position; hashes prove the
        // hypothesis. Caller must establish CeQuadrat before testing it.
        if (inspection.SectorSize != 2352 || inspection.SectorCount <= 167) return null;
        long lba = inspection.BaseLba + inspection.SectorCount - 151;
        using var stream = File.OpenRead(path); var frame = new byte[2352];
        stream.Position = 16 * 2352; stream.ReadExactly(frame);
        int user = DicLogImportService.CeQuadratBridgePayloadOffset(frame); if (user < 0) return null;
        uint volume = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 80));
        if (volume != System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 84)) ||
            lba < volume || lba - volume > 512 || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
            inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
            inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
            inspection.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
                ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        if (evidence.TryGetValue(lba, out var logged) && Enumerable.Range(0, 2048).Any(n => logged.Known[n] && logged.Data[n] != 0x11)) return null;
        stream.Position = (lba - inspection.BaseLba) * 2352; stream.ReadExactly(frame);
        user = DicLogImportService.CeQuadratBridgePayloadOffset(frame);
        if (user < 0 || frame.AsSpan(user, 2048).ContainsAnyExcept((byte)0)) return null;
        var original = (byte[])frame.Clone();
        for (int n = 0; n < 150; n++)
        {
            token.ThrowIfCancellationRequested(); stream.ReadExactly(frame);
            int tailUser = DicLogImportService.CeQuadratBridgePayloadOffset(frame);
            if (tailUser < 0 || frame.AsSpan(tailUser, 2048).ContainsAnyExcept((byte)0)) return null;
        }
        var replacement = (byte[])original.Clone(); replacement.AsSpan(user, 2048).Fill(0x11);
        SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, replacement);
        return new((lba - inspection.BaseLba) * 2352, original, replacement);
    }
}
