namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    private static bool TrySourceImageEofSlack(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string path,
        RedumperDatTarget expected, IProgress<string>? activity, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.Redumper || inspection.SectorSize is not (2048 or 2352) ||
            expected.Size != inspection.SectorCount * inspection.SectorSize) return false;
        var eligible = matches.Values.Where(m => !m.Entry.IsSpecial && !m.IsXa &&
            m.Entry.IsoDeclaredDataLength is null && !m.Entry.ContainsMode2Form2 &&
            m.Entry.DataLength > 0 && m.Entry.DataLength % 2048 != 0 &&
            m.Entry.Extents is not { Count: > 1 } && m.SourceImageExtents is not { Count: > 1 } &&
            m.SourceImageLba is not null && m.SourceLength == m.Entry.DataLength &&
            IsSha1(m.Entry.Sha1) && string.Equals(m.SourceRelativePath, m.Entry.IsoOriginalPath ?? m.Entry.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (eligible.Length == 0 || eligible.Length > 4096) return false;
        var hashService = new HashCalculationService();
        bool Match(HashCalculationResult h) => h.FileLength == expected.Size &&
            h.Hashes["CRC32"].Equals(expected.Crc32, StringComparison.OrdinalIgnoreCase) &&
            h.Hashes["MD5"].Equals(expected.Md5, StringComparison.OrdinalIgnoreCase) &&
            h.Hashes["SHA-1"].Equals(expected.Sha1, StringComparison.OrdinalIgnoreCase) &&
            DicTargetVerification.MatchesHashes(inspection, h);
        var baseline = hashService.CalculateAsync(path, new(), cancellationToken: token).GetAwaiter().GetResult();
        if (Match(baseline)) return true;
        string candidate = path + ".source-eof-" + Guid.NewGuid().ToString("N");
        try
        {
            var patches = new List<ImageBytePatch>();
            using (var destination = File.OpenRead(path))
            foreach (var group in eligible.GroupBy(m => m.SourcePath, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var source = SkeletonImageReader.OpenAsync(group.Key, token).GetAwaiter().GetResult();
                try
                {
                    foreach (var match in group)
                    {
                        token.ThrowIfCancellationRequested(); var e = match.Entry;
                        long lba = e.ExtentLba + (e.DataLength - 1) / 2048;
                        if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount ||
                            inspection.Entries.Any(other => !other.Path.Equals(e.Path, StringComparison.OrdinalIgnoreCase) && other.DataLength > 0 &&
                                (other.Extents is { Count: > 0 }
                                    ? other.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                                    : lba >= other.ExtentLba && lba < other.ExtentLba + (other.DataLength + 2047) / 2048))) continue;
                        var extents = new[] { new SkeletonSourceImageExtent(match.SourceImageLba!.Value, e.DataLength) };
                        if (match.SourceImageExtents is { Count: 1 } provided &&
                            (provided[0].Lba != extents[0].Lba || provided[0].Length != e.DataLength)) continue;
                        string sha = source.CalculateForm1ExtentsSha1Async(extents, token).GetAwaiter().GetResult();
                        if (!sha.Equals(e.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                        byte[] from = source.ReadForm1SectorAsync(extents[0].Lba + (e.DataLength - 1) / 2048, token).GetAwaiter().GetResult();
                        int end = (int)(e.DataLength % 2048), count = 2048 - end;
                        var before = new byte[inspection.SectorSize]; long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
                        destination.Position = offset; destination.ReadExactly(before);
                        int user = inspection.SectorSize == 2048 ? 0 : before[15] == 1 ? 16 :
                            before[15] == 2 && (before[18] & 32) == 0 && before.AsSpan(16, 4).SequenceEqual(before.AsSpan(20, 4)) ? 24 : -1;
                        if (user < 0 || user == 16 && before.AsSpan(2068, 8).ContainsAnyExcept((byte)0) ||
                            before.AsSpan(user + end, count).ContainsAnyExcept((byte)0) ||
                            !from.AsSpan(end, count).ContainsAnyExcept((byte)0)) continue;
                        var after = before.ToArray(); from.AsSpan(end, count).CopyTo(after.AsSpan(user + end));
                        if (inspection.SectorSize == 2352) RebuildForm1ProtectionFields(after);
                        patches.Add(new(offset, before, after));
                    }
                }
                finally { source.DisposeAsync().GetAwaiter().GetResult(); }
            }
            if (patches.Count == 0) return false;
            activity?.Report($"SOURCE EOF: Normal rebuild did not match. Testing file-end slack from {patches.Count:N0} source-image file sector(s), with exact path, size and manifest SHA-1; every target hash must match.");
            var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
            if (screen.Calculate(patches) != Convert.ToUInt32(expected.Crc32, 16)) return false;
            File.Copy(path, candidate);
            using (var output = new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite))
                foreach (var patch in patches) { token.ThrowIfCancellationRequested(); output.Position = patch.Offset; output.Write(patch.Replacement); }
            var hashes = hashService.CalculateAsync(candidate, new(), cancellationToken: token).GetAwaiter().GetResult();
            if (!Match(hashes)) return false;
            token.ThrowIfCancellationRequested(); File.Move(candidate, path, true);
            activity?.Report("SOURCE EOF: Source-file slack matches size, CRC32, MD5 and SHA-1; accepted the verified candidate.");
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or NotSupportedException)
        { activity?.Report("SOURCE EOF: Source-file slack trial declined: " + e.Message); return false; }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
