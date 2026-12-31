using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicMode1InvertedOverheadTests
{
    [Theory]
    [InlineData("direct")]
    [InlineData("raw-pipeline")]
    [InlineData("metadata")]
    [InlineData("capture")]
    [InlineData("wrong-md5")]
    [InlineData("wrong-sha1")]
    [InlineData("no-strong")]
    [InlineData("missing-fault")]
    [InlineData("protected")]
    [InlineData("reserved-conflict")]
    [InlineData("wrong-size")]
    [InlineData("mode2")]
    [InlineData("stale-metadata")]
    [InlineData("redumper")]
    public async Task GroupedFaultsKeepPayloadsAndNeedEveryHash(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            const int sectors = 32; var bytes = new byte[sectors * 2352]; var random = new Random(8041);
            for (int lba = 0; lba < sectors; lba++)
            {
                var data = new byte[2048]; random.NextBytes(data);
                SkeletonResurrectionService.BuildMode1Sector(lba, data, bytes.AsSpan(lba * 2352, 2352));
            }
            byte[] expected = (byte[])bytes.Clone(); long[] faults = [4, 5, 6, 7, 8];
            IReadOnlyList<ImageBytePatch>? metadata = null;
            if (scenario is "metadata" or "stale-metadata")
            {
                byte[] before = bytes.AsSpan(4 * 2352, 2352).ToArray();
                expected[4 * 2352 + 128] ^= 0x42;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(4 * 2352, 2352));
                byte[] after = expected.AsSpan(4 * 2352, 2352).ToArray();
                if (scenario == "stale-metadata") before[100] ^= 1;
                metadata = [new(4 * 2352, before, after)];
            }
            foreach (long lba in faults)
                for (int n = 2064; n < 2352; n++) expected[(int)lba * 2352 + n] ^= 0xff;
            if (scenario == "capture") expected.AsSpan(4 * 2352, 2352).CopyTo(bytes.AsSpan(4 * 2352));
            var inspection = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352, 2352, 0, sectors, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, Crc32.Compute(expected).ToString("x8"), Convert.ToHexString(MD5.HashData(expected)),
                Convert.ToHexString(SHA1.HashData(expected)), DicUnresolvedEccEdcMismatchLbas: faults.ToHashSet());
            switch (scenario)
            {
                case "wrong-md5": inspection = inspection with { ExpectedImageMd5 = new string('0', 32) }; break;
                case "wrong-sha1": inspection = inspection with { ExpectedImageSha1 = new string('0', 40) }; break;
                case "no-strong": inspection = inspection with { ExpectedImageMd5 = null, ExpectedImageSha1 = null }; break;
                case "missing-fault": inspection = inspection with { DicUnresolvedEccEdcMismatchLbas = faults.Skip(1).ToHashSet() }; break;
                case "protected":
                case "capture": inspection = inspection with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [4] = bytes.AsSpan(4 * 2352, 2352).ToArray() } }; break;
                case "reserved-conflict": inspection = inspection with { DicMode1ReservedOverrides = new Dictionary<long, byte[]> { [4] = Enumerable.Repeat((byte)0x55, 8).ToArray() } }; break;
                case "wrong-size": bytes = bytes.Concat(new byte[2352]).ToArray(); break;
                case "mode2":
                    var user = bytes.AsSpan(4 * 2352 + 16, 2048).ToArray();
                    SkeletonResurrectionService.BuildMode2Form1Sector(4, user, 0, 0, 8, 0, bytes.AsSpan(4 * 2352, 2352)); break;
                case "redumper": inspection = inspection with { SourceKind = SkeletonSourceKind.Redumper }; break;
            }
            string path = Path.Combine(root, "rebuilt.bin"); File.WriteAllBytes(path, bytes);
            var result = scenario is "raw-pipeline" or "metadata"
                ? await new DicRawErrorRecoveryService().TryRecoverAsync(inspection, path,
                    metadataCandidates: metadata is null ? null : [metadata])
                : await new DicMode1InvertedOverheadRecoveryService().TryRecoverAsync(inspection, path, metadataPatches: metadata);
            bool success = scenario is "direct" or "raw-pipeline" or "metadata" or "capture";
            Assert.Equal(success, result is not null);
            Assert.Equal(success ? expected : bytes, File.ReadAllBytes(path));
            if (success) Assert.Equal(path, result!.FilePath);
            Assert.Empty(Directory.GetFiles(root, "*.inverted-mode1-overhead"));
        }
        finally { Directory.Delete(root, true); }
    }
}
