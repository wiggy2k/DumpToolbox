namespace DumpToolbox.Core.Tests;

public sealed class DicDataTrackMasteringIdentityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(12300)]
    public void DicsTrackOnlySkeletonKeepsFormatterIdentity(int baseLba)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var image = new byte[24 * 2352]; var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            "TEST SYSTEM"u8.CopyTo(pvd.AsSpan(8)); "EASY CD CREATOR 5.3 (060)"u8.CopyTo(pvd.AsSpan(574)); "TEST PREPARER"u8.CopyTo(pvd.AsSpan(446));
            SkeletonResurrectionService.BuildMode1Sector(baseLba + 16, pvd, image.AsSpan(16 * 2352, 2352)); File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, baseLba, 24, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            JolietNamingRuleService.ResolveForInspection(inspection, out var identity, out _);
            Assert.Equal("TEST SYSTEM", identity.SystemId);
            Assert.Equal("EASY CD CREATOR 5.3 (060)", identity.ApplicationId);
            Assert.Equal("TEST PREPARER", identity.DataPreparerId);
        }
        finally { File.Delete(path); }
    }
}
