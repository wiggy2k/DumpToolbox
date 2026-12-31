namespace DumpToolbox.Core.Tests;
public class DicGenericMatchingRulesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrimoCounterUsesAllSiblingsAndLiteralSpacePrefix(bool wrongCounter)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Assets"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, ".DS_Store"), [1]);
            File.WriteAllBytes(Path.Combine(root, "7 wonders.dbd"), [2]);
            File.WriteAllBytes(Path.Combine(root, "MJ_Setup.exe.manifest"), [3]);
            Assert.Equal(!wrongCounter, SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "7 wonders.dbd", wrongCounter ? "70W_0003.DBD" : "70W_0002.DBD", primoLiteralPrefix: true));
            Assert.Equal(!wrongCounter, SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "MJ_Setup.exe.manifest", wrongCounter ? "MJ__0005.MAN" : "MJ__0004.MAN", primoLiteralPrefix: true));
            Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "7 wonders.dbd", "70W_0001.DBD"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("PRIMODVD 2.1 - BUILD 2.1.002", 1, true)]
    [InlineData("PRIMODVD 2.1 - BUILD 2.1.002", 2, false)]
    [InlineData("", 1, false)]
    [InlineData("OTHER WRITER", 1, false)]
    public async Task WriterEvidenceSelectsPrimoLiteralPrefixRatherThanElidingSpaces(string application, int counter, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(source, "Subfolder"));
        try
        {
            byte[] image = new byte[40 * 2048];
            image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1)); image[16 * 2048 + 6] = 1;
            System.Text.Encoding.ASCII.GetBytes(application).CopyTo(image, 16 * 2048 + 574);
            string path = Path.Combine(root, "image.iso"); File.WriteAllBytes(path, image);
            File.WriteAllBytes(Path.Combine(source, "Anchor.txt"), [1]); File.WriteAllBytes(Path.Combine(source, "Other.bin"), [2, 3]);
            File.WriteAllBytes(Path.Combine(source, "7 wonders.dbd"), [4, 5, 6]);
            var entry = Entry($"/70W_{counter:X4}.DBD", 3);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Cooked2048, 2048, 0, 40,
                [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, source, true);
            Assert.Equal(expected, matches.TryGetValue(entry.Path, out var match) &&
                DicLogImportService.MatchMethodProvesJolietIdentity(match.MatchMethod));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("extra file", false)]
    [InlineData("ambiguous folder", false)]
    [InlineData("wrong prefix", false)]
    [InlineData("conflicting payload", false)]
    [InlineData("competing logged folder", false)]
    public void CompleteOpaqueParentNeedsIndependentUniqueFolderEvidence(string obstacle, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(root, "bildersturm_eut"); Directory.CreateDirectory(folder);
        try
        {
            string jpg = Path.Combine(folder, "bildersturm_eut.jpg"), html = Path.Combine(folder, "bildersturm_eut.html");
            File.WriteAllBytes(jpg, [1, 2, 3]); File.WriteAllBytes(html, [4, 5, 6, 7]);
            if (obstacle == "extra file") File.WriteAllBytes(Path.Combine(folder, "other.dat"), [8]);
            if (obstacle == "ambiguous folder")
            {
                string other = Path.Combine(root, "bildersturm_gun"); Directory.CreateDirectory(other);
                File.WriteAllBytes(Path.Combine(other, "bildersturm_gun.jpg"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(other, "bildersturm_gun.html"), [4, 5, 6, 7]);
            }
            string parent = obstacle == "wrong prefix" ? "/ZZ4DCF~1/" : "/BI4DCF~1/";
            var first = Entry(parent + "BILDER~1.JPG", 3); var second = Entry(parent + "BILDER~1.HTM", 4);
            var matches = new Dictionary<string, SkeletonSourceMatch>
            {
                [first.Path] = new(first, jpg, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", "bildersturm_eut/bildersturm_eut.jpg"),
                [second.Path] = new(second, obstacle == "conflicting payload" ? jpg : html, "", false,
                    "Joliet path -> DIC primary ISO9660 record + exact size", "bildersturm_eut/bildersturm_eut.html")
            };
            FileInfo[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
            var paths = files.ToDictionary(f => f.FullName, f => Path.GetRelativePath(root, f.FullName).Replace('\\', '/'));
            SkeletonContentEntry[] entries = obstacle == "competing logged folder"
                ? [first, second, Entry("/BIFFFF~1/BILDER~1.JPG", 3), Entry("/BIFFFF~1/BILDER~1.HTM", 4)] : [first, second];
            SkeletonResurrectionService.MatchCompleteOpaqueAliasParents(Inspection(entries), matches, files, paths, default);
            Assert.Equal(expected, matches.Values.All(m => m.MatchMethod == SkeletonResurrectionService.CompleteOpaqueParentMatchMethod));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOnlyChildrenKeepUniqueSourceCasingFromAProvenAncestor(bool ambiguous)
    {
        var anchor = new SkeletonContentEntry("/SHORT/ANCHOR.DAT", 30, 1, null, null);
        var empty = new SkeletonContentEntry("/SHORT/EMPTY/DIR.DAT", 31, 0, null, null);
        var matches = new Dictionary<string, SkeletonSourceMatch>
        {
            [anchor.Path] = new(anchor, "unused", "", false, "DICSimulator PREFIX3_HEX_ORDINAL_PATH_CHAIN", "Readable/Anchor.dat")
        };
        string[] paths = ambiguous ? ["/Readable/Empty/dir.dat", "/Readable/EMPTY/DIR.DAT"] : ["/Readable/Empty/dir.dat"];
        Assert.Equal(ambiguous ? null : paths[0], DicLogImportService.TryResolveZeroLengthJolietPath(empty.Path, [anchor, empty], matches, paths));
    }

    [Theory]
    [InlineData("Media Support/Cursor Asset.x32", "MEDIASUP/CURSORAS.X32", true)]
    [InlineData("Media Support/Text Asset.x32", "MEDIASUP/TEXTASSE.X32", true)]
    [InlineData("Media Support/Cursor Options.x32", "MEDIASUP/CURSORAS.X32", false)]
    public void ElidedSeparatorsCanPrecedeLevelOneTruncation(string source, string primary, bool expected)
        => Assert.Equal(expected, SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(source, primary));

    [Fact]
    public void HexOrdinalPrefixRetainsUnderscoresAndStillVerifiesTheCounter()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "anchor.ico"), [1]);
            File.WriteAllBytes(Path.Combine(root, "xy_disabled.ico"), [2]);
            Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root, "xy_disabled.ico", "XY__0002.ICO"));
            Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root, "xy_disabled.ico", "XY__0001.ICO"));
            Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root, "xy_disabled.ico", "XYD_0002.ICO"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void OrdinaryTildeProjectionIsNotHexOrdinalEvidence()
        => Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget("unused",
            "Folder/Longname02.dat", "FOLDER/LONGNA~1.DAT"));
    [Fact]
    public void HexOrdinalIdentityChecksCountersAndCountsDirectories()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Demonstration folder"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "Anchor.txt"), [1]);
            string folder = Path.Combine(root, "Demonstration folder");
            File.WriteAllBytes(Path.Combine(folder, ".DS_Store"), [2]);
            File.WriteAllBytes(Path.Combine(folder, "Expanded.exe.manifest"), [3]);
            Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "Demonstration folder/Expanded.exe.manifest", "DEM_0002/EXP_0002.MAN"));
            Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "Demonstration folder/Expanded.exe.manifest", "DEM_0001/EXP_0002.MAN"));
            Assert.False(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "Demonstration folder/Expanded.exe.manifest", "DEM_0002/EXP_0003.MAN"));
            Assert.True(SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(root,
                "Demonstration folder/.DS_Store", "DEM_0002/_0001.DS_"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(3, false)]
    public async Task EarlyPayloadProjectionGetsTrustedNamesOnlyAfterCounterValidation(int counter, bool trusted)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string files = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(files, "Subfolder"));
        try
        {
            string image = Path.Combine(root, "image.iso"); File.WriteAllBytes(image, new byte[40 * 2048]);
            File.WriteAllBytes(Path.Combine(files, "Anchor.txt"), [1]);
            File.WriteAllBytes(Path.Combine(files, "Other.bin"), [2, 3]);
            File.WriteAllBytes(Path.Combine(files, "Wonderful_Setup.exe"), [4, 5, 6]);
            var entry = Entry($"/WON_{counter:X4}.EXE", 3);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Cooked2048,
                2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, files, true);
            Assert.Equal(trusted, matches.TryGetValue(entry.Path, out var match) &&
                DicLogImportService.MatchMethodProvesJolietIdentity(match.MatchMethod));
            if (trusted) Assert.Equal("DICSimulator PREFIX3_HEX_ORDINAL_PATH_CHAIN", matches[entry.Path].MatchMethod);
        }
        finally { Directory.Delete(root, true); }
    }
    private static SkeletonInspectionResult Inspection(SkeletonContentEntry[] entries) => new("unused.bin", "", SkeletonImageKind.Raw2352, 2352, 0, 100, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
    private static SkeletonContentEntry Entry(string path, int length) => new(path, 30, length, null, null, RequiresSource: true);
    [Theory]
    [InlineData(3, false, true)]
    [InlineData(2, false, false)]
    [InlineData(3, true, false)]
    public void NumericRanksRequireThreeConsistentAnchors(int anchorCount, bool contradiction, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(root);
        try
        {
            string[] names = ["AnchorA.bin", "AnchorB.bin", "AnchorC.bin", "ButtonA.bmp", "ButtonB.bmp"];
            var lengths = new[] { 1, 2, 3, 5, 5 }; var sources = names.Select((name, n) => { string p = Path.Combine(root, name); File.WriteAllBytes(p, new byte[lengths[n]]); return new FileInfo(p); }).ToArray();
            var entries = new[] { Entry("/DATA/ANCHOR~1.BIN", 1), Entry("/DATA/ANCHOR~2.BIN", 2), Entry("/DATA/ANCHOR~3.BIN", 3), Entry("/DATA/BUTTON~1.BMP", 5), Entry("/DATA/BUTTON~2.BMP", 5) };
            var matches = new Dictionary<string, SkeletonSourceMatch>(); for (int n = 0; n < anchorCount; n++) matches[entries[n].Path] = new(entries[n], sources[contradiction && n == 0 ? 1 : n].FullName, "", false, "exact", "Data/" + names[n]);
            var paths = sources.ToDictionary(f => f.FullName, f => "Data/" + f.Name); SkeletonResurrectionService.MatchProvenNumericAliasRanks(Inspection(entries), matches, sources, paths, new Dictionary<string, string> { { "DATA", "Data" } }, default);
            Assert.Equal(expected, matches.ContainsKey(entries[3].Path)); Assert.Equal(expected, matches.ContainsKey(entries[4].Path));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void LargeEquivalentFilesAreComparedThroughTheirLastByte(bool different, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(root);
        try
        {
            int size = 17 * 1024 * 1024; var sources = new[] { "Large application.exe", "Large application1.exe" }.Select(n => { string p = Path.Combine(root, n); using (var f = File.Create(p)) f.SetLength(size); return new FileInfo(p); }).ToArray();
            if (different) { using var f = File.OpenWrite(sources[1].FullName); f.Position = size - 1; f.WriteByte(1); }
            var entries = new[] { Entry("/APPS/LARGEA~1.EXE", size), Entry("/APPS/LARGEA~2.EXE", size) }; var matches = new Dictionary<string, SkeletonSourceMatch>();
            SkeletonResurrectionService.MatchEquivalentDicPayloads(Inspection(entries), matches, sources, sources.ToDictionary(f => f.FullName, f => "Apps/" + f.Name), new Dictionary<string, string>(), default);
            Assert.Equal(expected ? 2 : 0, matches.Count); Assert.All(matches.Values, m => Assert.Null(m.SourceRelativePath));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void AccentedAliasesKeepLettersAndRejectOtherPrefixes()
    {
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath("Board Games/Jürgen Bermann.htm", "BOARDG~1/JÜRGEN~1.HTM"));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath("Board Games/Jorgen Bermann.htm", "BOARDG~1/JÜRGEN~1.HTM"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(14)]
    public void XaTailSurvivesNamespaceSpecificZeroPadding(int padding)
    {
        byte[] tail = [0, 0, 0, 0, 9, 17, (byte)'X', (byte)'A', 195, 0, 0, 0, 0, 0];
        var padded = new byte[padding + tail.Length];
        tail.CopyTo(padded, padding);
        Assert.Equal(tail, DicLogImportService.GetSemanticXaSystemUse(padded));
        if (padding > 0)
        {
            padded[0] = 1;
            Assert.Null(DicLogImportService.GetSemanticXaSystemUse(padded));
        }
    }

    [Theory]
    [InlineData("Joliet collision alias -> DIC primary ISO9660 record + exact unique size")]
    [InlineData("DICSimulator WINDOWS_NT_HASHED_83_PATH_CHAIN_EXACT")]
    public void CollisionAliasesWithCompetingLiteralNamesRequireHashVerification(string method)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        try
        {
            string literal = Path.Combine(root, "TARGET_3.DA_"), alias = Path.Combine(root, "TARGET_4.DA_");
            File.WriteAllBytes(literal, [1, 2]); File.WriteAllBytes(alias, [3, 4]);
            var match = new SkeletonSourceMatch(Entry("/GAMES/TARGET_3.DA_", 2), alias, "", false,
                method, "Games/TARGET_4.DA_");
            Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match, default));
            Assert.False(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match with { SourcePath = literal }, default));
            File.Delete(literal);
            Assert.False(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match, default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExtractionPreservesEmptyFoldersAndOrdinaryFileTimes()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        try
        {
            byte[] image = BuildImage();
            string source = Path.Combine(root, "disc.iso"), output = Path.Combine(root, "files");
            File.WriteAllBytes(source, image);
            await new DicDonorImageService().ExtractAllAsync(source, output);
            Assert.True(Directory.Exists(Path.Combine(output, "EMPTY")));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(output, "DATA.TXT")));
            Assert.Equal(new DateTime(2000, 1, 2, 3, 4, 6, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(output, "DATA.TXT")));
        }
        finally { Directory.Delete(root, true); }

        static byte[] BuildImage()
        {
            byte[] image = new byte[40 * 2048];
            var pvd = image.AsSpan(16 * 2048, 2048);
            pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            Both(pvd[80..], 40); pvd[128] = 0; pvd[129] = 8; pvd[130] = 8;
            Record(pvd[156..], 20, 2048, 2, [0]);
            image[17 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1));
            var directory = image.AsSpan(20 * 2048, 2048);
            int offset = Record(directory, 20, 2048, 2, [0]);
            offset += Record(directory[offset..], 20, 2048, 2, [1]);
            offset += Record(directory[offset..], 22, 2048, 2, "EMPTY"u8);
            Record(directory[offset..], 21, 1, 0, "DATA.TXT;1"u8);
            image[21 * 2048] = 42;
            var empty = image.AsSpan(22 * 2048, 2048);
            offset = Record(empty, 22, 2048, 2, [0]);
            Record(empty[offset..], 20, 2048, 2, [1]);
            return image;
        }
        static void Both(Span<byte> field, uint value)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(field, value);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(field[4..], value);
        }
        static int Record(Span<byte> target, uint extent, uint size, byte flags, ReadOnlySpan<byte> name)
        {
            int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
            target[0] = (byte)length; Both(target[2..], extent); Both(target[10..], size);
            new byte[] { 100, 1, 2, 3, 4, 6, 0 }.CopyTo(target[18..]); target[25] = flags;
            target[28] = 1; target[31] = 1; target[32] = (byte)name.Length; name.CopyTo(target[33..]);
            return length;
        }
    }
}


