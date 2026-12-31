namespace DumpToolbox.Core.Tests;

public sealed class DicProvenParentRescanTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrailingUnderscoreFamilyRequiresClosedLiteralBijection(bool extra)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new[] { Entry("/HELP/IMAGE74.JPG", 2, 31), Entry("/HELP/IMAGE74_.JPG", 2, 32), Entry("/HELP/OTHER~1.DAT", 3, 33) };
            string[] names = extra ? ["image74.jpg", "image74_.jpg", "image74__.jpg", "Other long name.dat"]
                : ["image74.jpg", "image74_.jpg", "Other long name.dat"];
            var files = names.Select(n => { string p = Path.Combine(root, n); File.WriteAllBytes(p, new byte[n.EndsWith(".dat") ? 3 : 2]); return new FileInfo(p); }).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            var added = SkeletonResurrectionService.MatchProvenParentLiteralFiles(Inspection("unused", entries), matches, files,
                files.ToDictionary(f => f.FullName, f => "help/" + f.Name), new Dictionary<string, string> { ["HELP"] = "help" }, null, default);
            Assert.Equal(extra ? 0 : 2, added.Count);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiteralEightCharacterTruncationRequiresCompleteBijection(bool collision)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string[] names = collision ? ["a-state-blue.bmp", "b-state-green.bmp", "a-state-brown.bmp"] : ["a-state-blue.bmp", "b-state-green.bmp"];
            var sources = names.Select(name => { string path = Path.Combine(root, name); File.WriteAllBytes(path, [1, 2]); return new FileInfo(path); }).ToArray();
            var entries = new[] { Entry("/OPAQUE/A-STATE-.BMP", 2, 30), Entry("/OPAQUE/B-STATE-.BMP", 2, 31) };
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            SkeletonResurrectionService.MatchCompleteTruncatedLiteralParents(Inspection("unused", entries), matches, sources,
                sources.ToDictionary(f => f.FullName, f => "Readable/" + f.Name), new Dictionary<string, string> { ["OPAQUE"] = "Readable" });
            Assert.Equal(collision ? 0 : 2, matches.Count);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosedLiteralAliasPairRepairsSwappedProjectionOnlyWithoutExtraSources(bool extra)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string[] names = extra ? ["base001a.dat", "base001a_extra.dat", "base001a_other.dat"] : ["base001a.dat", "base001a_extra.dat"];
            var files = names.Select(name => { string p = Path.Combine(root, name); File.WriteAllBytes(p, [1, 2]); return new FileInfo(p); }).ToArray();
            var entries = new[] { Entry("/DIR/BASE001A.DAT", 2, 30), Entry("/DIR/BASE00~1.DAT", 2, 31) };
            var matches = new Dictionary<string, SkeletonSourceMatch>
            {
                [entries[0].Path] = new(entries[0], files[1].FullName, "", false, "projection", "Folder/" + names[1]),
                [entries[1].Path] = new(entries[1], files[0].FullName, "", false, "projection", "Folder/" + names[0])
            };
            SkeletonResurrectionService.MatchClosedLiteralAliasPairs(Inspection("unused", entries), matches, files,
                files.ToDictionary(f => f.FullName, f => "Folder/" + f.Name), new Dictionary<string, string> { ["DIR"] = "Folder" });
            Assert.Equal(files[extra ? 1 : 0].FullName, matches[entries[0].Path].SourcePath);
            if (!extra) Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity(matches[entries[0].Path].MatchMethod));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(null)]
    [InlineData("plate_blue.bmp")]
    [InlineData("Plate longer name.bmp")]
    public void LiteralNumberedFamilyDoesNotRequireUnrelatedNamesToRemainLiteral(string? extraRelatedName)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new[] { Entry("/OPAQUE/PLATE_1.BMP", 2, 31), Entry("/OPAQUE/PLATE_2.BMP", 2, 32), Entry("/OPAQUE/LONGUN~1.DAT", 3, 33) };
            string[] names = extraRelatedName is not null ? ["plate_1.bmp", "plate_2.bmp", "Long unrelated name.dat", extraRelatedName]
                : ["plate_1.bmp", "plate_2.bmp", "Long unrelated name.dat"];
            var sources = names.Select(name => { string path = Path.Combine(root, name); File.WriteAllBytes(path, new byte[name.EndsWith(".dat") ? 3 : 2]); return new FileInfo(path); }).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            var added = SkeletonResurrectionService.MatchProvenParentLiteralFiles(Inspection("unused", entries), matches, sources,
                sources.ToDictionary(file => file.FullName, file => "Readable folder/"+file.Name),
                new Dictionary<string,string>{["OPAQUE"]="Readable folder"}, null, default);
            Assert.Equal(extraRelatedName is not null ? 0 : 2, added.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LateParentEvidenceUnlocksSameSizeLiteralChildren()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string files = Path.Combine(root, "files"), parent = Path.Combine(files, "Collection - Z", "Program - Y");
        Directory.CreateDirectory(Path.Combine(parent, "WIN32S"));
        try
        {
            var time = new DateTimeOffset(1996, 3, 4, 5, 6, 8, TimeSpan.Zero);
            foreach (var pair in new[] { ("ANCHOR.BIN", 1), ("WIN32S/FIRST.BIN", 2), ("WIN32S/SECOND.BIN", 2) })
            {
                string path = Path.Combine(parent, pair.Item1.Replace('/', Path.DirectorySeparatorChar));
                File.WriteAllBytes(path, new byte[pair.Item2]); File.SetLastWriteTimeUtc(path, time.UtcDateTime);
            }
            string image = Path.Combine(root, "image.iso"); File.WriteAllBytes(image, new byte[80 * 2048]);
            var entries = new[] { Entry("/QXWRTY/APPXYZ/ANCHOR.BIN", 1, 30, time),
                Entry("/QXWRTY/APPXYZ/WIN32S/FIRST.BIN", 2, 31, time), Entry("/QXWRTY/APPXYZ/WIN32S/SECOND.BIN", 2, 32, time) };
            var inspection = Inspection(image, entries);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, files, true, false, false);
            Assert.Equal(3, matches.Count);
            foreach (var entry in entries.Skip(1))
            {
                Assert.Equal(SkeletonResurrectionService.ProvenParentLiteralMatchMethod, matches[entry.Path].MatchMethod);
                Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity(matches[entry.Path].MatchMethod));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("no anchor")]
    [InlineData("wrong size")]
    [InlineData("claimed source")]
    [InlineData("colliding long name")]
    public void UnprovenOrConflictingLiteralCandidatesRemainUnresolved(string conflict)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var target = Entry("/OPAQUE/DATA_1.DAT", 2, 31);
            string path = Path.Combine(root, "DATA_1.DAT"); File.WriteAllBytes(path, new byte[conflict == "wrong size" ? 3 : 2]);
            var sources = new List<FileInfo> { new(path) };
            var paths = new Dictionary<string, string> { [path] = "Readable folder/DATA_1.DAT" };
            if (conflict == "colliding long name")
            {
                string longPath = Path.Combine(root, "Data longer name.dat"); File.WriteAllBytes(longPath, new byte[2]);
                sources.Add(new(longPath)); paths[longPath] = "Readable folder/Data longer name.dat";
            }
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            if (conflict == "claimed source") matches["/OTHER/CLAIM.DAT"] = new(Entry("/OTHER/CLAIM.DAT", 2, 40), path, "", false);
            var map = new Dictionary<string, string>(); if (conflict != "no anchor") map["OPAQUE"] = "Readable folder";
            Assert.Empty(SkeletonResurrectionService.MatchProvenParentLiteralFiles(Inspection("unused", [target]), matches,
                sources.ToArray(), paths, map, null, default));
            Assert.False(matches.ContainsKey(target.Path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CompleteLiteralSiblingTreePreservesNumericLookingNames()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new[] { Entry("/OPAQUE/P_850.NL_", 2, 31), Entry("/OPAQUE/P_857.NL_", 2, 32) };
            var files = entries.Select(e => { string path = Path.Combine(root, Path.GetFileName(e.Path)); File.WriteAllBytes(path, new byte[2]); return new FileInfo(path); }).ToArray();
            var paths = files.ToDictionary(f => f.FullName, f => "Readable folder/" + f.Name);
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            Assert.Equal(2, SkeletonResurrectionService.MatchProvenParentLiteralFiles(Inspection("unused", entries), matches,
                files, paths, new Dictionary<string, string> { ["OPAQUE"] = "Readable folder" }, null, default).Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ConflictingObservedParentMappingsDoNotBecomeAnchors()
    {
        var matches = new[] {
            new SkeletonSourceMatch(Entry("/OPAQUE/A.BIN", 1, 30), "a", "", false, SourceRelativePath:"First folder/A.BIN"),
            new SkeletonSourceMatch(Entry("/OPAQUE/B.BIN", 2, 31), "b", "", false, SourceRelativePath:"Second folder/B.BIN") };
        Assert.Empty(SkeletonResurrectionService.BuildDicProvenParentMap(matches, new Dictionary<string, string>()));
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("different payload", false)]
    [InlineData("no parent", false)]
    [InlineData("external claim", false)]
    public void ClosedLiteralCyclesCanRepairOnlyEquivalentPayloadIdentities(string obstacle, bool repaired)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new[] { Entry("/DIR/FIRST.PIC", 2, 30), Entry("/DIR/OTHER.PIC", 2, 31) };
            var files = entries.Select(e => new FileInfo(Path.Combine(root, Path.GetFileName(e.Path)))).ToArray();
            File.WriteAllBytes(files[0].FullName, [1, 2]); File.WriteAllBytes(files[1].FullName, obstacle == "different payload" ? [2, 3] : [1, 2]);
            var paths = files.ToDictionary(f => f.FullName, f => "Readable/" + f.Name);
            var matches = new Dictionary<string, SkeletonSourceMatch>
            {
                [entries[0].Path] = new(entries[0], files[1].FullName, "", false, SourceRelativePath: paths[files[1].FullName]),
                [entries[1].Path] = new(entries[1], files[0].FullName, "", false, SourceRelativePath: paths[files[0].FullName])
            };
            if (obstacle == "external claim") matches["/OTHER/CLAIM"] = new(Entry("/OTHER/CLAIM", 2, 40), files[0].FullName, "", false);
            var parents = new Dictionary<string, string>(); if (obstacle != "no parent") parents["DIR"] = "Readable";
            SkeletonResurrectionService.RepairEquivalentLiteralCycles(Inspection("unused", entries), matches, files, paths, parents);
            Assert.Equal(files[repaired ? 0 : 1].FullName, matches[entries[0].Path].SourcePath);
            Assert.Equal(files[repaired ? 1 : 0].FullName, matches[entries[1].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }

    private static SkeletonContentEntry Entry(string path, int length, uint lba, DateTimeOffset? time = null)
        => new(path, lba, length, null, null, RequiresSource:true, RecordingTime:time);
    private static SkeletonInspectionResult Inspection(string path, SkeletonContentEntry[] entries)
        => new(path, "", SkeletonImageKind.Cooked2048, 2048, 0, 80, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
}
