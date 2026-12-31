using System.Text;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class DicSectorZeroEvidenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SectorZeroRequiresAnActualOffsetCaptureRatherThanATocLabel(bool offsetCapture)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-sector-zero-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] frame = new byte[2352];
            Array.Fill(frame, (byte)255, 1, 10);
            frame[13] = 2; frame[15] = 1;
            byte[] payload = Enumerable.Range(0, 2048).Select(i => (byte)(i * 37 + 11)).ToArray();
            payload.CopyTo(frame, 16);
            CdPregapScrambleService.ScrambleSectorInPlace(frame);
            var text = new StringBuilder(offsetCapture
                ? "========== OpCode[0xbe]: SubCode[0]: Check Drive + CD offset ==========\n"
                : "========== FULL TOC (Binary) ==========\n");
            text.AppendLine("========== LBA[000000, 0x00000]: Main Channel ==========");
            for (int p = 0; p < frame.Length; p += 16)
                text.AppendLine($"{p:X4} : " + string.Join(" ", frame.Skip(p).Take(16).Select(b => b.ToString("X2"))));
            string log = Path.Combine(root, "test_mainInfo.txt");
            File.WriteAllText(log, text.ToString());
            var inspection = new SkeletonInspectionResult("", "", SkeletonImageKind.Raw2352,
                2352, 0, 32, [], "TEST", 0, 0, CompanionPaths: [log]);
            var evidence = DicLogImportService.ReadFillEvidence(inspection, CancellationToken.None);
            if (offsetCapture)
            {
                Assert.True(evidence.ContainsKey(0));
                Assert.All(evidence[0].Known, Assert.True);
                Assert.Equal(payload, evidence[0].Data);
            }
            else Assert.False(evidence.ContainsKey(0));
        }
        finally { Directory.Delete(root, true); }
    }
}
