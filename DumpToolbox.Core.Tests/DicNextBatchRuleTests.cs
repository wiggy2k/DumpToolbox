using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicNextBatchRuleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneBasedCollisionPayloadRequiresAllCompatibleSourcesToBeIdentical(bool different)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string a = Path.Combine(root, "ABCDEFGH.TXT"), b = Path.Combine(root, "ABCDEFGH_long.txt");
            File.WriteAllBytes(a, [1, 2]); File.WriteAllBytes(b, [1, different ? (byte)3 : (byte)2]);
            var entry = new SkeletonContentEntry("/ABCDEFG1.TXT", 30, 2, null, null, RequiresSource: true);
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            var files = new[] { new FileInfo(a), new FileInfo(b) };
            SkeletonResurrectionService.MatchEquivalentDicPayloads(inspection, matches, files,
                files.ToDictionary(f => f.FullName, f => f.Name), new Dictionary<string, string> { [""] = "" }, default);
            Assert.Equal(different ? 0 : 1, matches.Count);
            if (!different)
            {
                Assert.Equal(SkeletonResurrectionService.EquivalentDicPayloadMatchMethod, matches[entry.Path].MatchMethod);
                Assert.Null(matches[entry.Path].SourceRelativePath);
            }
            Assert.False(SkeletonResurrectionService.DonorJolietPathMatchesIsoCollisionAlias("ABCDEFGH.TXT", "ABCDEFG1.TXT"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void CompleteNeroOrderModelRequiresIndependentOrderAnchors(int orderAnchors, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string filesRoot = Path.Combine(root, "files"); Directory.CreateDirectory(filesRoot);
        try
        {
            string image = Path.Combine(root, "skeleton.iso"); var bytes = new byte[40 * 2048];
            bytes[16 * 2048] = 1; "CD001"u8.CopyTo(bytes.AsSpan(16 * 2048 + 1)); bytes[16 * 2048 + 6] = 1;
            Encoding.ASCII.GetBytes("NERO BURNING ROM").CopyTo(bytes, 16 * 2048 + 574); File.WriteAllBytes(image, bytes);
            var entries = Enumerable.Range(0, 10).Select(n => new SkeletonContentEntry($"/NAME{n:0000}.DAT", (uint)(20 + n), 2, null, null, RequiresSource: true)).ToArray();
            var paths = entries.Select(e => Path.Combine(filesRoot, e.Path.TrimStart('/'))).ToArray();
            foreach (string path in paths) File.WriteAllBytes(path, [1, 2]);
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < entries.Length; n++)
            {
                int source = n == 8 ? 9 : n == 9 ? 8 : n;
                matches[entries[n].Path] = new(entries[n], paths[source], "", false,
                    n < orderAnchors ? "Joliet Level-1 collision directory: source lexical rank -> DIC extent rank + exact per-pair size" : "Joliet tree path (primary-compatible spelling) + exact size", Path.GetFileName(paths[source]));
            }
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Cooked2048, 2048, 0, 40, entries, "", 10, 0, SkeletonSourceKind.DiscImageCreator);
            var plans = SkeletonResurrectionService.BuildNeroAliasPlans(inspection, matches, filesRoot, default);
            Assert.Equal(expected, plans.Count > 0);
            if (expected) Assert.Equal(paths[8], plans[0][entries[8].Path].SourcePath);
            Assert.Equal(paths[9], matches[entries[8].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }
}
