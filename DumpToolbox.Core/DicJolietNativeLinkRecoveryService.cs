using System.Buffers.Binary;
using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One native-link consensus candidate; malformed primary bytes are preserved.</summary>
public sealed class DicJolietNativeLinkRecoveryService
{
    private sealed record NativeLinks(byte[] MalformedRootTime, byte[] ConsensusTime, int Directories, HashSet<long> Cells);
    private static uint Le(byte[] b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
    private static bool Both(byte[] b, int p) => Le(b, p) == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p + 4));

    private static NativeLinks? Observe(IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known, CancellationToken token)
    {
        byte[]? Read(long lba) => known.TryGetValue(lba, out var c) && c.Data.Length == 2048 && c.Known.All(b => b) ? c.Data : null;
        var pvd = known.OrderBy(x => x.Key).Select(x => Read(x.Key)).FirstOrDefault(b => b is not null && b[0] == 1 && b.AsSpan(1, 5).SequenceEqual("CD001"u8) && b[6] == 1);
        if (pvd is null || !Both(pvd, 132) || !Both(pvd, 158) || !Both(pvd, 166) || Le(pvd, 132) is < 10 or > 1048576) return null;
        byte[] table = new byte[Le(pvd, 132)];
        for (int n = 0; n < table.Length; n += 2048)
        {
            var page = Read(Le(pvd, 140) + n / 2048); if (page is null) return null;
            page.AsSpan(0, Math.Min(2048, table.Length - n)).CopyTo(table.AsSpan(n));
        }
        var dirs = new List<(uint Extent, ushort Parent, uint Bytes)>(); var extents = new HashSet<uint>(); var cells = new HashSet<long>();
        byte[]? malformed = null, consensus = null;
        for (int n = 0; n < table.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (n + 8 > table.Length || dirs.Count >= 1024) return null;
            int length = table[n], record = 8 + length + (length & 1); uint extent = Le(table, n + 2);
            ushort parent = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(n + 6));
            if (length == 0 || table[n + 1] != 0 || n + record > table.Length || !extents.Add(extent) ||
                parent == 0 || (dirs.Count == 0 ? parent != 1 || extent != Le(pvd, 158) || length != 1 || table[n + 8] != 0 : parent > dirs.Count)) return null;
            var body = Read(extent);
            if (body is null || body[0] != 34 || body[34] != 34 || body[25] != 2 || body[59] != 2 ||
                body[32] != 1 || body[33] != 0 || body[66] != 1 || body[67] != 0 ||
                !Both(body, 2) || Le(body, 2) != extent || !Both(body, 10) || Le(body, 10) is 0 or > 8388608 ||
                !Both(body, 36) || Le(body, 36) != (dirs.Count == 0 ? extent : dirs[parent - 1].Extent) ||
                !Both(body, 44) || Le(body, 44) != (dirs.Count == 0 ? Le(body, 10) : dirs[parent - 1].Bytes)) return null;
            uint bytes = Le(body, 10);
            for (long offset = 0; offset < (bytes + 2047L) / 2048; offset++)
                if (Read(extent + offset) is null || !cells.Add(extent + offset)) return null;
            foreach (int p in new[] { 18, 52 })
            {
                byte[] time = body.AsSpan(p, 7).ToArray();
                if (dirs.Count == 0)
                {
                    if (DicLogImportService.TryReadIsoDirectoryTimestamp(time, out _) || malformed is not null && !time.AsSpan().SequenceEqual(malformed)) return null;
                    malformed = time;
                }
                else
                {
                    if (!DicLogImportService.TryReadIsoDirectoryTimestamp(time, out _) || consensus is not null && !time.AsSpan().SequenceEqual(consensus)) return null;
                    consensus = time;
                }
            }
            dirs.Add((extent, parent, bytes)); n += record;
        }
        return dirs.Count >= 3 && malformed is not null && consensus is not null ? new(malformed, consensus, dirs.Count, cells) : null;
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!current.Updated || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && (!matches.TryGetValue(e.Path, out var m) ||
                string.IsNullOrWhiteSpace(m.SourceRelativePath) || e.ContainsMode2Form2 || e.Extents is { Count: > 1 }))) return null;
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken); var native = Observe(known, cancellationToken);
        if (native is null) return null;
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        var importer = new DicLogImportService();
        var policy = new JolietNamingVariation(JolietRecordOrdering.PreservePrimaryRecordOrder, JolietPathTableOrdering.PreservePrimaryDirectoryOrder,
            true, JolietNameShortening.Preserve, false);
        var preview = await importer.PreviewMatchedJolietVariationAsync(active, matches, sourceDirectory, false, policy, cancellationToken);
        if (!preview.Update.Updated || preview.Patches.Count > 4096) return null;
        var patches = preview.Patches.ToDictionary(p => p.Offset);
        byte[]? Read(long lba)
        {
            if (lba < 0 || lba >= inspection.SectorCount) return null;
            if (patches.TryGetValue(lba * 2352, out var patch)) return patch.Replacement.ToArray();
            byte[] frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); return frame;
        }
        static int User(byte[] f) => f[15] == 1 ? 16 : f[15] == 2 && (f[18] & 32) == 0 ? 24 : -1;
        var pending = new Queue<(uint Lba, uint Bytes, uint Parent, uint ParentBytes)>();
        for (int lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            byte[]? f = Read(lba); if (f is null) return null; int u = User(f);
            if (u >= 0 && f[u] == 2 && f.AsSpan(u + 1, 5).SequenceEqual("CD001"u8))
            { uint root = Le(f, u + 158), bytes = Le(f, u + 166); pending.Enqueue((root, bytes, root, bytes)); break; }
        }
        var seen = new HashSet<uint>(); int identifiers = 0, times = 0;
        while (pending.TryDequeue(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(directory.Lba) || seen.Count > native.Directories || directory.Bytes is 0 or > 8388608) return null;
            for (int sector = 0; sector < (directory.Bytes + 2047L) / 2048; sector++)
            {
                long lba = directory.Lba + sector; byte[]? f = Read(lba); if (f is null) return null; int u = User(f); if (u < 0) return null;
                if (sector == 0)
                {
                    if (f[u] != 34 || f[u + 34] != 34 || f[u + 25] != 2 || f[u + 59] != 2 ||
                        f[u + 32] != 1 || f[u + 33] != 0 || f[u + 66] != 1 || f[u + 67] > 1 ||
                        !Both(f, u + 2) || Le(f, u + 2) != directory.Lba || !Both(f, u + 10) || Le(f, u + 10) != directory.Bytes ||
                        !Both(f, u + 36) || Le(f, u + 36) != directory.Parent || !Both(f, u + 44) || Le(f, u + 44) != directory.ParentBytes) return null;
                    if (f[u + 67] == 1) { f[u + 67] = 0; identifiers++; }
                    foreach (int p in new[] { u + 18, u + 52 })
                    {
                        if (f.AsSpan(p, 7).SequenceEqual(native.MalformedRootTime)) { native.ConsensusTime.CopyTo(f, p); times++; }
                        else if (!DicLogImportService.TryReadIsoDirectoryTimestamp(f.AsSpan(p, 7), out _)) return null;
                    }
                    byte[] original = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(original);
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(f, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                    patches[lba * 2352] = new(lba * 2352, original, f);
                }
                for (int p = 0; p < 2048 && f[u + p] != 0;)
                {
                    int r = u + p, length = f[r], n = length >= 34 ? f[r + 32] : 0;
                    if (length < 34 || p + length > 2048 || n == 0 || n + 33 > length) return null;
                    bool special = n == 1 && f[r + 33] <= 1;
                    if (!special && (f[r + 25] & 2) != 0)
                    { if (!Both(f, r + 2) || !Both(f, r + 10)) return null; pending.Enqueue((Le(f, r + 2), Le(f, r + 10), directory.Lba, directory.Bytes)); }
                    p += length;
                }
            }
        }
        if (seen.Count != native.Directories || identifiers == 0 || times == 0) return null;
        patches = patches.Where(p => !p.Value.Original.AsSpan().SequenceEqual(p.Value.Replacement)).ToDictionary(p => p.Key, p => p.Value);
        if (patches.Count == 0 || patches.Values.Any(Protected) ||
            new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16)).Calculate(patches.Values.ToArray()) != wanted) return null;
        progress?.Report("JOLIET NATIVE LINKS: Testing captured duplicate parent identifiers and the unique valid native link timestamp with captured record/table ordering.");
        if (!await SourcesStillMatchAsync(inspection, matches, sourceDirectory, imagePath, cancellationToken)) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".native-links-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, new(preview.Update, patches.Values.ToArray()), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string a, string? b) => string.IsNullOrWhiteSpace(b) || hashes.Hashes[a].Equals(b, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != baseline.FileLength || !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); input.Dispose(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET NATIVE LINKS MATCHED: Every supplied target hash and size match; captured primary bytes remain unchanged.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }

        bool Protected(ImageBytePatch patch)
        {
            if (patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352) return true;
            long lba = patch.Offset / 2352; int u = User(patch.Replacement);
            if (u < 0 || native.Cells.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) return true;
            if (known.TryGetValue(lba, out var capture))
                for (int p = 0; p < 2048; p++) if (capture.Known[p] && capture.Data[p] != patch.Replacement[u + p]) return true;
            return inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048);
        }
    }

    private static async Task<bool> SourcesStillMatchAsync(SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, string imagePath, CancellationToken token)
    {
        string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var image = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 2352);
        byte[] frames = new byte[64 * 2352], payload = new byte[64 * 2048], source = new byte[64 * 2048];
        foreach (var e in inspection.Entries.Where(e => e.RequiresSource && !e.IsEmpty && !e.IsSpecial))
        {
            token.ThrowIfCancellationRequested(); if (!matches.TryGetValue(e.Path, out var m)) return false;
            string path = Path.GetFullPath(m.SourcePath); if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            for (FileSystemInfo? info = new FileInfo(path); info is not null; info = info is FileInfo file ? file.Directory : ((DirectoryInfo)info).Parent)
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072);
            if (input.Length != e.DataLength || e.ExtentLba < 0 || e.ExtentLba + (e.DataLength + 2047) / 2048 > inspection.SectorCount) return false;
            image.Position = e.ExtentLba * 2352L;
            for (long offset = 0; offset < e.DataLength; offset += payload.Length)
            {
                int bytes = (int)Math.Min(payload.Length, e.DataLength - offset), sectors = (bytes + 2047) / 2048;
                await image.ReadExactlyAsync(frames.AsMemory(0, sectors * 2352), token);
                for (int n = 0; n < sectors; n++)
                {
                    int start = n * 2352, u = frames[start + 15] == 1 ? 16 : frames[start + 15] == 2 && (frames[start + 18] & 32) == 0 ? 24 : -1;
                    if (u < 0) return false; frames.AsSpan(start + u, 2048).CopyTo(payload.AsSpan(n * 2048));
                }
                await input.ReadExactlyAsync(source.AsMemory(0, bytes), token);
                if (!source.AsSpan(0, bytes).SequenceEqual(payload.AsSpan(0, bytes))) return false;
            }
        }
        return true;
    }
}
