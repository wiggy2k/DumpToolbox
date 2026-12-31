namespace DumpToolbox.Core.Tests;

public sealed class DicAmbiguousSourceRecoveryTests
{
    [Theory]
    [InlineData(4, true)]
    [InlineData(3, false)]
    public void ResidualAliasRevisitsAnAlreadyClaimedCompatibleSibling(int competingLength, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string selected = Path.Combine(root, "dialog32.wav");
            File.WriteAllBytes(selected, new byte[4]);
            File.WriteAllBytes(Path.Combine(root, "dialog33.wav"), new byte[competingLength]);
            var entry = new SkeletonContentEntry("/DIALOG34.WAV", 30, 4, null, null);
            var match = new SkeletonSourceMatch(entry, selected, "", false,
                "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", "dialog32.wav");
            Assert.Equal(expected, DicAmbiguousSourceRecoveryService.NeedsIdentitySearch(match));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task HashedZeroByteNamesBecomeIdentityOnlyMatches()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "files", "DIR"));
        try
        {
            string image = Path.Combine(root, "image.iso"), files = Path.Combine(root, "files");
            File.WriteAllBytes(image, new byte[40 * 2048]);
            File.WriteAllBytes(Path.Combine(files, "DIR", "ANCHOR.DAT"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(files, "DIR", "Zero name"), []);
            var anchor = new SkeletonContentEntry("/DIR/ANCHOR.DAT", 30, 3, null, null, RequiresSource: true);
            var zero = new SkeletonContentEntry("/DIR/HASH~7D.", 31, 0, null, null, RequiresSource: false);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Cooked2048,
                2048, 0, 40, [anchor, zero], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, files, true);
            Assert.Equal("DIR/Zero name", matches[zero.Path].SourceRelativePath!.Replace('\\', '/'));
            Assert.False(matches[zero.Path].Entry.RequiresSource);
            Assert.True(matches[zero.Path].Entry.IsEmpty);
            Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity(matches[zero.Path].MatchMethod));
        }
        finally { Directory.Delete(root, true); }
    }
    private static SkeletonSourceMatch Candidate(string entry, string source)
        => new(new SkeletonContentEntry(entry, 30, 67, null, null), source, "", false);

    [Theory]
    [InlineData(255, false)]
    [InlineData(2, true)]
    [InlineData(0, null)]
    public void DescriptorEvidenceMustProveAbsenceOfSupplementaryTrees(byte nextType, bool? expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            var image = new byte[32 * 2048];
            image[16 * 2048] = 1; "CD001"u8.CopyTo(image.AsSpan(16 * 2048 + 1));
            image[17 * 2048] = nextType; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1));
            File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Cooked2048,
                2048, 0, 32, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            Assert.Equal(expected, DicAmbiguousSourceRecoveryService.HasSupplementaryDescriptor(inspection));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimaryOnlyDiscsResolvePayloadAssignmentsWithoutSynthesizingJoliet(bool formatter)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(source, "rsc"));
        try
        {
            string skeleton = Path.Combine(root, "skeleton.iso"), target = Path.Combine(root, "target.iso");
            byte[] blank = PrimaryOnlyImage();
            await File.WriteAllBytesAsync(skeleton, blank);
            byte[] a = [1, 2, 3, 4], b = [5, 6, 7, 8];
            string anchorPath = Path.Combine(source, "rsc", "anchor.txt"), aPath = Path.Combine(source, "rsc", "longname_a.dat"), bPath = Path.Combine(source, "rsc", "longname_b.dat");
            await File.WriteAllBytesAsync(anchorPath, [42]); await File.WriteAllBytesAsync(aPath, a); await File.WriteAllBytesAsync(bPath, b);
            var anchor = new SkeletonContentEntry("/RSC/ANCHOR.TXT", 30, 1, null, null, RequiresSource: true);
            var first = new SkeletonContentEntry("/RSC/LONGNA~1.DAT", 31, 4, null, null, RequiresSource: true);
            var second = new SkeletonContentEntry("/RSC/LONGNA~2.DAT", 32, 4, null, null, RequiresSource: true);
            if (formatter) SkeletonResurrectionService.BuildRepeatedTextSystemArea("Produced by Meridian Data, Inc. Personal Scribe v1.2a  copyright 1991-1993", 15).CopyTo(blank, 0);
            blank[30 * 2048] = 42; b.CopyTo(blank, 31 * 2048); a.CopyTo(blank, 32 * 2048);
            await File.WriteAllBytesAsync(target, blank);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Cooked2048,
                2048, 0, 40, [anchor, first, second], "", 3, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            var matches = new Dictionary<string, SkeletonSourceMatch>
            { [anchor.Path] = new(anchor, anchorPath, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", "rsc/anchor.txt") };
            Assert.False(DicAmbiguousSourceRecoveryService.HasSupplementaryDescriptor(inspection));
            var recovered = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection, matches, source);
            Assert.NotNull(recovered);
            Assert.False(recovered.JolietUpdate.Updated);
            Assert.Equal(bPath, recovered.Matches[first.Path].SourcePath);
            Assert.Equal(aPath, recovered.Matches[second.Path].SourcePath);
            Assert.Equal(blank, await File.ReadAllBytesAsync(recovered.VerifiedImagePath));
            File.Delete(recovered.VerifiedImagePath);
        }
        finally { Directory.Delete(root, true); }

        static byte[] PrimaryOnlyImage()
        {
            var image = new byte[40 * 2048];
            var pvd = image.AsSpan(16 * 2048, 2048);
            pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pvd[80..], 40);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pvd[84..], 40);
            image[17 * 2048] = 255; "CD001"u8.CopyTo(image.AsSpan(17 * 2048 + 1)); image[17 * 2048 + 6] = 1;
            return image;
        }
    }

    [Fact]
    public void EnumeratesBijectiveAssignmentsWithoutClaimingSharedSourcesTwice()
    {
        var candidates = new Dictionary<string, SkeletonSourceMatch[]>
        {
            ["A"] = [Candidate("A", "left.gif"), Candidate("A", "right.gif")],
            ["B"] = [Candidate("B", "left.gif"), Candidate("B", "right.gif")]
        };
        var options = DicAmbiguousSourceRecoveryService.EnumerateAssignments(["A", "B"], candidates, 10, default)!;
        Assert.Equal(2, options.Count);
        Assert.All(options, option => Assert.Equal(2, option.Values.Select(m => m.SourcePath).Distinct().Count()));
        Assert.Contains(options, option => option["A"].SourcePath == "left.gif" && option["B"].SourcePath == "right.gif");
        Assert.Contains(options, option => option["A"].SourcePath == "right.gif" && option["B"].SourcePath == "left.gif");
        Assert.Null(DicAmbiguousSourceRecoveryService.EnumerateAssignments(["A", "B"], candidates, 1, default));
    }

    [Fact]
    public void HonorsCandidateEdgesAndCancellation()
    {
        var candidates = new Dictionary<string, SkeletonSourceMatch[]>
        {
            ["A"] = [Candidate("A", "left.gif")],
            ["B"] = [Candidate("B", "left.gif"), Candidate("B", "right.gif")]
        };
        var option = Assert.Single(DicAmbiguousSourceRecoveryService.EnumerateAssignments(["A", "B"], candidates, 10, default)!);
        Assert.Equal("right.gif", option["B"].SourcePath);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => DicAmbiguousSourceRecoveryService.EnumerateAssignments(["A", "B"], candidates, 10, cancellation.Token));
    }

    [Fact]
    public void OnlyVerifiedAmbiguityMatchesSupplyTrustedJolietIdentities()
    {
        Assert.True(DicLogImportService.MatchMethodProvesJolietIdentity("DIC whole-image hash-verified ambiguous source"));
        Assert.False(DicLogImportService.MatchMethodProvesJolietIdentity("DIC whole-image hash ambiguity candidate"));
        Assert.False(DicLogImportService.MatchMethodTrustsRelativePath("DIC whole-image hash ambiguity candidate"));
        Assert.True(DicLogImportService.MatchedJolietPathCanBeUsed("rsc/CityBlosCULvlChng2a.bik", "/RSC/CITYBLO2.BIK",
            "Joliet collision alias -> DIC primary ISO9660 record + exact unique size", false));
    }

    [Fact]
    public void LeadingDotFilesCanUseAnEmptyStemAndThreeCharacterIsoExtension()
    {
        Assert.True(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath("rsc/.DS_Store", "RSC/.DS_"));
        Assert.True(DicLogImportService.SourceJolietPathMatchesPrimaryEntry("rsc/.DS_Store", "RSC/.DS_"));
        Assert.False(SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath("rsc/.DS_Store", "OTHER/.DS_"));
        Assert.False(SkeletonResurrectionService.DotFileProjectsToPrimary(".DS_Store", ".ABC"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdenticalCandidatesSupplyPayloadsWithoutInventingJolietNames(bool identical)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(source, "rsc"));
        try
        {
            string skeleton = Path.Combine(root, "image.bin");
            await File.WriteAllBytesAsync(skeleton, new byte[40 * 2048]);
            await File.WriteAllBytesAsync(Path.Combine(source, "rsc", "anchor.txt"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(source, "rsc", "title_movieHigh.bik"), [4, 5, 6, 7]);
            await File.WriteAllBytesAsync(Path.Combine(source, "rsc", "title_movieLow.bik"), [4, 5, 6, identical ? (byte)7 : (byte)8]);
            SkeletonContentEntry[] entries =
            [
                new("/RSC/ANCHOR.TXT", 30, 3, null, null, RequiresSource: true),
                new("/RSC/TITLE_MO.BIK", 31, 4, null, null, RequiresSource: true),
                new("/RSC/TITLE_M2.BIK", 32, 4, null, null, RequiresSource: true)
            ];
            var inspection = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Cooked2048, 2048,
                0, 40, entries, "TEST", 3, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, source, true);
            Assert.Equal(identical ? 3 : 1, matches.Count);
            if (identical)
            {
                foreach (var entry in entries.Skip(1))
                {
                    Assert.Equal(SkeletonResurrectionService.EquivalentDicPayloadMatchMethod, matches[entry.Path].MatchMethod);
                    Assert.Null(matches[entry.Path].SourceRelativePath);
                }
                var result = await new SkeletonResurrectionService().ResurrectAsync(inspection, matches, Path.Combine(root, "rebuilt.bin"), false);
                Assert.Equal(0, result.MissingEntries);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WindowsTrimmedNamesAreIndependentAlternativesAndNeverRenameSources()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string folder = new('a', 63);
        Directory.CreateDirectory(Path.Combine(root, folder));
        try
        {
            var match = Candidate("/SHORT/COPYING.", Path.Combine(root, folder, "COPYING")) with
            {
                SourceRelativePath = folder + "/COPYING"
            };
            var basis = new Dictionary<string, SkeletonSourceMatch> { [match.Entry.Path] = match };
            var alternatives = DicAmbiguousSourceRecoveryService.ExtractionNameAlternatives(basis, root, default)!;
            Assert.Equal(4, alternatives.Count);
            Assert.Empty(alternatives[0]);
            Assert.Contains(alternatives, a => a.TryGetValue(match.Entry.Path, out var m) && m.SourceRelativePath == folder + " /COPYING");
            Assert.Contains(alternatives, a => a.TryGetValue(match.Entry.Path, out var m) && m.SourceRelativePath == folder + "/COPYING.");
            Assert.Contains(alternatives, a => a.TryGetValue(match.Entry.Path, out var m) && m.SourceRelativePath == folder + " /COPYING.");
            Assert.All(alternatives.SelectMany(a => a.Values), m => Assert.Equal(match.SourcePath, m.SourcePath));
            Assert.Equal(folder + "/COPYING", basis[match.Entry.Path].SourceRelativePath);
        }
        finally { Directory.Delete(root, true); }
    }
}
