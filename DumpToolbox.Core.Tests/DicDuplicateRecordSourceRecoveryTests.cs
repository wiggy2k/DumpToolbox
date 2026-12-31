using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicDuplicateRecordSourceRecoveryTests
{
    [Theory]
    [InlineData("ordinary", true)][InlineData("retained-capture", true)]
    [InlineData("mode2", true)]
    [InlineData("crc", false)][InlineData("md5", false)][InlineData("sha1", false)]
    [InlineData("no-strong", false)][InlineData("missing-source", false)][InlineData("wrong-length", false)]
    [InlineData("wrong-payload", false)][InlineData("reused-source", false)][InlineData("capture", false)]
    [InlineData("other-mandatory", false)][InlineData("interleaved", false)][InlineData("ear", false)]
    [InlineData("form2", false)][InlineData("overlap", false)][InlineData("size", false)]
    [InlineData("other-source", false)][InlineData("nonzero-base", false)][InlineData("image-source", false)]
    [InlineData("cancelled", false)]
    public async Task NativeDuplicateRecordsRequireDistinctOrdinarySourcesAndEveryTargetHash(string scenario, bool accepted)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-duplicate-" + Guid.NewGuid().ToString("N"));
        string files = Path.Combine(root, "files"); Directory.CreateDirectory(files);
        try
        {
            void Frame(byte[] data, long lba, byte[] payload)
            {
                if (scenario == "mode2") SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, data.AsSpan((int)lba * 2352, 2352));
                else SkeletonResurrectionService.BuildMode1Sector(lba, payload, data.AsSpan((int)lba * 2352, 2352));
            }
            var random = new Random(39213); byte[] Data(int count) { var bytes = new byte[count]; random.NextBytes(bytes); return bytes; }
            var tiny = Data(31); var largeA = Data(3900); var largeB = Data(5300);
            string[] names = ["alpha-one.exe", "alpha-one_xcd.exe", "alpha-two.exe", "alpha-two_xcd.exe"];
            byte[][] payloads = [tiny, largeA, tiny, largeB]; uint[] locations = [24, 25, 27, 28];
            var requirements = new List<SkeletonDonorRequirement>();
            for (int n = 0; n < names.Length; n++)
            {
                File.WriteAllBytes(Path.Combine(files, names[n]), payloads[n]);
                requirements.Add(new(n is 0 or 3 ? "/ALPHA-~2.EXE" : "/ALPHA-~1.EXE", locations[n], payloads[n].Length,
                    (payloads[n].Length + 2047) / 2048, false, 0, 0, 0, 0, "duplicate non-associated ISO pathname"));
            }
            const int count = 36; var before = new byte[count * 2352];
            for (int n = 0; n < count; n++) Frame(before, n, new byte[2048]);
            var pvd = new byte[2048]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); Frame(before, 16, pvd);
            var end = new byte[2048]; end[0] = 255; end[6] = 1; "CD001"u8.CopyTo(end.AsSpan(1)); Frame(before, 17, end);
            var anchor = new SkeletonContentEntry("/ANCHOR.DAT", 32, 31, null, null, RequiresSource: true);
            File.WriteAllBytes(Path.Combine(files, "anchor.dat"), tiny);
            var anchorPage = new byte[2048]; tiny.CopyTo(anchorPage, 0); Frame(before, 32, anchorPage);
            var target = before.ToArray();
            for (int n = 0; n < payloads.Length; n++)
                for (int p = 0; p < payloads[n].Length; p += 2048)
                {
                    var page = new byte[2048]; payloads[n].AsSpan(p, Math.Min(2048, payloads[n].Length - p)).CopyTo(page);
                    Frame(target, locations[n] + p / 2048, page);
                }
            var matches = new Dictionary<string, SkeletonSourceMatch>
                { [anchor.Path] = new(anchor, Path.Combine(files, "anchor.dat"), "", false, "ISO9660 exact relative path+filename+size", "anchor.dat") };
            string skeleton = Path.Combine(root, "native.skeleton"), image = Path.Combine(root, "rebuilt.bin");
            var i = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Raw2352, 2352, 0, count, [anchor], "", 1, 0,
                SkeletonSourceKind.DiscImageCreator, Crc32.Compute(target).ToString("x8"), Convert.ToHexString(MD5.HashData(target)),
                Convert.ToHexString(SHA1.HashData(target)), DonorRequirements: requirements);
            if (scenario == "retained-capture") target.AsSpan(24 * 2352, 2352).CopyTo(before.AsSpan(24 * 2352));
            if (scenario is "capture" or "retained-capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [24] = before.AsSpan(24 * 2352, 2352).ToArray() } };
            if (scenario == "crc") i = i with { ExpectedImageCrc32 = "00000000" };
            if (scenario == "md5") i = i with { ExpectedImageMd5 = new string('0', 32) };
            if (scenario == "sha1") i = i with { ExpectedImageSha1 = new string('0', 40) };
            if (scenario == "no-strong") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
            if (scenario == "other-source") i = i with { SourceKind = SkeletonSourceKind.Redumper };
            if (scenario == "nonzero-base") i = i with { BaseLba = 150 };
            if (scenario == "missing-source") File.Delete(Path.Combine(files, names[1]));
            if (scenario == "reused-source") File.Delete(Path.Combine(files, names[2]));
            if (scenario == "wrong-length") File.WriteAllBytes(Path.Combine(files, names[1]), largeA[..^1]);
            if (scenario == "wrong-payload") File.WriteAllBytes(Path.Combine(files, names[1]), largeA.Select(b => (byte)(b ^ 91)).ToArray());
            if (scenario == "image-source") matches[anchor.Path] = matches[anchor.Path] with { SourceImageLba = 0 };
            if (scenario == "other-mandatory") requirements.Add(requirements[0] with { Reason = "separate unavailable payload" });
            if (scenario == "interleaved") requirements[0] = requirements[0] with { FileUnitSize = 1, InterleaveGapSize = 1 };
            if (scenario == "ear") requirements[0] = requirements[0] with { ExtendedAttributeRecordLength = 1 };
            if (scenario == "form2") requirements[0] = requirements[0] with { ContainsMode2Form2 = true };
            if (scenario == "overlap") requirements[1] = requirements[1] with { ExtentLba = 24 };
            File.WriteAllBytes(skeleton, before); byte[] originalOutput = scenario == "size" ? before.Concat(new byte[2352]).ToArray() : before;
            File.WriteAllBytes(image, originalOutput); var baseline = await new HashCalculationService().CalculateAsync(image, new());
            var service = new DicDuplicateRecordSourceRecoveryService();
            if (scenario == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryRecoverAsync(i, matches, files, image, baseline, cancellationToken: new(true)));
            else
            {
                var result = await service.TryRecoverAsync(i, matches, files, image, baseline);
                Assert.Equal(accepted, result is not null);
                Assert.Equal(accepted ? target : originalOutput, File.ReadAllBytes(image));
            }
            Assert.Equal(before, File.ReadAllBytes(skeleton));
            Assert.Empty(Directory.GetDirectories(root, ".dic-duplicate-records-*"));
        }
        finally { Directory.Delete(root, true); }
    }

}
