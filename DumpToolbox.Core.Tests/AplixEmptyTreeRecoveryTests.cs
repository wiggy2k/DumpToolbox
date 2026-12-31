using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class AplixEmptyTreeRecoveryTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void CandidateRequiresFormatterAndUnoccupiedBlankSectors(bool liveData, bool differentWriter, bool expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] image = new byte[32 * 2352];
            for (int lba = 0; lba < 32; lba++)
            {
                var payload = new byte[2048];
                if (lba == 16)
                {
                    payload[0] = 1; "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1;
                    System.Text.Encoding.ASCII.GetBytes(differentWriter ? "OTHER" : "APLIX CORPORATION").CopyTo(payload, 446);
                    payload[156] = 34; payload[181] = 2; payload[188] = 1;
                    payload[184] = payload[187] = 1;
                }
                if (lba == 18) { payload[0] = 255; "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1; }
                if (lba == 17) { payload[0] = 2; "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1; }
                if (lba == 19 && liveData) payload[0] = 0x42;
                SkeletonResurrectionService.BuildMode1Sector(lba, payload, image.AsSpan(lba * 2352, 2352));
            }
            File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 32, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            var candidates = DicAplixEmptyTreeRecovery.Preview(inspection, path, default);
            Assert.Equal(expected, candidates.Count > 0);
            if (!expected) return;
            Assert.Equal(3, candidates[0].Patches.Count);
            var tables = candidates[0].Patches;
            Assert.Equal(21u, BinaryPrimitives.ReadUInt32LittleEndian(tables[0].Replacement.AsSpan(18)));
            Assert.Equal(21u, BinaryPrimitives.ReadUInt32BigEndian(tables[1].Replacement.AsSpan(18)));
            Assert.Equal(0, tables[2].Replacement[16 + 33]);
            Assert.Equal(1, tables[2].Replacement[16 + 34 + 33]);
            Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(tables[2].Replacement.AsSpan(16 + 10)));
            Assert.Empty(DicAplixEmptyTreeRecovery.Preview(inspection with { DicExactZeroSectorLbas = new HashSet<long> {19} }, path, default));
        }
        finally { File.Delete(path); }
    }
}
