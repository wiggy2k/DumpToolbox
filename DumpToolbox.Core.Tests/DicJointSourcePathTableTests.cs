using System.Buffers.Binary;
using System.Text;
namespace DumpToolbox.Core.Tests;

public sealed class DicJointSourcePathTableTests
{
    [Theory]
    [InlineData(1, "ok")] [InlineData(2, "ok")]
    [InlineData(1, "sha1")] [InlineData(2, "md5")]
    [InlineData(1, "capture")] [InlineData(2, "logged")]
    [InlineData(1, "extra-folder")] [InlineData(2, "raw-capture")]
    [InlineData(1, "mutation")]
    [InlineData(1, "four-pairs")] [InlineData(2, "four-pairs")] [InlineData(2, "four-pairs-sha1")]
    public async Task AutomaticIdentitySearchCombinesOneIndependentPrimaryTablePolicy(int mode, string obstacle)
    {
        string root = Path.Combine(Path.GetTempPath(), "joint-source-pt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "files"), image = Path.Combine(root, "native.bin"), target = Path.Combine(root, "target.bin"), log = Path.Combine(root, "disc_volDesc.txt"), main = Path.Combine(root, "disc_mainInfo.txt");
            Directory.CreateDirectory(Path.Combine(sources, "a")); Directory.CreateDirectory(Path.Combine(sources, "Z"));
            var rootFiles = new List<(string Native, string Relative, uint Lba, uint Length, byte Value)>();
            string[] familyNames = ["sample", "double", "triple", "fourth"];
            for (int family = 0; family < (obstacle.StartsWith("four-pairs", StringComparison.Ordinal) ? 4 : 1); family++)
                for (int member = 0; member < 2; member++) rootFiles.Add((familyNames[family].ToUpperInvariant() + "~" + (member + 1) + ".DAT",
                    familyNames[family] + (member == 0 ? "_a.dat" : "_b.dat"), (uint)(40 + family * 2 + member), (uint)(4 + family), (byte)(7 + family)));
            var data = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var d = data[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Encoding.ASCII.GetBytes("SYNTHETIC_DIC_FIXTURE").CopyTo(d, 574); Both(d.AsSpan(80), 64); Both(d.AsSpan(132), 30); d[128] = 0; d[129] = d[130] = 8; d[131] = 0;
                d[120] = d[123] = d[124] = d[127] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), lba == 16 ? 20u : 24u);
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), lba == 16 ? 22u : 26u);
                Record(d.AsSpan(156), lba == 16 ? 28u : 29u, 2048, true, [0]); if (lba == 17) "%/E"u8.CopyTo(d.AsSpan(88));
            }
            data[18][0] = 255; "CD001"u8.CopyTo(data[18].AsSpan(1)); data[18][6] = 1;
            foreach (int lba in new[] { 20, 22 })
            { bool big = lba == 22; int p = Table(data[lba], 28, [0], big); p += Table(data[lba].AsSpan(p), 31, "A"u8.ToArray(), big); Table(data[lba].AsSpan(p), 33, "Z"u8.ToArray(), big); }
            int pos = Record(data[28], 28, 2048, true, [0]); pos += Record(data[28].AsSpan(pos), 28, 2048, true, [1]);
            pos += Record(data[28].AsSpan(pos), 31, 2048, true, "A"u8.ToArray()); pos += Record(data[28].AsSpan(pos), 33, 2048, true, "Z"u8.ToArray());
            foreach (var file in rootFiles) pos += Record(data[28].AsSpan(pos), file.Lba, file.Length, false, Encoding.ASCII.GetBytes(file.Native + ";1"));
            foreach (var (lba, file) in new[] { (31, 50), (33, 51) })
            { int p = Record(data[lba], (uint)lba, 2048, true, [0]); p += Record(data[lba].AsSpan(p), 28, 2048, true, [1]); Record(data[lba].AsSpan(p), (uint)file, file == 50 ? 3u : 2u, false, "ANCHOR.BIN;1"u8.ToArray()); }
            File.WriteAllBytes(image, Raw(data, mode));
            var expected = data.Select(d => (byte[])d.Clone()).ToArray();
            foreach (int lba in new[] { 24, 26 })
            { bool big = lba == 26; int p = Table(expected[lba], 29, [0], big); p += Table(expected[lba].AsSpan(p), 32, Encoding.BigEndianUnicode.GetBytes("a"), big); Table(expected[lba].AsSpan(p), 34, Encoding.BigEndianUnicode.GetBytes("Z"), big); }
            pos = Record(expected[29], 29, 2048, true, [0]); pos += Record(expected[29].AsSpan(pos), 29, 2048, true, [1]);
            var rootItems = rootFiles.Select(f => (Name: f.Relative, Lba: (uint)(f.Lba % 2 == 0 ? f.Lba + 1 : f.Lba - 1), Length: f.Length, Directory: false))
                .Concat(new[] { (Name: "a", Lba: 32u, Length: 2048u, Directory: true), (Name: "Z", Lba: 34u, Length: 2048u, Directory: true) });
            foreach (var item in rootItems.OrderBy(x => x.Name, StringComparer.Ordinal))
                pos += Record(expected[29].AsSpan(pos), item.Lba, item.Length, item.Directory, Encoding.BigEndianUnicode.GetBytes(item.Name + (item.Directory ? "" : ";1")));
            foreach (var (lba, file) in new[] { (32, 50), (34, 51) })
            { int p = Record(expected[lba], (uint)lba, 2048, true, [0]); p += Record(expected[lba].AsSpan(p), 29, 2048, true, [1]); Record(expected[lba].AsSpan(p), (uint)file, file == 50 ? 3u : 2u, false, Encoding.BigEndianUnicode.GetBytes("anchor.bin;1")); }
            foreach (var file in rootFiles) expected[file.Lba][0] = file.Value;
            expected[50][0] = 8; expected[51][0] = 9;
            File.WriteAllBytes(target, Raw(expected, mode));
            var time = new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var matches = new Dictionary<string, SkeletonSourceMatch>(); var entries = new List<SkeletonContentEntry>();
            foreach (var (native, relative, lba, length, value) in rootFiles.Concat(new[] { ("A/ANCHOR.BIN", "a/anchor.bin", 50u, 3u, (byte)8), ("Z/ANCHOR.BIN", "Z/anchor.bin", 51u, 2u, (byte)9) }))
            {
                byte[] bytes = new byte[length]; bytes[0] = value;
                string file = Path.Combine(sources, relative.Replace('/', Path.DirectorySeparatorChar)); File.WriteAllBytes(file, bytes); File.SetLastWriteTimeUtc(file, time.UtcDateTime);
                var e = new SkeletonContentEntry("/" + native, (uint)lba, length, null, null, RequiresSource: true, RecordingTime: time, IsoOriginalPath: "/" + native); entries.Add(e);
                // Exercise the independent table/assignment stage. Equivalent-
                // payload matches now have an earlier shared-app recovery path;
                // collision aliases still require this stage's own source lease.
                matches[e.Path] = new(e, file, "", false, lba < 50 ? "Joliet collision alias + size + timestamp" : "Joliet path -> DIC primary ISO9660 record + exact size", relative);
            }
            var text = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 64\nPath Table Size: 30\nLocation of Occurrence of Path Table: 20\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach (var (name, extent) in new[] { ("\0", 28), ("A", 31), ("Z", 33) }) text.Append($"Length of Directory Identifier: 1\nPosition of Extent: {extent}\nNumber of Upper Directory: 1\nDirectory Identifier: {name}\n\n");
            File.WriteAllText(log, text.ToString()); var capture = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int lba in new[] { 16, 17, 18, 20, 22, 28, 31, 33 }) Dump(capture, lba, data[lba]); File.WriteAllText(main, capture.ToString());
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], obstacle == "md5" ? new string('0', 32) : hashes.Hashes["MD5"], obstacle.EndsWith("sha1", StringComparison.Ordinal) ? new string('0', 40) : hashes.Hashes["SHA-1"], [main])
            { DicSupplementaryDirectoryHints = [new("/", 29, 1, 1), new("/Z", 34, 1, 2), new("/a", 32, 1, 3)] };
            if (obstacle == "capture") inspection = inspection with { DicExactMainInfoLbas = new HashSet<long> { 24 } };
            if (obstacle == "logged") File.WriteAllText(log, text.ToString().Replace("Directory Identifier: A", "Directory Identifier: B"));
            if (obstacle == "extra-folder") Directory.CreateDirectory(Path.Combine(sources, "extra"));
            if (obstacle == "raw-capture") { inspection = inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [24] = Raw(data, mode).AsSpan(24 * 2352, 2352).ToArray() } }; }
            var messages = new List<string>();
            var result = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection, matches, sources,
                progress: new ProgressNow(messages, obstacle == "mutation" ? () => Directory.CreateDirectory(Path.Combine(sources, "changed-after-source-stamp")) : null));
            Assert.True(obstacle is "ok" or "four-pairs" ? result is not null : result is null, string.Join(" | ", messages));
            if (result is not null) { Assert.Contains(messages, m => m.Contains("independent logged PRIMARY path-table policy")); Assert.Equal(File.ReadAllBytes(target), File.ReadAllBytes(result.VerifiedImagePath)); Assert.Equal("sample_b.dat", result.Matches["/SAMPLE~1.DAT"].SourceRelativePath); File.Delete(result.VerifiedImagePath); }
        }
        finally { Directory.Delete(root, true); }
    }
    static void Both(Span<byte> p, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(p, n); BinaryPrimitives.WriteUInt32BigEndian(p[4..], n); }
    static int Table(Span<byte> p, uint extent, byte[] name, bool big) { int n = 8 + name.Length + (name.Length & 1); p = p[..n]; p.Clear(); p[0] = (byte)name.Length; if (big) { BinaryPrimitives.WriteUInt32BigEndian(p[2..], extent); p[7] = 1; } else { BinaryPrimitives.WriteUInt32LittleEndian(p[2..], extent); p[6] = 1; } name.CopyTo(p[8..]); return n; }
    static int Record(Span<byte> p, uint extent, uint size, bool directory, byte[] name) { int n = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); p = p[..n]; p.Clear(); p[0] = (byte)n; Both(p[2..], extent); Both(p[10..], size); p[18] = 110; p[19] = p[20] = p[28] = p[31] = 1; p[25] = directory ? (byte)2 : (byte)0; p[32] = (byte)name.Length; name.CopyTo(p[33..]); return n; }
    static byte[] Raw(byte[][] data, int mode) { var image = new byte[data.Length * 2352]; for (int n = 0; n < data.Length; n++) { if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, data[n], image.AsSpan(n * 2352, 2352)); else SkeletonResurrectionService.BuildMode2Form1Sector(n, data[n], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352)); } return image; }
    static void Dump(StringBuilder text, int lba, byte[] data) { text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel =========="); for (int p = 0; p < 2048; p += 16) text.AppendLine($"{p:X4} : " + string.Join(' ', data.AsSpan(p, 16).ToArray().Select(b => b.ToString("X2")))); }
    [Theory] [InlineData(1)] [InlineData(2)]
    public void JointCompositionCannotChangeKnownBytesRawCapturesOrFaultFrames(int mode)
    {
        var original = Raw([new byte[2048]], mode); int u = mode == 1 ? 16 : 24;
        var replacement = (byte[])original.Clone(); replacement[u + 16] = 199;
        SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
        var patch = new ImageBytePatch(24L * 2352, original, replacement);
        var mask = new bool[2048]; mask[16] = true;
        var i = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
        var known = new Dictionary<long, (byte[] Data, bool[] Known)> { [24] = (new byte[2048], mask) };
        Assert.False(DicSourceCandidateProtection.TestGuard(i, known, []).Allows([patch]));
        known.Clear(); Assert.True(DicSourceCandidateProtection.TestGuard(i, known, []).Allows([patch]));
        Assert.False(DicSourceCandidateProtection.TestGuard(i, known, [24]).Allows([patch]));
        foreach (var guarded in new[] {
            i with { DicExactMainInfoLbas = new HashSet<long> { 24 } },
            i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [24] = original } },
            i with { DicExactZeroSectorLbas = new HashSet<long> { 24 } },
            i with { DicLoggedFill55ExceptHeaderLbas = new HashSet<long> { 24 } },
            i with { DicMode2Form1QFaultLbas = new HashSet<long> { 24 } },
            i with { NoEdcLbas = new HashSet<long> { 24 } },
            i with { DicBlockIndicatorLbas = new HashSet<long> { 24 } } })
            Assert.False(DicSourceCandidateProtection.TestGuard(guarded, known, []).Allows([patch]));
        replacement[12] ^= 1;
        Assert.False(DicSourceCandidateProtection.TestGuard(i, known, []).Allows([patch]));
        replacement[12] ^= 1;
        if (mode == 2) { replacement[16] ^= 1; Assert.False(DicSourceCandidateProtection.TestGuard(i, known, []).Allows([patch])); }
        Assert.False(DicSourceCandidateProtection.TestContext([patch], known, [(24u, 17L)]));
    }

    sealed class ProgressNow(List<string> lines, Action? mutate = null) : IProgress<string>
    { public void Report(string s) { lines.Add(s); if (s.Contains("independent logged PRIMARY path-table policy")) mutate?.Invoke(); } }
}





