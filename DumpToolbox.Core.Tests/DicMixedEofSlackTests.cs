using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicMixedEofSlackTests
{
    [Fact]
    public void UnderdeterminedCrcSubsetsAreBounded()
    {
        Assert.Empty(Crc32PatchSolver.Solve(new uint[5], 0));
        Assert.Equal(16, Crc32PatchSolver.Solve(new uint[4], 0).Count());
    }

    [Theory]
    [InlineData(1, "ordinary")][InlineData(2, "ordinary")]
    [InlineData(1, "shared")][InlineData(2, "shared")]
    [InlineData(1, "combined")][InlineData(2, "combined")]
    [InlineData(1, "md5")][InlineData(2, "sha1")][InlineData(1, "crc")]
    [InlineData(2, "no-strong")][InlineData(1, "overlap")]
    public async Task KeepsZeroSlackInOneFileWhileRecoveringThreeOthers(int mode, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-mixed-eof-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var pages = Enumerable.Range(0, 80).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            Encoding.ASCII.GetBytes("CD-RTOS CD-BRIDGE").CopyTo(pvd, 8);
            Encoding.ASCII.GetBytes("EASY CD CREATOR 4.2 (292)").CopyTo(pvd, 574);
            var entries = new List<SkeletonContentEntry> { new("/source", 20, 30 * 2048, null, null) };
            for (int n = 0; n < 4; n++)
            {
                new Random(977 + n).NextBytes(pages[46 + n]);
                pages[70 + n].AsSpan(0, 64 + n).Fill((byte)(17 + n));
                entries.Add(new($"/file{n}", (uint)(70 + n), 64 + n, null, null));
            }
            byte[] before = Raw(pages, mode);
            foreach (int n in new[] { 0, 2, 3 }) pages[46 + n].AsSpan(64 + n).CopyTo(pages[70 + n].AsSpan(64 + n));
            if (scenario == "combined") pages[19][100] = 7;
            byte[] target = Raw(pages, mode);
            string path = Path.Combine(root, "image.bin"); File.WriteAllBytes(path, before);
            if (scenario == "overlap") entries.Add(new("/live", 72, 2048, null, null));
            var i = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 80, entries, "", entries.Count, 0,
                SkeletonSourceKind.DiscImageCreator, scenario == "crc" ? "00000000" : Crc32.Compute(target).ToString("x8"),
                scenario == "no-strong" ? null : scenario == "md5" ? new string('0', 32) : Convert.ToHexString(MD5.HashData(target)),
                scenario == "no-strong" ? null : scenario == "sha1" ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target)));
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            var initial = await new HashCalculationService().CalculateAsync(path, new());
            bool accepted;
            if (scenario == "shared")
            {
                accepted = await new DicRebuildRecoveryService().TryRecoverAsync(i, new(path, entries.Count, 0, before.Length),
                    matches, root, new(false, 0, 0, 0, "No namespace change", []), false, initial) == true;
            }
            else
            {
                IReadOnlyList<ImageBytePatch>? metadata = scenario == "combined"
                    ? [new(19 * 2352L, before.AsSpan(19 * 2352, 2352).ToArray(), target.AsSpan(19 * 2352, 2352).ToArray())] : null;
                accepted = await new DicEofSlackRecoveryService().TryRecoverAsync(i, matches, path, initial, metadataPatches: metadata) is not null;
            }
            bool expected = scenario is "ordinary" or "shared" or "combined";
            Assert.Equal(expected, accepted);
            Assert.Equal(expected ? target : before, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(root, "*.combined-eof-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] Raw(byte[][] pages, int mode)
    {
        var image = new byte[pages.Length * 2352];
        for (int n = 0; n < pages.Length; n++)
        {
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], image.AsSpan(n * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(n, pages[n], 0, 0, 8, 0, image.AsSpan(n * 2352, 2352));
        }
        return image;
    }
}
