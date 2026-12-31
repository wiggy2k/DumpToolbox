using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicEofSlackRecoveryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ShiftedEmptyAllocationCombinesWithPartialEofAndRequiresStrongHashes(bool wrongMd5, bool sharedLiveSector, bool initialTrials)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            const int eofLba = 2700, emptyLba = 2701, count = 2703;
            var image = new byte[count * 2352]; var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8);
            Encoding.ASCII.GetBytes("EASY CD CREATOR 5.3 (031)").CopyTo(pvd, 574); Frame(image, 16, pvd);
            var donor = new byte[2048]; new Random(742).NextBytes(donor);
            Frame(image, eofLba - 2592, donor); Frame(image, emptyLba - 2592, donor);
            var payload = new byte[2048]; Array.Fill(payload, (byte)71, 0, 2000); Frame(image, eofLba, payload); Frame(image, emptyLba, new byte[2048]);
            var expected = (byte[])image.Clone(); donor.AsSpan(2000, 48).CopyTo(payload.AsSpan(2000)); Frame(expected, eofLba, payload);
            var empty = new byte[2048]; donor.AsSpan(2040 - (emptyLba % 27) * 4, 8).CopyTo(empty.AsSpan(2040)); Frame(expected, emptyLba, empty);
            string baseline = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin"); File.WriteAllBytes(baseline, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var entries = new List<SkeletonContentEntry> { new("/source", 108, 4096, null, null), new("/partial", eofLba, 2000, null, null), new("/empty", emptyLba, 0, null, null) };
            if (sharedLiveSector) entries.Add(new("/live", emptyLba, 2048, null, null));
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Raw2352, 2352, 0, count, entries, "", 3, 0,
                SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            if (initialTrials)
            {
                var method = typeof(SkeletonResurrectionService).GetMethod("TryEofSlackRulesAgainstExpectedHashes",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var rule = new EofSlackRule("test", "cached", "EASY CD CREATOR", "", "*", 2592, "TEST", EofSlackApplyMode.HashTrial, 27, -4);
                method.Invoke(null, [inspection, new Dictionary<string, SkeletonSourceMatch>(), baseline, new[] { rule }, null, null, CancellationToken.None]);
            }
            else
            {
                var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, new Dictionary<string, SkeletonSourceMatch>(), baseline);
                Assert.Equal(!wrongMd5 && !sharedLiveSector, result is not null);
            }
            Assert.Equal(!wrongMd5 && !sharedLiveSector ? expected : image, File.ReadAllBytes(baseline));
            Assert.Equal(sharedLiveSector ? null : 2040, DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, emptyLba));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, true)]
    public async Task MetadataAndEofRecipeAreAcceptedTogetherOnlyWithEveryStrongHash(bool wrongMd5, bool currentLayoutOnly, bool referenceProof, bool metadataProof)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = new byte[83 * 2352]; var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8);
            Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd, 574);
            Frame(image, 16, pvd);
            var donor = new byte[2048]; new Random(123).NextBytes(donor); Frame(image, 56, donor);
            var payload = new byte[2048]; Array.Fill(payload, (byte)0x71, 0, 64); Frame(image, 80, payload);
            Frame(image, 19, new byte[2048]); byte[] before = image.AsSpan(19 * 2352, 2352).ToArray();
            var expected = (byte[])image.Clone(); donor.AsSpan(64).CopyTo(payload.AsSpan(64)); Frame(expected, 80, payload);
            var metadata = new byte[2048]; if (!currentLayoutOnly) metadata[100] = 7; Frame(expected, 19, metadata);
            string baseline = Path.Combine(root, "baseline.bin"), target = Path.Combine(root, "target.bin");
            File.WriteAllBytes(baseline, image); File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(baseline, "", SkeletonImageKind.Raw2352, 2352, 0, 83,
                [new("/FILE.DAT", 80, 64, null, null, RequiresSource: false)], "", 1, 0, SkeletonSourceKind.DiscImageCreator,
                hashes.Hashes["CRC32"], wrongMd5 ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"]);
            if (currentLayoutOnly)
            {
                var messages = new List<string>();
                var baselineHashes = await new HashCalculationService().CalculateAsync(baseline, new());
                var matched = await new DicRebuildRecoveryService().TryRecoverAsync(inspection,
                    new(baseline, 1, 0, image.Length), new Dictionary<string, SkeletonSourceMatch>(), root,
                    new(true, 1, 0, 1, "test", []), false, baselineHashes, progress: new Inline(messages.Add),
                    referenceVerifiedFileEndSlackOnly: referenceProof,
                    referenceVerifiedIsoMetadataMatches: metadataProof);
                Assert.Equal(!wrongMd5, matched);
                if (wrongMd5 && !referenceProof && !metadataProof)
                    Assert.Contains(messages, m => m.Contains("Joliet variation fallback has been removed"));
                Assert.DoesNotContain(messages, m => System.Text.RegularExpressions.Regex.IsMatch(m, @"^JOLIET VARIATIONS \d+/\d+:"));
            }
            else
            {
                var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection,
                new Dictionary<string, SkeletonSourceMatch>(), baseline,
                metadataPatches: [new(19 * 2352, before, expected.AsSpan(19 * 2352, 2352).ToArray())]);
                Assert.Equal(!wrongMd5, result is not null);
            }
            Assert.Equal(wrongMd5 ? image : expected, File.ReadAllBytes(baseline));
            Assert.Empty(Directory.GetFiles(root, "*.combined-eof-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Frame(byte[] image, int lba, byte[] user)
        => SkeletonResurrectionService.BuildMode2Form1Sector(lba, user, 0, 0, 0x08, 0, image.AsSpan(lba * 2352, 2352));
    private sealed class Inline(Action<string> report) : IProgress<string> { public void Report(string value) => report(value); }
}
