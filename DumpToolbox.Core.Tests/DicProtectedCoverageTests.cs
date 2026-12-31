namespace DumpToolbox.Core.Tests;

public class DicProtectedCoverageTests
{
    [Theory]
    [InlineData("SIGNATURE.DAT", 20, true, true, 30)]
    [InlineData("OTHER.BIN", 2048, true, true, 30)]
    [InlineData("OTHER.BIN", 2048, true, true, 31)]
    [InlineData("SIGNATURE.DAT", 20480, true, false, 30)]
    [InlineData("SIGNATURE.DAT", 20, false, false, 30)]
    public void ExtendedProtectionRequiresEvidenceBeyondTheLogicalFile(
        string name, long length, bool missing, bool expected, long start)
    {
        string log = Path.GetTempFileName();
        try
        {
            File.WriteAllText(log, $"Detected a protected file [{name}]. LBA {start} to 39\n" +
                $"Detected a protected file [{name}]. LBA {start} to 39\n" +
                "Detected a protected file [OTHER]. LBA 0 to 0\n");
            var entry = new SkeletonContentEntry("/DATA/" + name + ";1", 30, length, null, null);
            var coverage = new DicRecoveryCoverageItem(missing ? DicRecoveryCoverageKind.AssumedZero :
                DicRecoveryCoverageKind.ExactFromDic, "range", 2048, 35, 35);
            var warnings = new List<string>();
            DicLogImportService.ReportProtectedFileCoverage(log, [entry], [coverage], warnings, default);
            Assert.Equal(expected ? 1 : 0, warnings.Count);
            if (expected) Assert.Contains("extended protection data", warnings[0]);
        }
        finally { File.Delete(log); }
    }
}
