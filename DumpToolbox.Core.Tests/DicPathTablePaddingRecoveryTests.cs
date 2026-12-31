using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class DicPathTablePaddingRecoveryTests
{
    [Theory]
    [InlineData(1, "ordinary")][InlineData(2, "ordinary")][InlineData(2, "nonzero-base")]
    [InlineData(1, "md5")][InlineData(2, "sha1")][InlineData(1, "crc")]
    [InlineData(2, "no-strong")][InlineData(1, "captured")][InlineData(2, "raw-capture")]
    [InlineData(1, "known-byte")][InlineData(2, "unknown-byte")]
    [InlineData(1, "live-name")][InlineData(2, "occupied")][InlineData(1, "size")]
    [InlineData(2, "malformed")][InlineData(1, "existing-pad")][InlineData(2, "other-source")]
    public async Task OneUnloggedIdentifierPadRequiresStructuralBoundsAndEveryHash(int mode, string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-path-pad-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int native = scenario == "nonzero-base" ? 100 : 0;
            var pages = Enumerable.Range(0, 80).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = pvd[6] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1));
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(132), 24);
            BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(136), scenario == "malformed" ? 25u : 24u);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), (uint)(native + 18));
            BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), (uint)(native + 19));
            pages[17][0] = 255; pages[17][6] = 1; "CD001"u8.CopyTo(pages[17].AsSpan(1));
            foreach (int table in new[] { 18, 19 })
            {
                var p = pages[table]; p[0] = 1; p[10] = 5; "VIDEO"u8.CopyTo(p.AsSpan(18));
                if (table == 18)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(2), (uint)(native + 20));
                    BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), (uint)(native + 21));
                    BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(16), 1);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(2), (uint)(native + 20));
                    BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(6), 1);
                    BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(12), (uint)(native + 21));
                    BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(16), 1);
                }
            }
            if (scenario == "existing-pad") pages[19][23] = 7;
            byte[] before = Raw(pages, mode, native);
            pages[19][scenario == "live-name" ? 18 : 23] = 0x64;
            byte[] target = Raw(pages, mode, native);
            string image = Path.Combine(root, "image.bin"), main = Path.Combine(root, "disc_mainInfo.txt");
            string[] companions = [];
            if (scenario is "known-byte" or "unknown-byte")
            {
                byte[] scrambled = before.AsSpan(19 * 2352, 2352).ToArray();
                CdPregapScrambleService.ScrambleSectorInPlace(scrambled);
                var capture = new byte[2352]; int retained = scenario == "known-byte" ? 1328 : 40;
                scrambled.AsSpan(0, retained).CopyTo(capture.AsSpan(2352 - retained));
                var dump = new System.Text.StringBuilder($"========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[{native + 19:D6}, 0x{native + 19:x5}]: Main Channel ==========\n");
                for (int n = 0; n < capture.Length; n += 16)
                    dump.AppendLine($"{n:X4} : " + string.Join(" ", capture.AsSpan(n, 16).ToArray().Select(v => v.ToString("X2"))));
                File.WriteAllText(main, dump.ToString());
                companions = [main];
            }
            File.WriteAllBytes(image, scenario == "size" ? before.Concat(new byte[2352]).ToArray() : before);
            var i = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, native, 80,
                scenario == "occupied" ? [new("/file", (uint)(native + 19), 2048, null, null)] : [], "", 0, 0,
                scenario == "other-source" ? SkeletonSourceKind.Redumper : SkeletonSourceKind.DiscImageCreator,
                scenario == "crc" ? "00000000" : Crc32.Compute(target).ToString("x8"),
                scenario == "no-strong" ? null : scenario == "md5" ? new string('0', 32) : Convert.ToHexString(MD5.HashData(target)),
                scenario == "no-strong" ? null : scenario == "sha1" ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(target)), CompanionPaths: companions);
            if (scenario == "captured") i = i with { DicExactMainInfoLbas = new HashSet<long> { native + 19 } };
            if (scenario == "raw-capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [native + 19] = before.AsSpan(19 * 2352, 2352).ToArray() } };
            if (scenario is "known-byte" or "unknown-byte")
                Assert.Equal(scenario == "known-byte", DicLogImportService.ReadFillEvidence(i, default)[native + 19].Known[23]);
            var initial = await new HashCalculationService().CalculateAsync(image, new());
            var actual = await new DicPathTablePaddingRecoveryService().TryRecoverAsync(i, image, initial);
            bool accepted = scenario is "ordinary" or "nonzero-base" or "unknown-byte";
            Assert.Equal(accepted, actual is not null);
            Assert.Equal(accepted ? target : scenario == "size" ? before.Concat(new byte[2352]).ToArray() : before, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.poweriso-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] Raw(byte[][] pages, int mode, int native)
    {
        var image = new byte[pages.Length * 2352];
        for (int n = 0; n < pages.Length; n++)
        {
            var frame = image.AsSpan(n * 2352, 2352);
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(n + native, pages[n], frame);
            else SkeletonResurrectionService.BuildMode2Form1Sector(n + native, pages[n], 0, 0, 8, 0, frame);
        }
        return image;
    }
}
