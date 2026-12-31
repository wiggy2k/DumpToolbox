using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class DicPostVolumeReplayRecoveryService
{
    internal int NativeTailScreens { get; private set; }
    internal int NativeTailCrcCandidates { get; private set; }
    internal int NativeTailMaterializations { get; private set; }

    /// <summary>Hash-verified XA-island replay or computed Mode-1 EDC residue,
    /// gated by explicit native post-volume framing evidence.</summary>
    public async Task<HashCalculationResult?> TryRecoverNativeTailAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeTailScreens = NativeTailCrcCandidates = NativeTailMaterializations = 0;
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount < 34 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            inspection.DicNativePostVolumeXaHeaders.Count == 0 || !File.Exists(imagePath) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) ||
            !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        var heldSources = new List<FileStream>();
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
            byte[] descriptor = Read(16); int user = WindowCanonicalUser(descriptor, 16);
            if (user < 0) return null;
            byte[] pvd = descriptor.AsSpan(user, 2048).ToArray();
            if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1) return null;
            bool toast = Encoding.ASCII.GetString(pvd, 8, 32).TrimEnd(' ', '\0') == "APPLE COMPUTER, INC., TYPE: 0002" &&
                Encoding.ASCII.GetString(pvd, 574, 128).TrimEnd(' ', '\0') ==
                    "TOAST ISO 9660 BUILDER COPYRIGHT (C) 1997 ADAPTEC, INC. - HAVE A NICE DAY";
            if (!toast && Encoding.ASCII.GetString(pvd, 8, 32).TrimEnd(' ', '\0') != "CD-RTOS CD-BRIDGE") return null;
            long volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
            if (volume < 32 || volume >= active.SectorCount || active.SectorCount - volume > 512 ||
                volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) ||
                active.DicNativePostVolumeXaHeaders.Count != active.SectorCount - volume) return null;
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            if (!known.TryGetValue(16, out var captured) || captured.Data.Length < 2048 || captured.Known.Length < 2048 ||
                Enumerable.Range(0, 2048).Any(n => !captured.Known[n] || captured.Data[n] != pvd[n])) return null;
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            var files = active.Entries.Where(e => !e.IsSpecial && e.DataLength > 0).ToArray();
            var frames = new Dictionary<long, byte[]>(); var island = new List<long>(); var form2 = new List<long>();
            for (long lba = volume; lba < active.SectorCount; lba++)
            {
                cancellationToken.ThrowIfCancellationRequested(); byte[] frame = Read(lba);
                if (!active.DicNativePostVolumeXaHeaders.TryGetValue(lba, out var header) || header.Length != 24 ||
                    !frame.AsSpan(0, 24).SequenceEqual(header) || frame[15] != 2 || frame[16] != 0 || frame[17] != 0 || frame[19] != 0) return null;
                if (frame[18] == 32)
                {
                    var canonical = new byte[2352];
                    SkeletonResurrectionService.BuildMode2Form2Sector(lba, new byte[2324], 0, 0, 32, 0, canonical,
                        generateEdc: active.NoEdcLbas?.Contains(lba) != true);
                    if (!canonical.AsSpan().SequenceEqual(frame)) return null;
                    form2.Add(lba); continue;
                }
                if (WindowCanonicalUser(frame, lba) != 24 || frame.AsSpan(24, 2048).IndexOfAnyExcept((byte)0) >= 0 || frame[18] is not (0 or 8)) return null;
                frames.Add(lba, frame); if (frame[18] == 8) island.Add(lba);
            }
            // This writer can leave one ordinary file block in the final sector
            // of a 151-sector, uniformly XA08 tail. No unique XA island exists.
            bool toastTerminal = toast && active.SectorCount - volume == 151 && island.Count == 151 && form2.Count == 0;
            if (toast && !toastTerminal) return null;
            if (toastTerminal) island = [active.SectorCount - 1];
            bool residue = island.Count == 0;
            if (form2.Count > 0 && (form2[^1] != active.SectorCount - 1 || form2[^1] - form2[0] + 1 != form2.Count)) return null;
            if (!residue && (island.Count is not (1 or 2) || island[^1] - island[0] + 1 != island.Count ||
                island[0] == volume && island[^1] == active.SectorCount - 1 || form2.Any(l => l <= island[^1]))) return null;
            int blockCount = residue ? 2 : island.Count;
            long replayStart = !residue ? island[0] : form2.Count == 0 && active.SectorCount - volume >= 2 ? active.SectorCount - 2 : -1;
            var window = (residue ? frames.Keys.AsEnumerable() : island).ToHashSet();
            var candidates = new List<(string Model, IReadOnlyList<ImageBytePatch> Patches)>();
            var seen = new HashSet<string>(StringComparer.Ordinal); var combinedSeen = new HashSet<string>(StringComparer.Ordinal);
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var metadata = new[]
            {
                DicUniformJolietXaRecoveryService.PrepareNativeTailMetadata(active, imagePath, volume, known, screen, initial, cancellationToken),
                DicUniformJolietXaRecoveryService.PrepareNativeTailMetadata(active, imagePath, volume, known, screen, initial, cancellationToken, rootPrefixOnly: true)
            }.Where(plan => plan is not null).Select(plan => plan!).ToArray();
            void AddCandidate(string model, IReadOnlyList<ImageBytePatch> patches)
            {
                if (combinedSeen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) candidates.Add((model, patches));
            }
            void Screen(string model, IReadOnlyList<ImageBytePatch> patches)
            {
                if (patches.Any(p => WindowRecipeConflict(active, p.Offset / 2352) ||
                        !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, window, protection, known)) ||
                    !seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) return;
                NativeTailScreens++;
                uint tailCrc = screen.Calculate(patches);
                if (tailCrc == wanted) AddCandidate(model, patches);
                foreach (var plan in metadata)
                foreach (byte number in plan.NumbersForDelta(wanted ^ tailCrc))
                {
                    var meta = plan.Build(number); if (meta.Count == 0) continue;
                    if (!DicCombinedMetadata.TryCombine(meta, patches, out var composed) || screen.Calculate(composed) != wanted) continue;
                    AddCandidate(model + $" + shared supplementary XA number {number:X2} ({plan.FieldCount} field(s))", composed);
                    if (candidates.Count > 4) break;
                }
            }
            if (residue)
            {
                foreach (var p in frames)
                {
                    cancellationToken.ThrowIfCancellationRequested(); byte[] mode1 = p.Value.ToArray();
                    mode1[15] = 1; mode1.AsSpan(16, 2048).Clear(); byte[] after = p.Value.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(after.AsSpan(2064, 4), CdRawSectorCodec.ComputeEdc(mode1.AsSpan(0, 2064)));
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                    if (after.AsSpan().SequenceEqual(p.Value)) continue;
                    Screen($"computed empty Mode 1 EDC residue at LBA {p.Key}", [new(p.Key * 2352, p.Value, after)]);
                    if (candidates.Count > 4) return null;
                }
            }
            if (replayStart >= 0 && Directory.Exists(sourceDirectory))
            {
                if (!WindowPathHasNoLinks(sourceDirectory)) return null;
                string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (int replayBlocks in residue ? new[] { 2, 1 } : new[] { blockCount })
                {
                long destinationStart = residue ? active.SectorCount - replayBlocks : replayStart;
                int radius = toastTerminal ? 512 : residue && replayBlocks == 1 ? 32768 : 8192;
                // A fixed search budget, not an assertion about a mastering buffer.
                for (long source = Math.Max(16, volume - radius); source + replayBlocks <= volume; source++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Enumerable.Range(0, replayBlocks).Any(n => protection.Contains(source + n))) continue;
                    var owners = files.Where(e => Enumerable.Range(0, replayBlocks).Any(n => WindowOccupies(e, source + n))).ToArray();
                    if (owners.Length != 1) continue; var e = owners[0];
                    if (!e.CanRestore || e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                        e.Extents is { Count: 1 } xs && (xs[0].ExtentLba != e.ExtentLba || xs[0].DataLength != e.DataLength) ||
                        e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047L) / 2048 ||
                        source < e.ExtentLba || (source - e.ExtentLba) * 2048 + replayBlocks * 2048 > e.DataLength ||
                        e.ExtentLba + (e.DataLength + 2047L) / 2048 > volume ||
                        !matches.TryGetValue(e.Path, out var m) || m.Entry.ExtentLba != e.ExtentLba || m.Entry.DataLength != e.DataLength ||
                        m.IsXa || m.GeneratedPayload is not null || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } ||
                        m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 || !File.Exists(m.SourcePath) ||
                        !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !WindowPathHasNoLinks(m.SourcePath)) continue;
                    var sourceFile = new FileStream(m.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read); bool retained = false;
                    try
                    {
                        if (sourceFile.Length != e.DataLength) continue;
                        sourceFile.Position = (source - e.ExtentLba) * 2048; byte[] bytes = new byte[replayBlocks * 2048]; sourceFile.ReadExactly(bytes);
                        if (bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0) continue;
                        var patches = new List<ImageBytePatch>(); bool safe = true;
                        for (int n = 0; n < replayBlocks; n++)
                        {
                            byte[] src = Read(source + n); int srcUser = DicJolietPathTableOrderingRecoveryService.PayloadOffset(src);
                            if (srcUser < 0 || !src.AsSpan(srcUser, 2048).SequenceEqual(bytes.AsSpan(n * 2048, 2048))) { safe = false; break; }
                            long destination = destinationStart + n;
                            byte[] after = frames[destination].ToArray(); bytes.AsSpan(n * 2048, 2048).CopyTo(after.AsSpan(24));
                            SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                            if (!after.AsSpan().SequenceEqual(frames[destination])) patches.Add(new(destination * 2352, frames[destination], after));
                        }
                        if (!safe || patches.Count == 0) continue; int before = candidates.Count;
                        Screen($"native {(toastTerminal ? "Toast terminal XA08 block" : residue ? replayBlocks == 1 ? "terminal XA0 block" : "terminal XA0 pair" : "XA island")} from ordinary source {m.SourceRelativePath ?? e.Path}, LBA {source}", patches);
                        if (candidates.Count > before) { heldSources.Add(sourceFile); retained = true; }
                        if (candidates.Count > 4) return null;
                    }
                    finally { if (!retained) sourceFile.Dispose(); }
                }
                }
            }
            NativeTailCrcCandidates = candidates.Count; if (candidates.Count == 0) return null;
            input.Dispose();
            progress?.Report($"NATIVE XA TAIL: {NativeTailScreens} bounded CRC screens yielded {candidates.Count} candidate(s); checking every supplied target hash.");
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested(); NativeTailMaterializations++;
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    new(true, 0, 0, 0, candidate.Model, []), candidate.Patches, cancellationToken);
                if (result is null) continue;
                progress?.Report($"NATIVE XA TAIL: Recovered {candidate.Model}; size and every supplied target hash match. Source position, residue location and any supplementary XA number were selected by hashes within the native layout.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("NATIVE XA TAIL: Candidate declined: " + error.Message); return null; }
        finally { foreach (var source in heldSources) source.Dispose(); }
    }
}
