namespace DumpToolbox.Core.Tests;

public sealed class DicJolietZeroSystemUseRecoveryTests
{
    [Fact]
    public void DefaultZeroStrippingAndSemanticXaRemainUnchanged()
    {
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], true));
        var xa = new byte[14]; xa[6] = (byte)'X'; xa[7] = (byte)'A'; xa[8] = 9;
        using (new DicJolietZeroSystemUseScope(6))
        {
            Assert.Equal(new byte[6], DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
            Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[7], false));
            Assert.Null(DicLogImportService.GetSupplementarySystemUse([0,0,0,0,0,1], false));
            Assert.Equal(xa, DicLogImportService.GetSupplementarySystemUse(xa, false));
        }
        Assert.False(DicJolietZeroSystemUseScope.IsActive);
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
    }

    [Fact]
    public async Task PolicyFlowsToPreviewTasksWithoutLeakingIntoConcurrentOperations()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = Task.Run(async () =>
        {
            using var policy = new DicJolietZeroSystemUseScope(6); entered.SetResult();
            await release.Task;
            return await Task.Run(() => DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
        });
        await entered.Task;
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
        release.SetResult(); Assert.Equal(new byte[6], await candidate);
        Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
    }

    [Fact]
    public void NestedPoliciesRestorePriorPolicyAfterExceptions()
    {
        using (new DicJolietZeroSystemUseScope(6))
        {
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var nested = new DicJolietZeroSystemUseScope(8);
                Assert.Null(DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
                throw new InvalidOperationException();
            }));
            Assert.Equal(new byte[6], DicLogImportService.GetSupplementarySystemUse(new byte[6], false));
        }
        Assert.False(DicJolietZeroSystemUseScope.IsActive);
    }

    [Theory]
    [InlineData(6, false, 4, true)]
    [InlineData(6, true, 4, false)]
    [InlineData(7, false, 4, false)]
    [InlineData(6, false, 3, false)]
    public void NativeGeometryMustConsistentlySupportTheCandidate(int tailLength, bool nonzero, int records, bool expected)
    {
        string folder = Path.Combine(Path.GetTempPath(), "zero-system-use-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string image = Path.Combine(folder, "native.bin"); var bytes = new byte[48 * 2048]; int pvd = 16 * 2048;
            bytes[pvd] = 1; "CD001"u8.CopyTo(bytes.AsSpan(pvd + 1));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pvd + 158), 24);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pvd + 166), 2048);
            for (int n = 0, at = 24 * 2048; n < records; n++)
            {
                bytes[at] = (byte)(34 + tailLength); bytes[at + 32] = 1; bytes[at + 33] = (byte)n;
                if (nonzero) bytes[at + 34] = 1;
                at += 34 + tailLength;
            }
            File.WriteAllBytes(image, bytes);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Cooked2048, 2048, 0, 48, [], "TEST", 0, 0, SkeletonSourceKind.DiscImageCreator);
            Assert.Equal(expected, DicJolietZeroSystemUseRecoveryService.HasUniformSixByteRootPadding(inspection, CancellationToken.None));
        }
        finally { Directory.Delete(folder, true); }
    }
}
