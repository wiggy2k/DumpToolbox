namespace DumpToolbox.Core.Tests;

public sealed class PlainNumericAliasPlanTests
{
    [Theory]
    [InlineData("complete", true)]
    [InlineData("missing-zero", false)]
    [InlineData("nonzero-source", false)]
    [InlineData("extra-native", false)]
    [InlineData("fixed-owner", false)]
    [InlineData("no-target", false)]
    [InlineData("wrong-source-kind", false)]
    [InlineData("unrelated-missing", false)]
    public void EmptyFilesConsumeNamesWithoutSupplyingPayloadAnchors(string scenario, bool accepted)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            string[] names = ["filelist1", "filelist2", "filelist3"];
            for (int n = 0; n < names.Length; n++)
            {
                string source = Path.Combine(root, names[n]); File.WriteAllBytes(source, n == 0 ? [1, 2, 3] : []);
                var entry = new SkeletonContentEntry("/" + (n == 0 ? "FILELIST" : "FILELIS" + (n + 1)), 30, n == 0 ? 3 : 0, null, null, RequiresSource: n == 0);
                entries.Add(entry);
                if (n == 0) matches[entry.Path] = new(entry, source, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", names[n]);
            }
            if (scenario == "missing-zero") File.Delete(Path.Combine(root, names[2]));
            if (scenario == "nonzero-source") File.WriteAllBytes(Path.Combine(root, names[1]), [7]);
            if (scenario == "extra-native") entries.Add(new("/FILELIS4", 30, 0, null, null));
            if (scenario == "fixed-owner")
            {
                var owner = new SkeletonContentEntry("/OTHER", 30, 0, null, null); entries.Add(owner);
                matches[owner.Path] = new(owner, Path.Combine(root, names[1]), "", false, "exact", names[1]);
            }
            var inspection = new SkeletonInspectionResult(Path.Combine(root, "unused.bin"), "", SkeletonImageKind.Raw2352,
                2352, 0, 50, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator, "12345678", new string('1',32));
            if (scenario == "no-target") inspection = inspection with { ExpectedImageMd5 = null };
            if (scenario == "wrong-source-kind") inspection = inspection with { SourceKind = SkeletonSourceKind.Redumper };
            if (scenario == "unrelated-missing") entries.Add(new("/UNRELATED.BIN", 40, 3, null, null, RequiresSource: true));
            Assert.Empty(SkeletonResurrectionService.BuildPlainNumericAliasPlans(inspection, matches, root, default, true));
            var plans = SkeletonResurrectionService.BuildPlainNumericAliasPlans(inspection, matches, root, default, true, includeEmptyFiles: true);
            Assert.Equal(accepted, plans.Count > 0);
            if (accepted)
            {
                var plan = Assert.Single(plans);
                Assert.Equal(names[1], plan[entries[1].Path].SourceRelativePath);
                Assert.Equal(names[2], plan[entries[2].Path].SourceRelativePath);
                Assert.Equal(3, plan.Values.Select(m => m.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.False(matches.ContainsKey(entries[1].Path));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void StemNumberingKeepsShortVectorBeforeItsLongerPunctuationNames(bool wrongLength)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "sources"); Directory.CreateDirectory(sources);
            var anchor = new SkeletonContentEntry("/ANCHOR.BIN", 90, 1, null, null, RequiresSource: true);
            string anchorPath = Path.Combine(sources, "Anchor.bin"); File.WriteAllBytes(anchorPath, [1]);
            var entries = new List<SkeletonContentEntry> { anchor };
            var matches = new Dictionary<string, SkeletonSourceMatch> { [anchor.Path] = new(anchor, anchorPath, "", false, "literal source", "Anchor.bin") };
            string[] names = ["GIZMO_SCALE_+X.3da", "GIZMO_SCALE_+X+Y.3da", "GIZMO_SCALE_+X+Y+Z.3da", "GIZMO_SCALE_+X+Y-Z.3da"];
            for (int n = 0; n < names.Length; n++)
            {
                int length = n < 2 ? 1795 : 2619;
                File.WriteAllBytes(Path.Combine(sources, names[n]), new byte[wrongLength && n == 2 ? 2620 : length]);
                entries.Add(new("/" + (n == 0 ? "GIZMO_SC" : "GIZMO_S" + (n + 1)) + ".3DA", (uint)(100+n), length, null, null, RequiresSource: true));
            }
            var i = new SkeletonInspectionResult(Path.Combine(root,"unused.bin"), "unused", SkeletonImageKind.Raw2352, 2352, 0, 200, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            { ExpectedImageCrc32 = "12345678", ExpectedImageMd5 = new string('1',32) };
            var plans = SkeletonResurrectionService.BuildPlainNumericAliasPlans(i,matches,sources,default,true);
            if (wrongLength) { Assert.Empty(plans); return; }
            var plan = Assert.Single(plans);
            for(int n=0;n<names.Length;n++) Assert.Equal(names[n],plan[entries[n+1].Path].SourceRelativePath);
        }
        finally { Directory.Delete(root,true); }
    }

    [Theory][InlineData(2)][InlineData(3)]
    public void UnanchoredCandidateOptInStillRequiresEveryUnrelatedPayload(int familySize)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "sources"); Directory.CreateDirectory(sources);
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            foreach (var row in new[] { ("Anchor.bin", "ANCHOR.BIN", 1), ("chapters.html", "CHAPTERS.HTM", 3), ("chapters_001.html", "CHAPTER2.HTM", 3), ("chapters_002.html", "CHAPTER3.HTM", 3) })
            {
                if (familySize == 2 && row.Item1 == "chapters_002.html") continue;
                string path = Path.Combine(sources, row.Item1); File.WriteAllBytes(path, new byte[row.Item3]);
                var e = new SkeletonContentEntry("/" + row.Item2, (uint)(100 + entries.Count), row.Item3, null, null, RequiresSource: true); entries.Add(e);
                if (row.Item1 == "Anchor.bin") matches[e.Path] = new(e, path, "", false, "literal source", row.Item1);
            }
            var i = new SkeletonInspectionResult(Path.Combine(root, "unused.bin"), "unused", SkeletonImageKind.Raw2352, 2352, 0, 200, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            { ExpectedImageCrc32 = "12345678", ExpectedImageMd5 = new string('1', 32) };
            Assert.Empty(SkeletonResurrectionService.BuildPlainNumericAliasPlans(i, matches, sources, default));
            Assert.Single(SkeletonResurrectionService.BuildPlainNumericAliasPlans(i, matches, sources, default, true));
            entries.Add(new("/UNRELATED.BIN", 120, 9, null, null, RequiresSource: true));
            Assert.Empty(SkeletonResurrectionService.BuildPlainNumericAliasPlans(i, matches, sources, default, true));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("closed")][InlineData("one-anchor")][InlineData("missing-source")]
    [InlineData("extra-native")][InlineData("contradiction")][InlineData("no-target")]
    [InlineData("redumper")][InlineData("different-size")]
    [InlineData("unrelated-missing")][InlineData("unrelated-hash")]
    public void ClosedPlainCollisionSequenceProducesOnlyHashTrialPlans(string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string sources = Path.Combine(root, "sources"), folder = Path.Combine(sources, "Catalog"); Directory.CreateDirectory(folder);
            string[] names = ["chapters.html", "chapters_001.html", "chapters_100.html", "chapters_300.html", "chapters_400.html", "chapters_900.html"];
            int[] lengths = [31, 3, 57, 3, 3, 3];
            var entries = new List<SkeletonContentEntry>(); var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < names.Length; n++)
            {
                string path = Path.Combine(folder, names[n]); File.WriteAllBytes(path, new byte[lengths[n]]);
                string alias = n == 0 ? "CHAPTERS.HTM" : "CHAPTER" + (n + 1) + ".HTM";
                var entry = new SkeletonContentEntry("/CATALOG/" + alias, (uint)(100 + n), lengths[n], null, null, RequiresSource: true, IsoOriginalPath: "/CATALOG/" + alias);
                entries.Add(entry);
                bool anchor = n is 0 or 2;
                matches[entry.Path] = new(entry, anchor ? path : Path.Combine(folder, names[1]), "", false,
                    anchor ? "Same-directory exact size + unique DIC recording timestamp" : SkeletonResurrectionService.EquivalentDicPayloadMatchMethod,
                    anchor ? "Catalog/" + names[n] : null);
            }
            if (fault == "one-anchor") matches[entries[2].Path] = matches[entries[2].Path] with { SourceRelativePath = null, MatchMethod = SkeletonResurrectionService.EquivalentDicPayloadMatchMethod };
            if (fault == "missing-source") File.Delete(Path.Combine(folder, names[^1]));
            if (fault == "extra-native") entries.Add(new("/CATALOG/CHAPTER7.HTM", 107, 3, null, null, RequiresSource: true));
            if (fault == "contradiction") matches[entries[1].Path] = matches[entries[1].Path] with { SourceRelativePath = "Catalog/" + names[3], SourcePath = Path.Combine(folder, names[3]), MatchMethod = "exact" };
            if (fault == "different-size") File.WriteAllBytes(Path.Combine(folder, names[4]), new byte[4]);
            if (fault == "unrelated-missing") entries.Add(new("/OTHER/MISSING.BIN", 120, 7, null, null, RequiresSource: true));
            if (fault == "unrelated-hash") entries.Add(new("/OTHER/HASHED.BIN", 121, 7, new string('a', 40), null, RequiresSource: false));
            var inspection = new SkeletonInspectionResult(Path.Combine(root, "unused.bin"), "unused", SkeletonImageKind.Raw2352, 2352, 0, 200, entries, "", 0, 0,
                fault == "redumper" ? SkeletonSourceKind.Redumper : SkeletonSourceKind.DiscImageCreator)
            { ExpectedImageCrc32 = "12345678", ExpectedImageMd5 = fault == "no-target" ? null : new string('1', 32) };
            var plans = SkeletonResurrectionService.BuildPlainNumericAliasPlans(inspection, matches, sources, CancellationToken.None);
            if (fault != "closed") { Assert.Empty(plans); return; }
            var plan = Assert.Single(plans);
            for (int n = 0; n < names.Length; n++)
            {
                Assert.Equal(Path.Combine(folder, names[n]), plan[entries[n].Path].SourcePath);
                Assert.Equal("Catalog/" + names[n], plan[entries[n].Path].SourceRelativePath);
                if (n is not (0 or 2)) Assert.StartsWith(SkeletonResurrectionService.GenericNamingCandidate, plan[entries[n].Path].MatchMethod);
            }
            Assert.Null(matches[entries[1].Path].SourceRelativePath);
        }
        finally { Directory.Delete(root, true); }
    }
}
