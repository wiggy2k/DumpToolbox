using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDonorLoggedMetadataTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task DescriptorMatchedDonorRestoresLoggedBytesAndFillsOnlyUnprovenMetadata(int mode, bool partial)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-known-donor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cooked = new byte[24 * 2048];
            byte[] pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "TEST"u8.CopyTo(pvd.AsSpan(40)); Both(pvd.AsSpan(80), 24);
            BinaryPrimitives.WriteUInt16LittleEndian(pvd.AsSpan(128), 2048);
            BinaryPrimitives.WriteUInt16BigEndian(pvd.AsSpan(130), 2048);
            Both(pvd.AsSpan(132), 10); BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 18);
            BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 19); Record(pvd.AsSpan(156), 0);
            pvd.CopyTo(cooked, 16 * 2048);
            cooked[17 * 2048] = 255; "CD001"u8.CopyTo(cooked.AsSpan(17 * 2048 + 1)); cooked[17 * 2048 + 6] = 1;
            cooked[18 * 2048] = 1; BinaryPrimitives.WriteUInt32LittleEndian(cooked.AsSpan(18 * 2048 + 2), 20); cooked[18 * 2048 + 6] = 1;
            cooked[19 * 2048] = 1; BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(19 * 2048 + 2), 20); cooked[19 * 2048 + 7] = 1;
            Record(cooked.AsSpan(20 * 2048), 0); Record(cooked.AsSpan(20 * 2048 + 34), 1);
            byte[] correctRoot = cooked.AsSpan(20 * 2048, 2048).ToArray();
            byte[] source = (byte[])cooked.Clone();
            source[20 * 2048 + 21] = 6; source[20 * 2048 + 22] = 50; source[20 * 2048 + 23] = 14;
            source[18 * 2048 + 100] = 0x44; source[18 * 2048 + 1500] = 0x6b;
            cooked[20 * 2048 + 21] = 1; // A previous donor may already have damaged this byte.
            string target = Path.Combine(root, "target.bin"), donor = Path.Combine(root, "donor.bin");
            File.WriteAllBytes(target, Image(cooked, mode)); File.WriteAllBytes(donor, Image(source, mode));
            var text = new StringBuilder();
            if (partial)
            {
                byte[] sector = Frame(18, cooked.AsSpan(18 * 2048, 2048).ToArray(), 1);
                CdPregapScrambleService.ScrambleSectorInPlace(sector);
                var capture = new byte[2352]; sector.AsSpan(0, 1352).CopyTo(capture.AsSpan(1000));
                text.AppendLine("========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========");
                Dump(text, 18, capture);
            }
            text.AppendLine("========== Check Volume Descriptor =========="); Dump(text, 20, correctRoot);
            string log = Path.Combine(root, "test_mainInfo.txt"); File.WriteAllText(log, text.ToString());
            var inspection = new SkeletonInspectionResult(target, "", mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                mode == 0 ? 2048 : 2352, 0, 24, [], "TEST", 0, 0, SkeletonSourceKind.DiscImageCreator, CompanionPaths: [log]);
            var result = await new DicDonorImageService().MatchAsync(inspection, donor, Path.Combine(root, "cache"), true);
            Assert.True(result.SameDisc);
            Assert.Contains(result.Warnings, w => w.Contains("logged DIC byte"));
            byte[] actual = File.ReadAllBytes(target); int stride = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
            Assert.Equal(correctRoot, actual.AsSpan(20 * stride + user, 2048).ToArray());
            if (mode != 0) Assert.Equal(Frame(20, correctRoot, mode), actual.AsSpan(20 * stride, stride).ToArray());
            Assert.Equal(partial ? (byte)0 : (byte)0x44, actual[18 * stride + user + 100]);
            Assert.Equal((byte)0x6b, actual[18 * stride + user + 1500]);

            // Resume can skip donor matching entirely. The normal metadata
            // preparation entry point must also repair a previously altered BIN.
            byte[] staleRoot = (byte[])correctRoot.Clone(); staleRoot[21] = 9;
            (mode == 0 ? staleRoot : Frame(20, staleRoot, mode)).CopyTo(actual, 20 * stride);
            File.WriteAllBytes(target, actual);
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(inspection,
                new Dictionary<string, SkeletonSourceMatch>(), "");
            Assert.Contains(update.Warnings, w => w.Contains("Restored 1 primary metadata sector"));
            actual = File.ReadAllBytes(target);
            Assert.Equal(correctRoot, actual.AsSpan(20 * stride + user, 2048).ToArray());
            if (mode != 0) Assert.Equal(Frame(20, correctRoot, mode), actual.AsSpan(20 * stride, stride).ToArray());
            Assert.Equal((byte)0x6b, actual[18 * stride + user + 1500]);
        }
        finally { Directory.Delete(root, true); }
    }
    static byte[] Image(byte[] cooked, int mode)
    {
        if (mode == 0) return cooked;
        var raw = new byte[cooked.Length / 2048 * 2352];
        for (int lba = 0; lba < cooked.Length / 2048; lba++) Frame(lba, cooked.AsSpan(lba * 2048, 2048).ToArray(), mode).CopyTo(raw, lba * 2352);
        return raw;
    }
    static byte[] Frame(int lba, byte[] data, int mode)
    {
        var frame = new byte[2352];
        if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, data, frame);
        else SkeletonResurrectionService.BuildMode2Form1Sector(lba, data, 9, 2, 8, 0, frame);
        return frame;
    }
    static void Both(Span<byte> b, uint n) { BinaryPrimitives.WriteUInt32LittleEndian(b, n); BinaryPrimitives.WriteUInt32BigEndian(b[4..], n); }
    static void Record(Span<byte> b, byte id)
    {
        b[0] = 34; Both(b[2..], 20); Both(b[10..], 2048); new byte[] { 99, 8, 10, 5, 32, 52, 0 }.CopyTo(b[18..]);
        b[25] = 2; b[28] = 1; b[31] = 1; b[32] = 1; b[33] = id;
    }
    static void Dump(StringBuilder text, int lba, byte[] data)
    {
        text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
        for (int p = 0; p < data.Length; p += 16) text.AppendLine($"{p:X4} : " + string.Join(" ", data.Skip(p).Take(16).Select(b => b.ToString("X2"))));
    }
}
