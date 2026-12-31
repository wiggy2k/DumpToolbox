using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietEscapedLinebreakTests
{
    [Theory]
    [InlineData("v3w9x.exe", "v3w9x-QuakeIII.exe", -1)]
    [InlineData("GK.ICO", "GK.exe", -1)]
    [InlineData("l.JPG", "l.htm", -1)]
    [InlineData("Same", "Same", 0)]
    public void CompleteComparatorIncludesFullIdentifierTies(string a, string b, int sign)
        => Assert.Equal(sign, Math.Sign(DicJolietNativeNamespace.CompareStemThenIdentifier(a, b)));

    [Theory]
    [InlineData(1, null)] [InlineData(2, null)]
    [InlineData(1, "shared")] [InlineData(2, "shared")]
    [InlineData(1, "CRC32")] [InlineData(1, "MD5")] [InlineData(2, "SHA-1")]
    [InlineData(1, "no strong hash")] [InlineData(2, "capture")]
    [InlineData(1, "missing source")] [InlineData(2, "image source")]
    [InlineData(1, "wrong physical order")] [InlineData(2, "noncanonical escape")]
    [InlineData(1, "ambiguous zero")] [InlineData(2, "native missing")]
    [InlineData(1, "LF")] [InlineData(2, "partial capture")]
    [InlineData(1, "source payload")] [InlineData(2, "invalid MD5")]
    [InlineData(1, "MD5 only")] [InlineData(2, "SHA-1 only")]
    public async Task OrdinarySourceAndNativeOrderingRequireEveryHash(int mode, string? fault)
    {
        using var f = await Fixture.Create(mode, fault == "LF"); var i = f.Inspection;
        if (fault == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (fault == "MD5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (fault == "SHA-1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (fault == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (fault == "invalid MD5") i = i with { ExpectedImageMd5 = "invalid" };
        if (fault == "MD5 only") i = i with { ExpectedImageSha1 = null };
        if (fault == "SHA-1 only") i = i with { ExpectedImageMd5 = null };
        if (fault == "capture") i = i with { DicExactMainInfoLbas = new HashSet<long> { 21 } };
        if (fault == "native missing") i = i with { CompanionPaths = [] };
        if (fault == "missing source") f.Matches.Remove(f.Entries[0].Path);
        if (fault == "image source") f.Matches[f.Entries[0].Path] = f.Matches[f.Entries[0].Path] with { SourceImageLba = 40 };
        if (fault == "wrong physical order")
            i = i with { Entries = f.Entries.Select(e => e.Path == "/GK.ICO" ? e with { ExtentLba = 41 } : e.Path == "/GK.EXE" ? e with { ExtentLba = 40 } : e).ToArray() };
        if (fault == "noncanonical escape") File.Move(f.ControlFile, Path.Combine(f.Sources, "__DIC_HOST_49636f6e0d"));
        if (fault == "ambiguous zero") File.WriteAllBytes(Path.Combine(f.Sources, DiscExtractionHostNames.Encode("Also\n")), []);
        if (fault == "source payload") File.WriteAllBytes(f.Matches[f.Entries[0].Path].SourcePath, [9, 9, 9]);
        if (fault == "partial capture")
        {
            byte[] frame = File.ReadAllBytes(f.Image).AsSpan(21 * 2352, 2352).ToArray();
            CdPregapScrambleService.ScrambleSectorInPlace(frame); var shifted = new byte[2352]; frame.AsSpan(0, 1328).CopyTo(shifted.AsSpan(1024));
            var text = new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n");
            DicJolietPrimaryExtentTests.Dump(text, 21, shifted); File.AppendAllText(Path.Combine(f.Root, "disc_mainInfo.txt"), text.ToString());
            var known = DicLogImportService.ReadFillEvidence(i, default)[21]; Assert.True(known.Known[70]); Assert.False(known.Known[1900]);
        }
        byte[] before = File.ReadAllBytes(f.Image);
        byte[]? proposed = null;
        var messages = new List<string>(); var progress = new Immediate(messages, () =>
        {
            string? candidate = Directory.EnumerateFiles(f.Root, "candidate.bin", SearchOption.AllDirectories).SingleOrDefault();
            if (candidate is not null) proposed = File.ReadAllBytes(candidate);
        });
        bool accepted = fault == "shared"
            ? await new DicRebuildRecoveryService().TryRecoverAsync(i, new(f.Image, 6, 0, before.Length), f.Matches, f.Sources, f.Current, true, f.Baseline, progress) == true
            : await new DicJolietEscapedLinebreakRecoveryService().TryRecoverAsync(i, f.Image, f.Matches, f.Sources, f.Current, f.Baseline, progress) is not null;
        string delta = proposed is null ? "no candidate" : string.Join(",", Enumerable.Range(0, f.Target.Length).Where(n => f.Target[n] != proposed[n]).Take(16).Select(n => $"{n/2352}:{n%2352}={f.Target[n]:X2}/{proposed[n]:X2}"));
        Assert.True(accepted == (fault is null or "shared" or "LF" or "MD5 only" or "SHA-1 only"), string.Join(" | ", messages) + " | " + delta);
        Assert.Equal(accepted ? f.Target : before, File.ReadAllBytes(f.Image));
        Assert.Empty(Directory.GetDirectories(f.Root, "*.linebreak-*"));
        Assert.Equal("Icon", f.Matches["/ICON_"].SourceRelativePath);
    }

    private sealed class Immediate(List<string> lines, Action action) : IProgress<string>
    { public void Report(string value) { lines.Add(value); if (value.Contains("Checking one source/log-derived candidate")) action(); } }
    private sealed class Fixture : IDisposable
    {
        internal string Root = Path.Combine(Path.GetTempPath(), "linebreak-test-" + Guid.NewGuid().ToString("N"));
        internal string Sources => Path.Combine(Root, "files"); internal string Image => Path.Combine(Root, "image.bin");
        internal bool Lf;
        internal string ControlFile => Path.Combine(Sources, DiscExtractionHostNames.Encode(Lf ? "Icon\n" : "Icon\r"));
        internal SkeletonInspectionResult Inspection = null!; internal DicJolietNameUpdateResult Current = null!;
        internal Dictionary<string, SkeletonSourceMatch> Matches = []; internal List<SkeletonContentEntry> Entries = [];
        internal HashCalculationResult Baseline = null!; internal byte[] Target = [];
        internal static async Task<Fixture> Create(int mode, bool lf = false)
        {
            var f = new Fixture { Lf = lf }; Directory.CreateDirectory(f.Sources);
            var pages = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            foreach (int l in new[] { 16, 17 })
            {
                var p = pages[l]; p[0] = (byte)(l == 16 ? 1 : 2); "CD001"u8.CopyTo(p.AsSpan(1)); p[6] = 1;
                Both(p.AsSpan(80), 64); Both(p.AsSpan(132), 10); p[129] = p[130] = 8;
                p[120] = p[123] = p[124] = p[127] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(140), (uint)(l == 16 ? 24 : 19));
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(148), (uint)(l == 16 ? 25 : 20));
                Record(p.AsSpan(156), (uint)(l == 16 ? 29 : 21), 2048, 2, [0]);
                "TOAST ISO 9660 BUILDER COPYRIGHT (C) 1997 ADAPTEC, INC. - HAVE A NICE DAY"u8.CopyTo(p.AsSpan(574));
            }
            "%/@"u8.CopyTo(pages[17].AsSpan(88)); pages[18][0] = 255; "CD001"u8.CopyTo(pages[18].AsSpan(1)); pages[18][6] = 1;
            foreach (int l in new[] { 19, 20, 24, 25 })
            {
                var p = pages[l]; p[0] = 1; uint extent = (uint)(l is 19 or 20 ? 21 : 29);
                if (l is 19 or 24) { BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(2), extent); p[6] = 1; }
                else { BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(2), extent); p[7] = 1; }
            }
            foreach (int l in new[] { 21, 29 }) { Record(pages[l], (uint)l, 2048, 2, [0]); Record(pages[l].AsSpan(34), (uint)l, 2048, 2, [1]); }
            var files = new[] { ("GK.ICO", "gk.ICO", 40u, 3), ("GK.EXE", "gk.exe", 41u, 4),
                ("V3W9X.EXE", "v3w9x.exe", 42u, 5), ("V3W9X_Q.EXE", "v3w9x-QuakeIII.exe", 43u, 6), ("ICON_", "Icon", 44u, 0), ("OTHER", "Other", 44u, 0) };
            foreach (var (native, name, lba, length) in files)
            {
                string path = name == "Icon" ? f.ControlFile : Path.Combine(f.Sources, name); byte[] data = Enumerable.Repeat((byte)lba, length).ToArray();
                File.WriteAllBytes(path, data); data.CopyTo(pages[lba], 0);
                File.SetLastWriteTimeUtc(path, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                var e = new SkeletonContentEntry("/" + native, lba, length, null, null, RequiresSource: length > 0,
                    RecordingTime: new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), IsoOriginalPath: "/" + native);
                f.Entries.Add(e); f.Matches[e.Path] = new(e, path, "", false, "Generic hash-trial naming candidate: test source", name);
            }
            int at = 68;
            foreach (int index in new[] { 1, 0, 3, 2, 4, 5 })
            { var v = files[index]; Record(pages[29].AsSpan(at), v.Item3, (uint)v.Item4, 0, Encoding.ASCII.GetBytes(v.Item1)); at += pages[29][at]; }
            File.WriteAllBytes(f.Image, Raw(pages, mode));
            string main = Path.Combine(f.Root, "disc_mainInfo.txt"), log = Path.Combine(f.Root, "disc_volDesc.txt");
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (int l in new[] { 16, 17, 24, 25, 29 }) DicJolietPrimaryExtentTests.Dump(text, l, pages[l]); File.WriteAllText(main, text.ToString());
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 64\nPath Table Size: 10\nLocation of Occurrence of Path Table: 24\nLength of Directory Record: 34\nLocation of Extent: 29\nData Length: 2048\nFile Flags: 2\nLength of File Identifier: 1\nFile Identifier: \0\n");
            File.AppendAllText(log, "========== LBA[000024, 0x00018]: Path Table Record ==========\nLength of Directory Identifier: 1\nLength of Extended Attribute Record: 0\nPosition of Extent: 29\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n\n");
            f.Inspection = new(f.Image, log, SkeletonImageKind.Raw2352, 2352, 0, 64, f.Entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [main]);
            f.Current = await new DicLogImportService().ApplyMatchedJolietNamesAsync(f.Inspection, f.Matches, f.Sources, true,
                recordOrderingOverride: JolietRecordOrdering.CaseSensitiveUcs2Identifier,
                pathTableOrderingOverride: JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                namingVariation: new(JolietRecordOrdering.CaseSensitiveUcs2Identifier, JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
                    false, JolietNameShortening.Preserve, false));
            Assert.True(f.Current.Updated);
            // Independent expected root: explicit filename order, preserved native fields,
            // and the terminal CR supplied by the escaped ordinary source name.
            byte[] baseline = File.ReadAllBytes(f.Image); int user = mode == 1 ? 16 : 24;
            var body = baseline.AsSpan(21 * 2352 + user, 2048).ToArray(); var expected = body.AsSpan(0, 68).ToArray().Concat(new byte[1980]).ToArray();
            at = 68;
            foreach (int index in new[] { 4, 5, 0, 1, 2, 3 })
            { var v = files[index]; Record(expected.AsSpan(at), v.Item3, (uint)v.Item4, 0, Encoding.BigEndianUnicode.GetBytes(index == 4 ? lf ? "Icon\n" : "Icon\r" : v.Item2)); at += expected[at]; }
            f.Target = baseline.ToArray(); expected.CopyTo(f.Target, 21 * 2352 + user);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(f.Target.AsSpan(21 * 2352, 2352));
            string target = Path.Combine(f.Root, "expected.bin"); File.WriteAllBytes(target, f.Target);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            f.Inspection = f.Inspection with { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] };
            f.Baseline = await new HashCalculationService().CalculateAsync(f.Image, new()); return f;
        }
        private static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
        private static void Record(Span<byte> b, uint lba, uint bytes, byte flags, byte[] name)
        { b[0] = (byte)(33 + name.Length + (name.Length % 2 == 0 ? 1 : 0)); Both(b[2..], lba); Both(b[10..], bytes); b[18] = 100; b[19] = b[20] = b[28] = b[31] = 1; b[25] = flags; b[32] = (byte)name.Length; name.CopyTo(b[33..]); }
        private static byte[] Raw(byte[][] p, int mode)
        { byte[] raw = new byte[p.Length * 2352]; for (int l = 0; l < p.Length; l++) Iso2BinService.BuildRawSectorFromCooked(p[l], raw.AsSpan(l * 2352, 2352), l, mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1); return raw; }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
