namespace DumpToolbox.Core.Tests;

public sealed class DicAliasOrderingModelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyProvenLiteralSiblingsAreExcludedFromNumericFamilies(bool proven)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string[] names = ["marker_long1.bin", "marker_long2.bin", "marker_long3.bin",
                "map_ai_blue.txt", "map_ai_green.txt", "map_ai_grey.txt", "map_ai_tan.txt", "map_ai.txt"];
            int[] sizes = [1, 2, 3, 5, 5, 5, 5, 17];
            var files = names.Select((name, n) => { string path = Path.Combine(root, name); File.WriteAllBytes(path, new byte[sizes[n]]); return new FileInfo(path); }).ToArray();
            var entries = names.Select((_, n) => new SkeletonContentEntry("/DATA/" + (n < 3 ? $"MARKER~{n+1}.BIN" :
                n < 7 ? $"MAP_AI~{n-2}.TXT" : "MAP_AI.TXT"), (uint)(30+n), sizes[n], null, null, RequiresSource:true)).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < 3; n++) matches[entries[n].Path] = new(entries[n], files[n].FullName, "", false, "exact", "Data/"+names[n]);
            matches[entries[7].Path] = new(entries[7], files[7].FullName, "", false,
                proven ? "Joliet tree path (primary-compatible spelling) + exact size" : "unproven", "Data/"+names[7]);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 80,
                entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, files,
                files.ToDictionary(file => file.FullName, file => "Data/"+file.Name), new Dictionary<string,string>{["DATA"]="Data"}, default);
            for (int n = 3; n < 7; n++)
            {
                Assert.Equal(proven, matches.ContainsKey(entries[n].Path));
                if (proven) Assert.Equal(files[n].FullName, matches[entries[n].Path].SourcePath);
            }
            Assert.Equal(files[7].FullName, matches[entries[7].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void IndependentAnchorsSelectCaseInsensitiveStemOrdering()
    {
        Run(["branch.a.gau", "branch.a.2.gau", "branch.b.gau", "Branch.c.gau", "Branch.d.gau"],
            ["BRANCH~1.GAU", "BRANCH~2.GAU", "BRANCH~3.GAU", "BRANCH~4.GAU", "BRANCH~5.GAU"],
            [1, 2, 3, 5, 5], 3, true);
    }

    [Fact]
    public void EquallySupportedOrderingsCannotAssignDifferentMissingNames()
    {
        Run(["marker.a.gau", "marker.b.gau", "marker.c.gau", "branch.a.gau", "branch.a.2.gau"],
            ["MARKER~1.GAU", "MARKER~2.GAU", "MARKER~3.GAU", "BRANCH~1.GAU", "BRANCH~2.GAU"],
            [1, 2, 3, 5, 5], 3, false);
    }

    private static void Run(string[] names, string[] aliases, int[] sizes, int anchorCount, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var files = names.Select((name, n) => { string path = Path.Combine(root, name); File.WriteAllBytes(path, new byte[sizes[n]]); return new FileInfo(path); }).ToArray();
            var entries = aliases.Select((alias, n) => new SkeletonContentEntry("/DATA/" + alias, (uint)(30 + n), sizes[n], null, null, RequiresSource:true)).ToArray();
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < anchorCount; n++) matches[entries[n].Path] = new(entries[n], files[n].FullName, "", false, "exact", "Data/" + names[n]);
            var relative = files.ToDictionary(f => f.FullName, f => "Data/" + f.Name);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 0, 80, entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator);
            SkeletonResurrectionService.MatchProvenNumericAliasRanks(inspection, matches, files, relative,
                new Dictionary<string, string>{["DATA"]="Data"}, default);
            foreach (int n in Enumerable.Range(anchorCount, entries.Length-anchorCount))
            {
                Assert.Equal(expected, matches.ContainsKey(entries[n].Path));
                if (expected) Assert.Equal(files[n].FullName, matches[entries[n].Path].SourcePath);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
