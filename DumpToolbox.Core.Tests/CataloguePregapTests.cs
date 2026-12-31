using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class CataloguePregapTests
{
    [Theory]
    [InlineData(false, true, false, 0)]
    [InlineData(true, true, false, 0)]
    [InlineData(true, true, true, 40)]
    [InlineData(true, false, false, 40)]
    public async Task UsesEarlierIndexOnlyWhenItsFilesystemIsProven(bool raw, bool earlier, bool later, int expected)
    {
        int sector = raw ? 2352 : 2048;
        byte[] data = new byte[64 * sector];
        WriteDescriptor(16, earlier);
        WriteDescriptor(56, later);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        try
        {
            await File.WriteAllBytesAsync(path, data);
            long start = await SkeletoolCatalogueService.ResolveCatalogueTrackStartAsync(path, sector, 40L * sector, 0);
            Assert.Equal((long)expected * sector, start);
        }
        finally { File.Delete(path); }

        void WriteDescriptor(int lba, bool present)
        {
            if (!present) return;
            byte[] pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            if (raw) SkeletonResurrectionService.BuildMode1Sector(lba, pvd, data.AsSpan(lba * sector, sector));
            else pvd.CopyTo(data.AsSpan(lba * sector));
        }
    }
}
