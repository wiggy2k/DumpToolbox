using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietPrimaryPlacementTests
{
    [Theory]
    [InlineData("NERO BURNING ROM", true)]
    [InlineData("ULTRAISO V8.6", false)]
    public async Task RecoveryRequiresNativeUltraIsoEvidenceAndStrongTargetHash(string application, bool strongHash)
    {
        string directory = Path.Combine(Path.GetTempPath(), "primary-placement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string image = Path.Combine(directory, "image.bin");
            byte[] bytes = new byte[64 * 2352];
            int pvd = 16 * 2352 + 16; bytes[pvd] = 1; "CD001"u8.CopyTo(bytes.AsSpan(pvd + 1));
            System.Text.Encoding.ASCII.GetBytes(application).CopyTo(bytes, pvd + 574);
            File.WriteAllBytes(image, bytes);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 64, [], "TEST", 0, 0,
                SkeletonSourceKind.DiscImageCreator, "00000000", strongHash ? new string('0', 32) : null);
            var update = new DicJolietNameUpdateResult(true, 0, 0, 0, "test", [])
            { RecordOrdering = JolietRecordOrdering.CaseSensitiveUcs2Identifier, PathTableOrdering = JolietPathTableOrdering.CaseSensitiveUcs2Identifier };
            var baseline = new HashCalculationResult(image, bytes.Length, new Dictionary<string, string> { ["CRC32"] = "00000000" });
            var recovered = await new DicJolietPrimaryPlacementRecoveryService().TryRecoverAsync(inspection, image,
                new Dictionary<string, SkeletonSourceMatch>(), directory, update, baseline);
            Assert.Null(recovered);
            Assert.Equal(bytes, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(directory, true); }
    }
}
