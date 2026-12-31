using System.Xml.Linq;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinSectorOnlyLogsTests
{
    [Theory]
    [InlineData("valid")][InlineData("MD5")][InlineData("SHA-1")][InlineData("truncated map")][InlineData("overdeclared volume")]
    public async Task FilelessNativeLogsRequireCompleteGeometryAndEveryTargetHash(string scenario)
    {
        using var f = await DicKnownEmptyAaRecoveryTests.Fixture.Create(1, "native-order", nativeVersioned: true);
        byte[] image = File.ReadAllBytes(f.Target); int count = image.Length / 2352;
        for (int lba = 0; lba < count; lba++)
        {
            CdRawSectorCodec.WriteSectorAddress(lba == 98 ? lba + 2 : lba, image.AsSpan(lba * 2352, 2352));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(lba * 2352, 2352));
        }
        File.WriteAllBytes(f.Target, image);
        var cooked = new byte[count * 2048];
        for (int lba = 0; lba < count; lba++) image.AsSpan(lba * 2352 + 16, 2048).CopyTo(cooked.AsSpan(lba * 2048));
        string source = Path.Combine(f.Root, "provided.iso"), output = Path.Combine(f.Root, "converted.bin");
        File.WriteAllBytes(source, cooked);
        if (scenario == "overdeclared volume")
        {
            string volumeLog = Path.Combine(f.Root, "disc_volDesc.txt");
            File.WriteAllText(volumeLog, File.ReadAllText(volumeLog).Replace("Volume Space Size: 100", "Volume Space Size: 200"));
        }
        File.WriteAllLines(Path.Combine(f.Root, "disc_EccEdc.txt"), Enumerable.Range(0, count - (scenario == "truncated map" ? 1 : 0)).Select(lba =>
        {
            int address = (lba == 98 ? lba + 2 : lba) + 150;
            return $"LBA[{lba:D6}, 0x{lba:x5}], MSF[{address/4500:D2}:{address/75%60:D2}:{address%75:D2}], mode 1";
        }));
        var h = await new HashCalculationService().CalculateAsync(f.Target, new());
        string md5 = scenario == "MD5" ? new string('0', 32) : h.Hashes["MD5"];
        string sha = scenario == "SHA-1" ? new string('0', 40) : h.Hashes["SHA-1"];
        new XDocument(new XElement("datafile", new XElement("game", new XElement("rom", new XAttribute("name", "disc.bin"),
            new XAttribute("size", h.FileLength), new XAttribute("crc", h.Hashes["CRC32"]),
            new XAttribute("md5", md5), new XAttribute("sha1", sha))))).Save(Path.Combine(f.Root, "disc.dat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DicLogImportService().ImportAsync(f.Root));
        if (scenario == "truncated map")
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DicLogImportService().ImportAsync(f.Root, allowSectorOnly: true));
            Assert.Contains("complete EccEdc map", error.Message); return;
        }
        var imported = await new DicLogImportService().ImportAsync(f.Root, allowSectorOnly: true);
        Assert.True(imported.Inspection.DicSectorOnlyImport);
        var wanted = new HashTarget(h.FileLength, Convert.ToUInt32(h.Hashes["CRC32"], 16), md5, Sha1: sha);
        var converted = await new Iso2BinService().ConvertWithDicLogsAsync(source, output, f.Root, target: wanted);
        Assert.Equal(scenario is "valid" or "overdeclared volume", converted.TargetVerification!.Matched);
        Assert.Equal(cooked, File.ReadAllBytes(source));
        if (scenario is "valid" or "overdeclared volume") Assert.Equal(image, File.ReadAllBytes(output));
    }
}
