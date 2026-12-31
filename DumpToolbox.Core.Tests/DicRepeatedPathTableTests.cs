namespace DumpToolbox.Core.Tests;

public class DicRepeatedPathTableTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("\\\\")]
    public async Task SeparatorOnlyFullPathUsesIdentifierAndDirectoryEvidence(string placeholder)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"),
                "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\n" +
                "Volume Space Size: 40\nPath Table Size: 10\nLocation of Occurrence of Path Table: 18\n" +
                "Length of Directory Record: 34\nLocation of Extent: 20\nData Length: 2048\nFile Flags: 2\nFile Identifier: \0\n" +
                "========== LBA[000018, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\n" +
                "Position of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n" +
                "========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\n" +
                $"Location of Extent: 30\nData Length: 4\nFile Flags: 0\nFullPath: {placeholder}\nFile Identifier: DATA.BIN;1\n");
            var imported = await new DicLogImportService().ImportAsync(root);
            Assert.Contains(imported.Inspection.Entries, entry => entry.IsoOriginalPath == "/DATA.BIN" && entry.DataLength == 4);
            Assert.DoesNotContain(imported.Inspection.Entries, entry => !entry.IsSpecial && entry.Path == "/");
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(20, 10, 1)]
    [InlineData(21, 10, 2)]
    [InlineData(20, 20, 2)]
    public async Task OnlyIdenticalCyclesBeyondDeclaredLengthAreCollapsed(int secondExtent, int declaredSize, int count)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string record(int extent) => "========== LBA[000018, 0x00012]: Path Table Record ==========\n" +
                $"Length of Directory Identifier: 1\nPosition of Extent: {extent}\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n";
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"),
                "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\n" +
                $"Volume Space Size: 40\nPath Table Size: {declaredSize}\nLocation of Occurrence of Path Table: 18\n" +
                "Length of Directory Record: 34\nLocation of Extent: 20\nData Length: 2048\nFile Flags: 2\nFile Identifier: \0\n" +
                record(20) + record(secondExtent) +
                "========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\n" +
                "Location of Extent: 30\nData Length: 4\nFile Flags: 0\nFullPath: /DATA.BIN\nFile Identifier: DATA.BIN;1\n");
            var imported = await new DicLogImportService().ImportAsync(root);
            Assert.Contains(imported.Warnings, warning => warning.Contains($"from {count} DIC volDesc record(s)"));
        }
        finally { Directory.Delete(root, true); }
    }
}
