using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicAmbiguityRawContextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("MD5")]
    [InlineData("SHA-1")]
    public async Task AssignmentNeedsBothLoggedZeroBodiesAndCapturedMetadata(string? wrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), $"dic-raw-context-{Guid.NewGuid():N}");
        string files = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(files, "rsc"));
        try
        {
            byte[] image = PrimaryOnlyImage();
            string skeleton = Path.Combine(root, "skeleton.bin"), target = Path.Combine(root, "target.bin");
            File.WriteAllBytes(skeleton, image);
            string anchorPath = Path.Combine(files, "rsc", "anchor.txt"), firstPath = Path.Combine(files, "rsc", "longname_a.dat"), secondPath = Path.Combine(files, "rsc", "longname_b.dat");
            File.WriteAllBytes(anchorPath, [42]); File.WriteAllBytes(firstPath, [1, 2, 3, 4]); File.WriteAllBytes(secondPath, [5, 6, 7, 8]);
            SkeletonContentEntry[] entries =
            [new("/RSC/ANCHOR.TXT", 30, 1, null, null, RequiresSource: true),
             new("/RSC/LONGNA~1.DAT", 31, 4, null, null, RequiresSource: true),
             new("/RSC/LONGNA~2.DAT", 32, 4, null, null, RequiresSource: true)];
            var expected = (byte[])image.Clone();
            Insert(30, [42]); Insert(31, [5, 6, 7, 8]); Insert(32, [1, 2, 3, 4]);
            expected.AsSpan(35 * 2352 + 16, 2336).Clear(); expected.AsSpan(36 * 2352 + 16, 2336).Clear();
            // Complete logged metadata is independent of the payload assignment.
            Encoding.ASCII.GetBytes("LOGGED_VOLUME").CopyTo(expected, 16 * 2352 + 16 + 40);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(16 * 2352, 2352));
            string log = Path.Combine(root, "disc_mainError.txt");
            File.WriteAllText(log, Capture(16, expected.AsSpan(16 * 2352, 2352).ToArray()));
            File.WriteAllBytes(target, expected);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var inspection = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Raw2352, 2352, 0, 40,
                entries, "", entries.Length, 0, SkeletonSourceKind.DiscImageCreator)
            {
                CompanionPaths = [log], DicUnresolvedEccEdcMismatchLbas = new HashSet<long> { 35, 36 },
                ExpectedImageCrc32 = hashes.Hashes["CRC32"],
                ExpectedImageMd5 = wrongHash == "MD5" ? new string('0', 32) : hashes.Hashes["MD5"],
                ExpectedImageSha1 = wrongHash == "SHA-1" ? new string('0', 40) : hashes.Hashes["SHA-1"]
            };
            var matches = new Dictionary<string, SkeletonSourceMatch>
            { [entries[0].Path] = new(entries[0], anchorPath, "", false, "ISO9660 exact relative path+filename+size", "rsc/anchor.txt") };
            var messages = new List<string>();
            var recovered = await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection, matches, files, progress: new Inline(messages.Add));

            Assert.Contains(messages, message => message.Contains("Including 4 bounded raw-sector contexts"));
            Assert.Equal(wrongHash is null, recovered is not null);
            Assert.Equal(image, File.ReadAllBytes(skeleton)); Assert.Single(matches);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(firstPath));
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, File.ReadAllBytes(secondPath));
            if (recovered is not null)
            {
                Assert.Equal(secondPath, recovered.Matches[entries[1].Path].SourcePath);
                Assert.Equal(firstPath, recovered.Matches[entries[2].Path].SourcePath);
                Assert.Equal(expected, File.ReadAllBytes(recovered.VerifiedImagePath));
                File.Delete(recovered.VerifiedImagePath);
            }
            Assert.Empty(Directory.GetFiles(root, ".dic-ambiguity-*"));

            void Insert(int lba, byte[] data)
            {
                data.CopyTo(expected, lba * 2352 + 16);
                SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(lba * 2352, 2352));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RawContextsAreBoundedDeduplicatedAndRejectPartialOverlaps()
    {
        var capture = new ImageBytePatch(100, new byte[20], Enumerable.Repeat((byte)1, 20).ToArray());
        var partial = new ImageBytePatch(110, new byte[20], Enumerable.Repeat((byte)2, 20).ToArray());
        var disjoint = new ImageBytePatch(120, new byte[20], Enumerable.Repeat((byte)2, 20).ToArray());
        Assert.Equal(2, DicAmbiguousSourceRecoveryService.BuildRawContexts([capture], [partial]).Count);
        Assert.Equal(4, DicAmbiguousSourceRecoveryService.BuildRawContexts([capture], [disjoint]).Count);
        Assert.Equal(2, DicAmbiguousSourceRecoveryService.BuildRawContexts([capture], [capture]).Count);
        Assert.False(DicAmbiguousSourceRecoveryService.PatchSetsAreDisjoint([partial], [capture]));
        Assert.True(DicAmbiguousSourceRecoveryService.PatchSetsAreDisjoint([disjoint], [capture]));
        Assert.Equal(new byte[20], capture.Original);
    }

    [Fact]
    public void SupplementarySearchesProtectEverySectorTouchedByTheSelectedRawContext()
    {
        var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Raw2352, 2352, 100, 4,
            [], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            { DicExactMainInfoLbas = new HashSet<long> { 102 } };
        var protectedContext = DicAmbiguousSourceRecoveryService.ProtectRawContext(inspection,
            [new ImageBytePatch(2300, new byte[100], new byte[100])]);
        Assert.Equal(new long[] { 100, 101, 102 }, protectedContext.DicExactMainInfoLbas!.Order());
        Assert.Equal(new long[] { 102 }, inspection.DicExactMainInfoLbas);
        Assert.Same(inspection, DicAmbiguousSourceRecoveryService.ProtectRawContext(inspection, []));
    }

    private static byte[] PrimaryOnlyImage()
    {
        var cooked = new byte[40 * 2048];
        var pvd = cooked.AsSpan(16 * 2048, 2048);
        pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[80..], 40); BinaryPrimitives.WriteUInt32BigEndian(pvd[84..], 40);
        cooked[17 * 2048] = 255; "CD001"u8.CopyTo(cooked.AsSpan(17 * 2048 + 1)); cooked[17 * 2048 + 6] = 1;
        var image = new byte[40 * 2352];
        for (int lba = 0; lba < 40; lba++) SkeletonResurrectionService.BuildMode1Sector(lba,
            cooked.AsSpan(lba * 2048, 2048), image.AsSpan(lba * 2352, 2352));
        return image;
    }
    private static string Capture(long lba, byte[] frame)
    {
        var text = new StringBuilder($"========== LBA[{lba}, test] Main Channel ==========\n");
        for (int position = 0; position < frame.Length; position += 16)
            text.AppendLine($"{position:X4}: {string.Join(' ', frame.Skip(position).Take(Math.Min(16, frame.Length - position)).Select(b => b.ToString("X2")))}");
        return text.ToString();
    }
    private sealed class Inline(Action<string> report) : IProgress<string> { public void Report(string value) => report(value); }
}
