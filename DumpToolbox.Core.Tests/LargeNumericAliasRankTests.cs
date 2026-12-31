namespace DumpToolbox.Core.Tests;

public sealed class LargeNumericAliasRankTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaterCopiedTrailingAliasMustBeIndependentlyProven(bool proveAddition)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string[] names = ["longname.a.dat", "longname.b.dat", "longname.c.dat", "longname.d.dat", "longname.e.dat", "longname.bb.dat"];
            int[] sizes = [10, 11, 12, 12, 14, 15];
            var files = names.Select((name, n) => { string p = Path.Combine(root, name); File.WriteAllBytes(p, new byte[sizes[n]]); return new FileInfo(p); }).ToArray();
            var entries = names.Select((_, n) => new SkeletonContentEntry($"/DATA/LONGNA~{n + 1}.DAT", (uint)(30 + n), sizes[n], null, null, RequiresSource: true)).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (int n in new[] { 0, 1, 4 }.Concat(proveAddition ? [5] : Array.Empty<int>()))
                matches[entries[n].Path] = new(entries[n], files[n].FullName, "", false, "exact", "Data/" + names[n]);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 100, entries, "", 6, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, files,
                files.ToDictionary(f => f.FullName, f => "Data/" + f.Name), new Dictionary<string, string> { ["DATA"] = "Data" }, default);
            Assert.Equal(proveAddition ? 6 : 3, matches.Count);
            if (proveAddition) for (int n = 0; n < entries.Length; n++) Assert.Equal(files[n].FullName, matches[entries[n].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossDirectoryOrderingRequiresIndependentConsistentAnchors(bool conflict)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new List<SkeletonContentEntry>(); var files = new List<FileInfo>();
            var paths = new Dictionary<string, string>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            var parents = new Dictionary<string, string>();
            for (int directory = 0; directory < 4; directory++)
            {
                string parent = $"Dir{directory}"; Directory.CreateDirectory(Path.Combine(root, parent)); parents[parent] = parent;
                for (int n = 0; n < (directory == 3 ? 2 : 3); n++)
                {
                    string name = $"LongName{n:00}.dat", relative = parent + "/" + name;
                    string path = Path.Combine(root, parent, name); int length = directory == 3 ? 2 : n + 10;
                    File.WriteAllBytes(path, new byte[length]); var file = new FileInfo(path); files.Add(file); paths[path] = relative;
                    var entry = new SkeletonContentEntry($"/{parent}/LONGNA~{n + 1}.DAT", (uint)(30 + entries.Count), length, null, null, RequiresSource: true);
                    entries.Add(entry);
                    if (directory != 3) matches[entry.Path] = new(entry, path, "", false, "exact", relative);
                }
            }
            if (conflict) { var entry = entries[0]; matches[entry.Path] = matches[entry.Path] with { SourcePath = files[1].FullName }; }
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 100, entries, "", entries.Count, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, files.ToArray(), paths, parents, default);
            Assert.Equal(conflict ? 9 : 11, matches.Count);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(3, false, true)]
    [InlineData(2, false, false)]
    [InlineData(3, true, false)]
    public void ShrinkingPrefixesNeedConsistentAnchorsAcrossDigitBoundaries(int known, bool conflict, bool expected)
    {
        Run(Enumerable.Range(0, 120).Select(n => (Name: $"LongName{n:000}.dat", Alias: Alias("LONGNA", n + 1))).ToArray(),
            [0, 9, 99], known, conflict, expected);
    }

    [Fact]
    public void SharedShortenedPrefixesContinueCounterWhileFreshPrefixKeepsFirstAlias()
    {
        var names = Enumerable.Range(0, 110).Select(n => (Name: $"abcde0_{n:000}.dat", Alias: Alias("ABCDE0", n + 1)))
            .Concat(Enumerable.Range(0, 20).Select(n => (Name: $"abcde1_{n:000}.dat", Alias: n == 0 ? "ABCDE1~1.DAT" : $"ABCD~{110 + n}.DAT"))).ToArray();
        Run(names, [9, 99, 119], 3, false, true);
    }

    private static string Alias(string prefix, int n) => prefix[..Math.Min(prefix.Length, 7 - n.ToString().Length)] + $"~{n}.DAT";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexedOwnershipRetainsLiteralSourceClaimsAndSameExtentSharing(bool sameExtent)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var files = Enumerable.Range(0, 120).Select(n => { string p = Path.Combine(root, $"LongName{n:000}.dat"); File.WriteAllBytes(p, [1, 2]); return new FileInfo(p); }).ToArray();
            var entries = Enumerable.Range(0, 120).Select(n => new SkeletonContentEntry("/DATA/" + Alias("LONGNA", n + 1), 30, 2, null, null, RequiresSource: true)).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (int n in new[] { 0, 9, 99 }) matches[entries[n].Path] = new(entries[n], files[n].FullName, "", false, "exact", "Data/" + files[n].Name);
            var owner = new SkeletonContentEntry("/DATA/OWNER.DAT", sameExtent ? 30u : 80u, 2, null, null, RequiresSource: true);
            matches[owner.Path] = new(owner, files[40].FullName, "", false, "exact", "Data/" + files[40].Name);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 1000, entries.Append(owner).ToArray(), "", 121, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, files,
                files.ToDictionary(f => f.FullName, f => "Data/" + f.Name), new Dictionary<string, string> { ["DATA"] = "Data" }, default);
            Assert.Equal(sameExtent, matches.ContainsKey(entries[40].Path));
            Assert.Equal(files[40].FullName, matches[owner.Path].SourcePath);
            Assert.Equal(sameExtent ? 121 : 120, matches.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Run((string Name, string Alias)[] names, int[] anchors, int known, bool conflict, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sources = names.Select(n => { string p = Path.Combine(root, n.Name); File.WriteAllBytes(p, [1, 2]); return new FileInfo(p); }).ToArray();
            var entries = names.Select(n => new SkeletonContentEntry("/DATA/" + n.Alias, 30, 2, null, null, RequiresSource: true)).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < known; n++)
            {
                int index = anchors[n], source = conflict && n == 0 ? index + 1 : index;
                matches[entries[index].Path] = new(entries[index], sources[source].FullName, "", false, "exact", "Data/" + sources[source].Name);
            }
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 1000, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, sources,
                sources.ToDictionary(f => f.FullName, f => "Data/" + f.Name), new Dictionary<string, string> { ["DATA"] = "Data" }, default);
            Assert.Equal(expected ? names.Length : known, matches.Count);
            if (expected) for (int n = 0; n < names.Length; n++) Assert.Equal(sources[n].FullName, matches[entries[n].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }
}
