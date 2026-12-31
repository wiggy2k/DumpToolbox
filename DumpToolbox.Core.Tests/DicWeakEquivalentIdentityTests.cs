namespace DumpToolbox.Core.Tests;

public sealed class DicWeakEquivalentIdentityTests
{
    [Theory]
    [InlineData("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", false, true)]
    [InlineData("Same-directory exact size + DIC-proven local extent/name bracket", false, true)]
    [InlineData("DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP", false, true)]
    [InlineData("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", true, false)]
    [InlineData("exact", false, false)]
    [InlineData("DIC whole-image hash-verified ambiguous source", false, false)]
    public void EqualAliasPayloadCompetitorPreventsWeakNamePromotion(string method, bool different, bool demoted)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var files = new[] { "ExpandedBlue.det", "ExpandedGreen.det" }.Select((name, index) =>
            {
                string path = Path.Combine(root, name); File.WriteAllBytes(path, [(byte)(different ? index : 7), 8]);
                File.SetLastWriteTimeUtc(path, new DateTime(2000 + index, 1, 1)); return new FileInfo(path);
            }).ToArray();
            var e = new SkeletonContentEntry("/SYSTEM/EXPAND~7.DET", 30, 2, null, null) { RequiresSource = true };
            var other = e with { Path = "/SYSTEM/EXPAND~8.DET", ExtentLba = 31 };
            var matches = new Dictionary<string, SkeletonSourceMatch>
            {
                [e.Path] = new(e, files[0].FullName, "", false, method, "System/" + files[0].Name),
                [other.Path] = new(other, files[1].FullName, "", false, method, "System/" + files[1].Name)
            };
            SkeletonResurrectionService.RecheckWeakEquivalentDicIdentities(matches, files,
                files.ToDictionary(f => f.FullName, f => "System/" + f.Name), default);
            Assert.Equal(demoted, matches[e.Path].SourceRelativePath is null);
            Assert.Equal(demoted, matches[other.Path].SourceRelativePath is null);
            Assert.Equal(files[0].FullName, matches[e.Path].SourcePath);
            if (demoted)
            {
                Assert.Equal(SkeletonResurrectionService.EquivalentDicPayloadMatchMethod, matches[e.Path].MatchMethod);
                Assert.True(DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(matches[e.Path]));
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
