using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests a shared supplementary XA file number using full-image hashes.</summary>
public sealed partial class DicUniformJolietXaRecoveryService
{
    private SkeletonInspectionResult? _knownInspection;
    private IReadOnlyDictionary<long, (byte[] Data, bool[] Known)>? _known;
    private string? _knownImagePath;
    private IReadOnlySet<long>? _primaryMetadata;

    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        ImageCrc32Patches? crcScreen = null)
        => TryRecoverCoreAsync(inspection, imagePath, baselineHashes, progress, cancellationToken, metadataPatches, crcScreen, false);

    internal Task<HashCalculationResult?> TryRecoverRootPrefixAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes, IProgress<string>? progress,
        CancellationToken token, IReadOnlyList<ImageBytePatch> eofPatches, ImageCrc32Patches? crcScreen = null)
        => TryRecoverCoreAsync(inspection, imagePath, baselineHashes, progress, token, eofPatches, crcScreen, true, true);

    internal async Task<HashCalculationResult?> TryRecoverBeforeEofAsync(SkeletonInspectionResult inspection,
        string imagePath, IProgress<string>? progress, CancellationToken token)
    {
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        if (!DicLoggedUniformXaLayout.Matches(inspection, known, token)) return null;
        _known = known; _knownInspection = inspection; _knownImagePath = imagePath;
        _primaryMetadata = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, token);
        progress?.Report("DIC METADATA: Complete logged CD-Bridge file and directory records have zero-padded XA suffixes with one shared number; checking one shared supplementary XA-number model.");
        return await TryRecoverCoreAsync(inspection, imagePath, null, progress, token, null, null, true);
    }

    private async Task<HashCalculationResult?> TryRecoverCoreAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baselineHashes, IProgress<string>? progress,
        CancellationToken cancellationToken, IReadOnlyList<ImageBytePatch>? metadataPatches,
        ImageCrc32Patches? crcScreen, bool uniformOnly, bool rootPrefixOnly = false)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (new FileInfo(imagePath).Length != checked(inspection.SectorCount * inspection.SectorSize)) return null;
        var patches = (metadataPatches ?? []).ToDictionary(patch => patch.Offset);
        if (patches.Values.Any(patch => patch.Offset % inspection.SectorSize != 0 ||
                patch.Original.Length != inspection.SectorSize || patch.Replacement.Length != inspection.SectorSize)) return null;
        using var stream = File.OpenRead(imagePath);
        var frames = new Dictionary<long, byte[]>();
        byte[]? Read(long lba)
        {
            long index = lba - inspection.BaseLba;
            if (index < 0 || index >= inspection.SectorCount || (index + 1) * inspection.SectorSize > stream.Length) return null;
            if (frames.TryGetValue(lba, out var cached)) return cached;
            var frame = new byte[inspection.SectorSize];
            stream.Position = index * inspection.SectorSize; stream.ReadExactly(frame);
            if (patches.TryGetValue(index * inspection.SectorSize, out var patch))
            {
                if (!frame.AsSpan().SequenceEqual(patch.Original)) return null;
                frame = patch.Replacement;
            }
            frames[lba] = frame; return frame;
        }
        var queue = new Queue<(long Lba, long Length)>();
        long supplementaryRoot = -1;
        for (long lba = Math.Max(16, inspection.BaseLba); lba < Math.Min(64 + inspection.BaseLba, inspection.BaseLba + inspection.SectorCount); lba++)
        {
            var frame = Read(lba); if (frame is null) return null;
            int user = User(frame); if (user < 0) continue;
            if (frame[user] != 2 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) continue;
            uint root = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 158));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 166));
            if (root != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 162)) ||
                length != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 170))) return null;
            supplementaryRoot = root; queue.Enqueue((root, length)); break;
        }
        var visited = new HashSet<long>();
        var fields = new Dictionary<long, List<int>>();
        var originalNumbers = new HashSet<byte>(); int fieldCount = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = queue.Dequeue(); if (!visited.Add(directory.Lba)) continue;
            bool beforeFirstFile = true;
            if (visited.Count > 4096 || directory.Length <= 0 || directory.Length > 8 * 1024 * 1024) return null;
            for (long offset = 0; offset < (directory.Length + 2047) / 2048; offset++)
            {
                long lba = directory.Lba + offset;
                var frame = Read(lba); if (frame is null || frames.Count > 4096) return null;
                int user = User(frame); if (user < 0) return null;
                if (inspection.Entries.Any(entry => entry.SpecialKind == SkeletonSpecialKind.None && entry.DataLength > 0 &&
                    (entry.Extents is { Count: > 0 } ? entry.Extents.Any(extent => lba >= extent.ExtentLba &&
                        lba - extent.ExtentLba < (extent.DataLength + 2047) / 2048) : lba >= entry.ExtentLba &&
                        lba - entry.ExtentLba < (entry.DataLength + 2047) / 2048))) return null;
                for (int position = 0; position < Math.Min(2048, directory.Length - offset * 2048);)
                {
                    int record = user + position, length = frame[record]; if (length == 0) break;
                    if (length < 34 || position + length > 2048 || frame[record + 32] == 0 ||
                        33 + frame[record + 32] > length) return null;
                    int idLength = frame[record + 32], tail = record + 33 + idLength + (idLength % 2 == 0 ? 1 : 0);
                    int suffix = record + length - 14;
                    if (!(tail + 14 <= record + length && frame[tail + 6] == 'X' && frame[tail + 7] == 'A') &&
                        suffix >= tail && frame[suffix + 6] == 'X' && frame[suffix + 7] == 'A' &&
                        frame.AsSpan(tail, suffix - tail).IndexOfAnyExcept((byte)0) < 0)
                        tail = suffix;
                    bool directoryRecord = (frame[record + 25] & 2) != 0;
                    if (tail + 14 <= record + length && frame[tail + 6] == 'X' && frame[tail + 7] == 'A' &&
                        (!rootPrefixOnly || directory.Lba == supplementaryRoot && beforeFirstFile && directoryRecord))
                    {
                        byte number = frame[tail + 8];
                        originalNumbers.Add(number);
                        if (!fields.TryGetValue(lba, out var positions)) fields[lba] = positions = [];
                        positions.Add(tail + 8); if (++fieldCount > 16384) return null;
                    }
                    if ((frame[record + 25] & 2) != 0 && !(idLength == 1 && frame[record + 33] is 0 or 1))
                    {
                        uint child = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(record + 2));
                        uint childLength = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(record + 10));
                        if (child != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(record + 6)) ||
                            childLength != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(record + 14))) return null;
                        queue.Enqueue((child, childLength));
                    }
                    position += length;
                    if (!directoryRecord) beforeFirstFile = false;
                }
            }
        }
        // A single-file tree has exactly three XA fields: self, parent and file.
        // Root-only recovery cannot fix its file record's independently missing number.
        if (fieldCount < (rootPrefixOnly ? 2 : 3) || originalNumbers.Count == 0 || rootPrefixOnly && originalNumbers.Count != 1) return null;
        if (!ReferenceEquals(_knownInspection, inspection) || _knownImagePath != imagePath)
        {
            _known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
            _primaryMetadata = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken);
            _knownInspection = inspection; _knownImagePath = imagePath;
        }
        if (fields.Keys.Any(lba => _primaryMetadata!.Contains(lba))) return null;
        HashSet<byte> selected = originalNumbers;
        List<int> SelectedFields(KeyValuePair<long, List<int>> pair)
            => pair.Value.Where(position => selected.Contains(frames[pair.Key][position])).ToList();
        bool Allowed(byte number) => fields.All(pair =>
        {
            var positions = SelectedFields(pair);
            return positions.All(position => frames[pair.Key][position] == number) ||
                (inspection.DicExactMainInfoLbas?.Contains(pair.Key) != true &&
                 inspection.DicExactRawSectorOverrides?.ContainsKey(pair.Key) != true &&
                 inspection.DicExactZeroSectorLbas?.Contains(pair.Key) != true &&
                 inspection.DicFill55ExceptHeaderLbas?.Contains(pair.Key) != true &&
                 (!_known!.TryGetValue(pair.Key, out var evidence) || positions.All(position =>
                     !evidence.Known[position - User(frames[pair.Key])] || evidence.Data[position - User(frames[pair.Key])] == number)));
        });
        IReadOnlyList<ImageBytePatch> Build(byte number, bool keepUnchanged = true)
        {
            var result = new Dictionary<long, ImageBytePatch>(patches);
            foreach (var pair in fields)
            {
                var positions = SelectedFields(pair);
                if (positions.Count == 0 || keepUnchanged && positions.All(position => frames[pair.Key][position] == number)) continue;
                long offset = (pair.Key - inspection.BaseLba) * inspection.SectorSize;
                byte[] before = frames[pair.Key], after = (byte[])before.Clone();
                foreach (int field in positions) after[field] = number;
                if (inspection.SectorSize == 2352)
                {
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(after, inspection.DicMode2Form1QFaultLbas?.Contains(pair.Key) == true);
                    SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, pair.Key, after);
                }
                result[offset] = new(offset, patches.TryGetValue(offset, out var prior) ? prior.Original : before, after);
            }
            return result.Values.OrderBy(patch => patch.Offset).ToArray();
        }
        if (crcScreen is null)
        {
            if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
                baselineHashes = await new HashCalculationService().CalculateAsync(imagePath,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new(stream.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        }
        var models = new List<HashSet<byte>> { originalNumbers };
        if (!uniformOnly && originalNumbers.Count is > 1 and <= 8)
        {
            var numbers = originalNumbers.Order().ToArray();
            foreach (byte number in numbers) models.Add([number]);
            for (int a = 0; a < numbers.Length; a++)
            for (int b = a + 1; b < numbers.Length; b++)
                if (originalNumbers.Count != 2) models.Add([numbers[a], numbers[b]]);
        }
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".uniform-xa-candidate";
        try
        {
            foreach (var model in models)
            {
                selected = model;
                // A formatter can use a shared value only for a bounded subset of
                // primary residues. Preserve all other record groups verbatim.
                uint baselineCrc = crcScreen.Calculate(Build(0, keepUnchanged: false));
                var basis = Enumerable.Range(0, 8).Select(bit => crcScreen.Calculate(Build((byte)(1 << bit), keepUnchanged: false)) ^ baselineCrc).ToArray();
                for (int number = 0; number < 256; number++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (selected.Count == 1 && selected.Contains((byte)number) || !Allowed((byte)number)) continue;
                    uint crc = baselineCrc; int changed = number;
                    for (int bit = 0; bit < 8; bit++) if ((changed & (1 << bit)) != 0) crc ^= basis[bit];
                    // Retaining already-correct exact frames can preserve parity
                    // bytes that differ from the canonical virtual CRC basis.
                    if (originalNumbers.Contains((byte)number)) crc = crcScreen.Calculate(Build((byte)number));
                    if (crc != expected) continue;
                    var candidatePatches = Build((byte)number);
                    if (crcScreen.Calculate(candidatePatches) != expected) continue;
                    await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                        new(new(true, 0, 0, 0, "uniform supplementary XA number", []), candidatePatches), cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) ||
                        !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                    stream.Dispose(); File.Move(candidate, imagePath, true);
                    progress?.Report($"JOLIET XA: Verified shared file number {number:X2} for selected XA record groups; every original image hash matches.");
                    return hashes with { FilePath = imagePath };
                    bool Matches(string kind, string? hash) => string.IsNullOrWhiteSpace(hash) || hashes.Hashes[kind].Equals(hash, StringComparison.OrdinalIgnoreCase);
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 :
        frame[15] == 2 && (frame[18] & 0x20) == 0 ? 24 : -1;
}
