using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicImageFileIdentityRecoveryTests
{
    [Theory]
    [InlineData(1, false, "none")]
    [InlineData(2, false, "none")]
    [InlineData(1, true, "none")]
    [InlineData(2, true, "none")]
    [InlineData(1, false, "md5")]
    [InlineData(2, false, "sha1")]
    [InlineData(1, false, "payload")]
    [InlineData(2, true, "wrong-alias")]
    [InlineData(1, false, "optional")]
    [InlineData(2, true, "optional")]
    [InlineData(1, false, "mandatory")]
    [InlineData(2, true, "mandatory")]
    [InlineData(1, false, "different-pvd")]
    public async Task SharedRecoveryUsesSourceFileCorrespondenceButNeverSourceSectors(int mode, bool cooked, string fault)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-file-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pages = Enumerable.Range(0, 32).Select(_ => new byte[2048]).ToArray();
            var pvd = pages[16]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "TARGET"u8.CopyTo(pvd.AsSpan(40)); Both(pvd.AsSpan(80), 32);
            pvd[120] = pvd[123] = pvd[124] = pvd[127] = 1; pvd[129] = pvd[130] = 8;
            Record(pvd.AsSpan(156), 20, 2048, true, [0]);
            pages[17][0] = 255; "CD001"u8.CopyTo(pages[17].AsSpan(1)); pages[17][6] = 1;
            void Directory(byte[] page, bool joliet)
            {
                int at = Record(page, joliet ? 21u : 20u, 2048, true, [0]);
                at += Record(page.AsSpan(at), joliet ? 21u : 20u, 2048, true, [1]);
                foreach (int n in new[] { 0, 1 })
                {
                    string name = joliet ? n == 0 ? "Unrelated alpha.dat" : "Different beta.dat" : $"ZZ0{n + 1}.BIN;1";
                    if (!joliet && fault == "wrong-alias") name = $"OTHER{n}.BIN;1";
                    at += Record(page.AsSpan(at), (uint)(22 + n), 4, false,
                        joliet ? Encoding.BigEndianUnicode.GetBytes(name) : Encoding.ASCII.GetBytes(name));
                }
            }
            Directory(pages[20], false);
            byte[] first = [1, 3, 5, 7], second = [2, 4, 6, 8];
            first.CopyTo(pages[22], 0); second.CopyTo(pages[23], 0);
            byte[] target = Raw(pages, mode);
            var sourcePages = pages.Select(p => p.ToArray()).ToArray();
            sourcePages[17] = pvd.ToArray(); sourcePages[17][0] = 2;
            "%/@"u8.CopyTo(sourcePages[17].AsSpan(88)); Record(sourcePages[17].AsSpan(156), 21, 2048, true, [0]);
            sourcePages[18][0] = 255; "CD001"u8.CopyTo(sourcePages[18].AsSpan(1)); sourcePages[18][6] = 1;
            Directory(sourcePages[21], true);
            sourcePages[31].AsSpan().Fill(0xa7); // Optional source slack must never become target bytes.
            if (fault == "payload") sourcePages[22][0] ^= 1;
            if (fault == "different-pvd") sourcePages[16][574] = (byte)'X';
            string source = Path.Combine(root, cooked ? "source.iso" : "source.bin");
            byte[] original = cooked ? sourcePages.SelectMany(p => p).ToArray() : Raw(sourcePages, mode);
            File.WriteAllBytes(source, original);
            string expected = Path.Combine(root, "expected.bin"), skeleton = Path.Combine(root, "skeleton.bin");
            File.WriteAllBytes(expected, target);
            byte[] before = target.ToArray();
            foreach (int lba in new[] { 22, 23 })
            {
                byte[] frame = Frame(lba, new byte[2048], mode); frame.CopyTo(before, lba * 2352);
            }
            File.WriteAllBytes(skeleton, before);
            var h = await new HashCalculationService().CalculateAsync(expected, new());
            var entries = new[] { new SkeletonContentEntry("/ZZ01.BIN", 22, 4, null, null, RequiresSource: true),
                new SkeletonContentEntry("/ZZ02.BIN", 23, 4, null, null, RequiresSource: true) };
            var inspection = new SkeletonInspectionResult(skeleton, "", SkeletonImageKind.Raw2352, 2352, 0, 32,
                entries, "TARGET", 2, 0, SkeletonSourceKind.DiscImageCreator, h.Hashes["CRC32"],
                fault == "md5" ? new string('0', 32) : h.Hashes["MD5"], fault == "sha1" ? new string('0', 40) : h.Hashes["SHA-1"]);
            if (fault is "optional" or "mandatory") inspection = inspection with
            {
                DonorRequirements = [new("/raw-evidence", 31, 2048, 1, false, 0, 0, 0, 0,
                    "unproven raw region", RequireRecordMatch: false,
                    BlocksResurrection: fault == "mandatory", RequiresRawDonor: true)]
            };
            string files = Path.Combine(root, "visible");
            await new DicDonorImageService().ExtractAllAsync(source, files);
            File.Delete(Path.Combine(files, IsoExtractionManifestService.ManifestFileName));
            string privateFiles = Path.Combine(files, IsoExtractionManifestService.PrivateDirectoryName);
            if (System.IO.Directory.Exists(privateFiles)) System.IO.Directory.Delete(privateFiles, true);
            var ordinary = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, files, true, true, false);
            Assert.Empty(ordinary); // Equal lengths do not establish these unrelated names.
            var scan = await new DicDonorImageService().MatchFileSourcesAsync(inspection, source, Path.Combine(root, "scan"));
            Assert.Equal(fault != "different-pvd", scan.SameDisc); // Exact PVD equality cannot enable metadata copying.
            Assert.Equal(fault != "mandatory", scan.DonorRequirementsSatisfied);
            Assert.Equal(0, scan.MetadataSectorsApplied); Assert.Equal(0, scan.RequiredPayloadsApplied); Assert.Equal(0, scan.OptionalExactnessRegionsApplied);
            Assert.Equal(before, File.ReadAllBytes(skeleton));
            if (fault != "wrong-alias") Assert.Equal(2, scan.Matches.Count);
            string scratch = Path.Combine(root, "scratch"), baseline = Path.Combine(root, "output.bin");
            System.IO.Directory.CreateDirectory(scratch); File.WriteAllBytes(baseline, before);
            var messages = new List<string>();
            var result = await DicSourceFileRecoveryService.TryRecoverAsync(inspection, source, baseline, scratch, new Sink(messages), default);
            bool shouldMatch = fault is "none" or "optional" or "different-pvd";
            Assert.Equal(shouldMatch, result is not null);
            Assert.Equal(shouldMatch ? target : before, File.ReadAllBytes(baseline));
            Assert.Equal(before, File.ReadAllBytes(skeleton)); Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Contains(messages, m => m.Contains("source metadata and raw/exactness bytes were not copied"));
        }
        finally { System.IO.Directory.Delete(root, true); }
    }

    private static void Both(Span<byte> b, uint v)
    { BinaryPrimitives.WriteUInt32LittleEndian(b, v); BinaryPrimitives.WriteUInt32BigEndian(b[4..], v); }
    private static int Record(Span<byte> b, uint lba, uint length, bool dir, byte[] id)
    {
        int size = 33 + id.Length + (id.Length % 2 == 0 ? 1 : 0); b[0] = (byte)size;
        Both(b[2..], lba); Both(b[10..], length); b[25] = dir ? (byte)2 : (byte)0;
        b[28] = b[31] = 1; b[32] = (byte)id.Length; id.CopyTo(b[33..]); return size;
    }
    private static byte[] Frame(int lba, byte[] payload, int mode)
    {
        var frame = new byte[2352];
        if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, frame);
        else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, frame);
        return frame;
    }
    private static byte[] Raw(byte[][] pages, int mode) => pages.SelectMany((p, n) => Frame(n, p, mode)).ToArray();
    private sealed class Sink(List<string> messages) : IProgress<string> { public void Report(string s) => messages.Add(s); }
}
