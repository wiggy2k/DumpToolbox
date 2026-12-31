using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>One hash-gated CDIMAGE Joliet-only layout, derived from ordinary
/// files/directories and logged descriptor geometry. No source image is read.</summary>
public sealed class DicCdImageJolietOnlyRecoveryService
{
    private const string Stub = "This disc contains Unicode file names and requires an operating system\r\n" +
        "that supports the ISO-9660 \"Joliet\" CD-ROM file system specification\r\n" +
        "such as Microsoft Windows 95 or Microsoft Windows NT 4.0.\r\n";
    private sealed class Node(string name, string host, Node? parent)
    {
        public string Name = name, Host = host;
        public Node? Parent = parent;
        public List<Node> Children = [];
        public List<Leaf> Files = [];
        public uint Lba, Length;
        public ushort Number;
        public DateTime Stamp = Directory.GetLastWriteTimeUtc(host);
    }
    private sealed class Leaf(string name, string host)
    {
        public string Name = name, Host = host;
        public long Length = new FileInfo(host).Length;
        public DateTime Stamp = File.GetLastWriteTimeUtc(host);
        public uint Lba;
    }

    public async Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult i,
        string sourceDirectory, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var token = cancellationToken;
        var entries = i.Entries.Where(e => !e.IsSpecial && e.SpecialKind == SkeletonSpecialKind.None).ToArray();
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.SectorSize != 2352 || i.BaseLba != 0 ||
            i.SectorCount < 24 || i.SectorCount > int.MaxValue / 2352 ||
            entries.Length != 1 || entries[0].Path.TrimStart('/').ToUpperInvariant() != "README.TXT" ||
            entries[0].DataLength != Encoding.ASCII.GetByteCount(Stub) || !Directory.Exists(sourceDirectory) ||
            (i.DicUnresolvedEccEdcMismatchLbas?.Count ?? 0) != 0 ||
            !uint.TryParse(i.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(i.ExpectedImageMd5) && string.IsNullOrWhiteSpace(i.ExpectedImageSha1)) return null;
        string? trial = null;
        try
        {
            byte[] Read(long lba)
            {
                token.ThrowIfCancellationRequested();
                using var image = File.OpenRead(i.EffectiveSkeletonPath);
                if (lba < 0 || lba >= i.SectorCount || image.Length != i.SectorCount * 2352) throw new InvalidDataException("Image geometry");
                var raw = new byte[2352]; image.Position = lba * 2352; image.ReadExactly(raw);
                if (raw[15] != 1) throw new InvalidDataException("CDIMAGE candidate requires native Mode 1 framing");
                return raw.AsSpan(16, 2048).ToArray();
            }
            uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
            var pvd = Read(16); var svd = Read(17); var end = Read(18);
            if (pvd[0] != 1 || svd[0] != 2 || end[0] != 255 ||
                !new[] { pvd, svd, end }.All(b => b.AsSpan(1, 5).SequenceEqual("CD001"u8)) ||
                !Encoding.ASCII.GetString(pvd, 574, 128).TrimEnd(' ', '\0').StartsWith("CDIMAGE ", StringComparison.Ordinal) ||
                !svd.AsSpan(88, 3).SequenceEqual("%/E"u8)) return null;
            uint primaryRoot = Le(pvd, 158), rootLba = Le(svd, 158), declared = Le(pvd, 80);
            uint[] tables = [Le(svd, 140), BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(148)),
                Le(pvd, 140), BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(148))];
            if (Le(pvd, 132) != 10 || tables.Any(t => t < 19 || t >= rootLba) || tables.Distinct().Count() != 4 ||
                Le(pvd, 144) != 0 || Le(pvd, 152) != 0 || Le(svd, 144) != 0 || Le(svd, 152) != 0 ||
                rootLba >= primaryRoot || primaryRoot >= declared || declared > i.SectorCount || i.SectorCount - declared > 155 ||
                entries[0].ExtentLba + 1 != rootLba || entries[0].ExtentLba <= tables.Max() ||
                Le(svd, 80) != declared) return null;
            var primary = Read(primaryRoot);
            if (primary[0] != 34 || primary[34] != 34 || primary[68] != 44 || primary[100] != 10 ||
                Encoding.ASCII.GetString(primary, 101, 10) != "README.TXT" || Le(primary, 10) != 112 ||
                Le(primary, 70) != entries[0].ExtentLba || Le(primary, 78) != 201) return null;
            int zone = (sbyte)svd[180];
            if (zone is < -48 or > 52) return null;
            DateTime RootStamp() => new DateTime(1900 + svd[174], svd[175], svd[176], svd[177], svd[178], svd[179], DateTimeKind.Utc).AddMinutes(-zone * 15);
            var root = new Node("", Path.GetFullPath(sourceDirectory), null) { Stamp = RootStamp() };
            var dirs = new List<Node> { root }; int fileCount = 0;
            for (int n = 0; n < dirs.Count; n++)
            {
                token.ThrowIfCancellationRequested(); var node = dirs[n];
                if (dirs.Count > 4096 || (File.GetAttributes(node.Host) & FileAttributes.ReparsePoint) != 0) return null;
                foreach (var host in Directory.EnumerateDirectories(node.Host).OrderBy(p => DiscExtractionHostNames.DecodePath(Path.GetFileName(p)), StringComparer.Ordinal))
                { var child = new Node(DiscExtractionHostNames.DecodePath(Path.GetFileName(host)), host, node); node.Children.Add(child); dirs.Add(child); }
                foreach (var host in Directory.EnumerateFiles(node.Host).OrderBy(p => DiscExtractionHostNames.DecodePath(Path.GetFileName(p)), StringComparer.Ordinal))
                {
                    if (++fileCount > 100000 || (File.GetAttributes(host) & FileAttributes.ReparsePoint) != 0) return null;
                    node.Files.Add(new(DiscExtractionHostNames.DecodePath(Path.GetFileName(host)), host));
                }
                node.Number = checked((ushort)(n + 1));
                node.Length = checked((uint)PackedLength(node));
            }
            if (fileCount <= 1 || root.Length != Le(svd, 166)) return null;
            uint cursor = rootLba;
            foreach (var d in dirs) { d.Lba = cursor; cursor += (d.Length + 2047) / 2048; }
            if (cursor != primaryRoot) return null;
            cursor++;
            foreach (var d in dirs) foreach (var f in d.Files)
            {
                if (f.Length < 0 || f.Length > uint.MaxValue) return null;
                f.Lba = cursor; cursor = checked(cursor + (uint)((f.Length + 2047) / 2048));
            }
            if (cursor != declared) return null;
            byte[] PathTable(bool big)
            {
                using var output = new MemoryStream();
                foreach (var d in dirs)
                {
                    byte[] name = d.Parent is null ? [0] : Identifier(d.Name);
                    var b = new byte[8 + name.Length + (name.Length & 1)]; b[0] = checked((byte)name.Length);
                    if (big) { BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(2), d.Lba); BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), d.Parent?.Number ?? 1); }
                    else { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), d.Lba); BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), d.Parent?.Number ?? 1); }
                    name.CopyTo(b, 8); output.Write(b);
                }
                return output.ToArray();
            }
            byte[] little = PathTable(false), big = PathTable(true);
            if (little.Length != Le(svd, 132) || (little.Length + 2047) / 2048 != 1) return null;
            var captures = DicLogImportService.ReadFillEvidence(i, token);
            trial = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(i.EffectiveSkeletonPath))!, $"cdimage-joliet-only-{Guid.NewGuid():N}.bin");
            File.Copy(i.EffectiveSkeletonPath, trial);
            using (var output = new FileStream(trial, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                void Write(uint start, byte[] bytes)
                {
                    for (int at = 0; at < bytes.Length; at += 2048)
                    {
                        token.ThrowIfCancellationRequested(); long lba = start + at / 2048;
                        var page = new byte[2048]; bytes.AsSpan(at, Math.Min(2048, bytes.Length - at)).CopyTo(page);
                        var raw = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(lba, page, raw);
                        SkeletonResurrectionService.ApplyDicLoggedFramingOverrides(i, lba, raw);
                        if (raw[15] != 1) throw new InvalidDataException("Mode map conflicts with CDIMAGE candidate");
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(raw);
                        if (captures.TryGetValue(lba, out var capture) && Enumerable.Range(0, 2048).Any(b => capture.Known[b] && capture.Data[b] != page[b]) ||
                            i.DicExactRawSectorOverrides?.TryGetValue(lba, out var exact) == true && !raw.AsSpan().SequenceEqual(exact) ||
                            i.DicExactZeroSectorLbas?.Contains(lba) == true ||
                            i.DicFill55ExceptHeaderLbas?.Contains(lba) == true && raw.AsSpan(16).IndexOfAnyExcept((byte)0x55) >= 0)
                            throw new InvalidDataException("Candidate conflicts with native capture");
                        output.Position = lba * 2352; output.Write(raw);
                    }
                }
                Write(tables[0], little); Write(tables[1], big); Write(entries[0].ExtentLba, Encoding.ASCII.GetBytes(Stub));
                foreach (var d in dirs) Write(d.Lba, DirectoryBytes(d, zone));
                foreach (var d in dirs) foreach (var f in d.Files)
                {
                    using var source = File.OpenRead(f.Host); var block = new byte[2048];
                    for (long at = 0; at < f.Length; at += 2048)
                    { int n = (int)Math.Min(2048, f.Length - at); Array.Clear(block); source.ReadExactly(block.AsSpan(0, n)); Write(f.Lba + checked((uint)(at / 2048)), block); }
                    if (source.Length != f.Length || File.GetLastWriteTimeUtc(f.Host) != f.Stamp) throw new IOException("Source changed during recovery");
                }
            }
            progress?.Report($"CDIMAGE JOLIET-ONLY: Testing breadth-first allocation for {dirs.Count} directories and {fileCount} files, using ordinary source timestamps; every target hash is required.");
            var h = await new HashCalculationService().CalculateAsync(trial, new(), cancellationToken: token);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || h.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (h.FileLength != i.SectorCount * 2352 || !Match("CRC32", i.ExpectedImageCrc32) || !Match("MD5", i.ExpectedImageMd5) || !Match("SHA-1", i.ExpectedImageSha1)) return null;
            if (dirs.Any(d => d.Parent is not null && Directory.GetLastWriteTimeUtc(d.Host) != d.Stamp)) return null;
            token.ThrowIfCancellationRequested();
            var entry = entries[0]; var matches = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase)
            { [entry.Path] = new(entry, "", "", false, "Hash-verified CDIMAGE Joliet-only stub", GeneratedPayload: Encoding.ASCII.GetBytes(Stub)) };
            progress?.Report("CDIMAGE JOLIET-ONLY: Size and every supplied target hash match; accepted source-derived directories, timestamps and file allocation.");
            var verified = trial; trial = null;
            return new(verified, matches, new(false, 0, 0, fileCount, "hash-verified CDIMAGE Joliet-only source layout", []));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or OverflowException)
        { progress?.Report("CDIMAGE JOLIET-ONLY: Candidate unavailable: " + e.Message); return null; }
        finally { if (trial is not null && File.Exists(trial)) File.Delete(trial); }
    }

    private static byte[] Identifier(string name)
    {
        if (name.Length == 0 || name.Any(c => c is '\0' or '/' or '\\' || char.IsSurrogate(c))) throw new InvalidDataException("Unsupported UCS-2 identifier");
        byte[] bytes = Encoding.BigEndianUnicode.GetBytes(name);
        if (bytes.Length > 220) throw new InvalidDataException("Joliet identifier exceeds record bounds"); return bytes;
    }
    private static IEnumerable<(string Name, Node? Dir, Leaf? File)> Items(Node d) =>
        d.Children.Select(n => (n.Name, (Node?)n, (Leaf?)null)).Concat(d.Files.Select(f => (f.Name, (Node?)null, (Leaf?)f))).OrderBy(x => x.Name, StringComparer.Ordinal);
    private static int PackedLength(Node d)
    {
        int at = 68;
        foreach (var item in Items(d)) { int n = 34 + Identifier(item.Name).Length; if (at % 2048 + n > 2048) at = (at / 2048 + 1) * 2048; at += n; } return at;
    }
    private static byte[] DirectoryBytes(Node d, int zone)
    {
        var bytes = new byte[d.Length]; int at = 0;
        void Add(uint lba, uint length, bool directory, byte[] id, DateTime utc)
        {
            int n = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); if (at % 2048 + n > 2048) at = (at / 2048 + 1) * 2048;
            var b = bytes.AsSpan(at, n); at += n; b[0] = checked((byte)n);
            BinaryPrimitives.WriteUInt32LittleEndian(b[2..], lba); BinaryPrimitives.WriteUInt32BigEndian(b[6..], lba);
            BinaryPrimitives.WriteUInt32LittleEndian(b[10..], length); BinaryPrimitives.WriteUInt32BigEndian(b[14..], length);
            var stamp = utc.AddMinutes(zone * 15); if (stamp.Year is < 1900 or > 2155) throw new InvalidDataException("Timestamp outside ISO range");
            b[18] = (byte)(stamp.Year - 1900); b[19] = (byte)stamp.Month; b[20] = (byte)stamp.Day; b[21] = (byte)stamp.Hour; b[22] = (byte)stamp.Minute; b[23] = (byte)stamp.Second; b[24] = unchecked((byte)zone);
            b[25] = directory ? (byte)2 : (byte)0; b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]);
        }
        Add(d.Lba, d.Length, true, [0], d.Stamp); var parent = d.Parent ?? d;
        Add(parent.Lba, parent.Length, true, [1], parent.Stamp);
        foreach (var (name, dir, file) in Items(d))
            Add(dir?.Lba ?? file!.Lba, dir?.Length ?? checked((uint)file!.Length), dir is not null, Identifier(name), dir?.Stamp ?? file!.Stamp);
        return bytes;
    }
}
