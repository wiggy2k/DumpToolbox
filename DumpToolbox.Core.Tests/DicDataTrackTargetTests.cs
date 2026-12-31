using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicDataTrackTargetTests
{
    [Theory]
    [InlineData(false, false, 40)]
    [InlineData(true, false, 41)]
    [InlineData(false, true, 41)]
    public async Task RawDatAndCompletePhysicalMapCanBoundAnOverstatedVolume(bool fileBeyondCapture, bool incompleteMap, int expectedSectors)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var metadata = Metadata(0, 41);
            string expected = Path.Combine(root, "expected.bin"); File.WriteAllBytes(expected, Expected(0, metadata));
            var hashes = await new HashCalculationService().CalculateAsync(expected, new());
            File.WriteAllText(Path.Combine(root, "disc.dat"), $"<rom name=\"disc.bin\" size=\"94080\" crc=\"{hashes.Hashes["CRC32"]}\" md5=\"{hashes.Hashes["MD5"]}\" sha1=\"{hashes.Hashes["SHA-1"]}\"/>");
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"),
                "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 41\nPath Table Size: 10\nLocation of Occurrence of Path Table: 18\nLength of Directory Record: 34\nLocation of Extent: 20\nData Length: 2048\nFile Flags: 2\nFullPath: /\nFile Identifier: \0\n" +
                "========== LBA[000018, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 20\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n" +
                $"========== LBA[000020, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {(fileBeyondCapture ? 40 : 30)}\nData Length: 4\nFile Flags: 0\nFullPath: /DATA.BIN\nFile Identifier: DATA.BIN;1\n");
            var main = new StringBuilder(); foreach (var pair in metadata) Dump(main, pair.Key, pair.Value);
            File.WriteAllText(Path.Combine(root, "disc_mainInfo.txt"), main.ToString());
            File.WriteAllLines(Path.Combine(root, "disc_EccEdc.txt"), Enumerable.Range(incompleteMap ? 1 : 0, incompleteMap ? 39 : 40)
                .Select(lba => $"LBA[{lba:D6}, 0x{lba:x5}], mode 1"));
            var imported = await new DicLogImportService().ImportAsync(root);
            Assert.Equal(expectedSectors, imported.Inspection.SectorCount);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void MultipleDataTracksRequireUniqueFilesystemContainment()
    {
        var first = new DicLogImportService.DicDataTrackTarget(1, 0, 100 * 2352, 2352, "first", "", "", "", "");
        var last = first with { Number = 4, StartLba = 200, Size = 50 * 2352 };
        Assert.Equal(first, DicLogImportService.SelectUniqueContainingDataTrack([first, last], [(16, 1), (30, 5)]));
        Assert.Equal(last, DicLogImportService.SelectUniqueContainingDataTrack([first, last], [(216, 1), (230, 5)]));
        Assert.Null(DicLogImportService.SelectUniqueContainingDataTrack([first, last], [(16, 1), (230, 5)]));
        Assert.Null(DicLogImportService.SelectUniqueContainingDataTrack([first, first with { Number = 2 }], [(16, 1)]));
        Assert.Null(DicLogImportService.SelectUniqueContainingDataTrack([first, last], []));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task ImportsOnlyCueSelectedDataTrackWithDatOrMainInfoHashes(bool dataLast, bool fallback, bool multiple = false)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            int start = dataLast ? 100 : 0, number = dataLast ? multiple ? 3 : 2 : 1;
            var metadata = Metadata(start, dataLast ? 140 : fallback ? 40 : 80);
            byte[] expected = Expected(start, metadata);
            string targetFile = Path.Combine(root, "expected.bin"); File.WriteAllBytes(targetFile, expected);
            var hashes = await new HashCalculationService().CalculateAsync(targetFile, new());
            string record = $"<rom name=\"disc (Track {number:00}).bin\" size=\"{expected.Length}\" crc=\"{hashes.Hashes["CRC32"]}\" md5=\"{hashes.Hashes["MD5"]}\" sha1=\"{hashes.Hashes["SHA-1"]}\"/>";
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"), $"========== LBA[{start + 16:D6}, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: {(dataLast ? 140 : fallback ? 40 : 80)}\nPath Table Size: 10\nLocation of Occurrence of Path Table: {start + 18}\nLength of Directory Record: 34\nLocation of Extent: {start + 20}\nData Length: 2048\nFile Flags: 2\nFullPath: /\nFile Identifier: \0\n========== LBA[{start + 18:D6}, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: {start + 20}\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n========== LBA[{start + 20:D6}, 0x00014]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {start + 30}\nData Length: 4\nFile Flags: 0\nFullPath: /DATA.BIN\nFile Identifier: DATA.BIN;1\n");
            var main = new StringBuilder(); foreach (var pair in metadata) Dump(main, pair.Key, pair.Value);
            if (multiple)
            {
                Dump(main, 216, metadata[start + 16]); Dump(main, 217, metadata[start + 17]);
                File.AppendAllText(Path.Combine(root, "disc_volDesc.txt"),
                    "========== LBA[000216, 0x000d8]: Volume Descriptor ==========\nVolume Descriptor Type: 1\n" +
                    "========== LBA[000217, 0x000d9]: Volume Descriptor ==========\nVolume Descriptor Type: 255\n" +
                    $"========== LBA[{start + 18:D6}, 0x00012]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: {start + 20}\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n");
            }
            if (fallback) main.AppendLine(record);
            File.WriteAllText(Path.Combine(root, "disc_mainInfo.txt"), main.ToString());
            if (!fallback)
            {
                string cue = dataLast ? "FILE \"disc.img\" BINARY\n TRACK 01 AUDIO\n INDEX 01 00:00:00\n TRACK 02 MODE1/2352\n INDEX 01 00:01:25\n"
                    : "FILE \"disc.img\" BINARY\n TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n TRACK 02 AUDIO\n INDEX 01 00:00:40\n";
                if (multiple) cue = dataLast
                    ? "FILE \"disc.img\" BINARY\n TRACK 01 MODE1/2352\n INDEX 01 00:00:00\n TRACK 02 AUDIO\n INDEX 01 00:00:40\n TRACK 03 MODE1/2352\n INDEX 01 00:01:25\n"
                    : cue + " TRACK 03 MODE1/2352\n INDEX 01 00:02:50\n";
                File.WriteAllText(Path.Combine(root, "disc_img.cue"), cue);
                File.WriteAllText(Path.Combine(root, "disc.dat"), record + (multiple
                    ? "\n" + record.Replace($"Track {number:00}", $"Track {(dataLast ? 1 : 3):00}") : ""));
            }
            else if (dataLast) File.WriteAllText(Path.Combine(root, "disc_disc.txt"), "Audio Track 1, LBA 0 - 99, Length 100\nTrack 1, Ctl 0, Mode 0\nData Track 2, LBA 100 - 139, Length 40\nTrack 2, Ctl 4, Mode 1\n");
            var imported = await new DicLogImportService().ImportAsync(root);
            Assert.Equal(start, imported.Inspection.BaseLba); Assert.Equal(40, imported.Inspection.SectorCount);
            Assert.Equal(40 * 2352, new FileInfo(imported.Inspection.SkeletonPath).Length);
            Assert.Equal(hashes.Hashes["CRC32"], imported.Inspection.ExpectedImageCrc32);
            Assert.Equal(0, imported.AudioSectors);
            string sources = Path.Combine(root, "files"); Directory.CreateDirectory(sources); File.WriteAllBytes(Path.Combine(sources, "DATA.BIN"), [1, 2, 3, 4]);
            var service = new SkeletonResurrectionService(); var matches = await service.MatchSourcesAsync(imported.Inspection, sources, true, false, false);
            string output = Path.Combine(root, "rebuilt.bin"); await service.ResurrectAsync(imported.Inspection, matches, output, false);
            Assert.Equal(expected, File.ReadAllBytes(output));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WholeDiscOrDuplicateRecordsCannotSupplyTrackHashes()
    {
        string path = Path.GetTempFileName();
        try
        {
            string record = "<rom name=\"disc (Track 02).bin\" size=\"94080\" crc=\"12345678\" md5=\"" + new string('a', 32) + "\" sha1=\"" + new string('b', 40) + "\"/>";
            File.WriteAllText(path, record.Replace("disc (Track 02).bin", "disc.img"));
            Assert.Null(DicLogImportService.ReadDataTrackDat(path, 2, 100, default));
            File.WriteAllText(path, record + "\n" + record);
            Assert.Null(DicLogImportService.ReadDataTrackDat(path, 2, 100, default));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1,false,false)]
    [InlineData(2,false,false)]
    [InlineData(2,true,false)]
    [InlineData(2,false,true)]
    public async Task DeclaredDataBoundaryAnchorsOmittedAudioWithoutRebasingLaterHeaderFaults(int mode,bool dataOnly,bool badJump)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            const int start=100;var metadata=Metadata(start,140);var expected=new byte[40*2352];var lines=new List<string>();
            if(!dataOnly)for(int n=0;n<10;n++)lines.Add($"LBA[{n:D6}, 0x{n:x5}], audio");
            for(int n=0;n<40;n++)
            {
                int physical=start+n,reported=badJump&&n==33?physical+5:physical;
                var frame=new byte[2352];CdRawSectorCodec.InitializeSector(frame,reported,(byte)mode);
                byte[] payload=metadata.TryGetValue(physical,out var known)?known.ToArray():new byte[2048];if(n==30)new byte[]{1,2,3,4}.CopyTo(payload,0);
                payload.CopyTo(frame,mode==2?24:16);SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);frame.CopyTo(expected,n*2352);
                string xa=mode==2?", SubHeader[1](FileNum[00]), [2](ChannelNum[00]), [3](Submode[00]), [4](CodingInfo[00])":"";
                lines.Add($"LBA[{reported:D6}, 0x{reported:x5}], MSF[{frame[12]:X2}:{frame[13]:X2}:{frame[14]:X2}], mode {mode}{(mode==2?" form 1":"")}{xa}{(badJump&&n==33?" bad msf":"")}");
            }
            string target=Path.Combine(root,"expected.bin");File.WriteAllBytes(target,expected);var hashes=await new HashCalculationService().CalculateAsync(target,new());
            File.WriteAllText(Path.Combine(root,"disc.dat"),$"<rom name=\"disc (Track 02).bin\" size=\"{expected.Length}\" crc=\"{hashes.Hashes["CRC32"]}\" md5=\"{hashes.Hashes["MD5"]}\" sha1=\"{hashes.Hashes["SHA-1"]}\"/>");
            File.WriteAllText(Path.Combine(root,"disc_img.cue"),$"FILE \"disc.img\" BINARY\n TRACK 01 AUDIO\n INDEX 01 00:00:00\n TRACK 02 MODE{mode}/2352\n INDEX 01 00:01:25\n");
            File.WriteAllText(Path.Combine(root,"disc_volDesc.txt"),"========== LBA[000116, 0x00074]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 140\nPath Table Size: 10\nLocation of Occurrence of Path Table: 118\nLength of Directory Record: 34\nLocation of Extent: 120\nData Length: 2048\nFile Flags: 2\nFullPath: /\nFile Identifier: \0\n========== LBA[000118, 0x00076]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 120\nNumber of Upper Directory: 1\nDirectory Identifier: \0\n========== LBA[000120, 0x00078]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: 130\nData Length: 4\nFile Flags: 0\nFullPath: /DATA.BIN\nFile Identifier: DATA.BIN;1\n");
            var main=new StringBuilder();foreach(var pair in metadata)Dump(main,pair.Key,pair.Value);File.WriteAllText(Path.Combine(root,"disc_mainInfo.txt"),main.ToString());File.WriteAllLines(Path.Combine(root,"disc_EccEdc.txt"),lines);
            var imported=await new DicLogImportService().ImportAsync(root);Assert.Equal(start,imported.Inspection.BaseLba);Assert.Equal(40,imported.Inspection.SectorCount);
            string sources=Path.Combine(root,"files");Directory.CreateDirectory(sources);File.WriteAllBytes(Path.Combine(sources,"DATA.BIN"),[1,2,3,4]);
            var service=new SkeletonResurrectionService();var matches=await service.MatchSourcesAsync(imported.Inspection,sources,true,false,false);string output=Path.Combine(root,"rebuilt.bin");
            await service.ResurrectAsync(imported.Inspection,matches,output,false);Assert.Equal(expected,File.ReadAllBytes(output));
        }
        finally{Directory.Delete(root,true);}
    }

    private static Dictionary<int, byte[]> Metadata(int start, int volumeSize)
    {
        var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1; Both(pvd.AsSpan(80), (uint)volumeSize);
        pvd[128] = 0; pvd[129] = 8; pvd[130] = 8; Record(pvd, 156, start + 20, 2048, 2, [0]);
        Both(pvd.AsSpan(132), 10); BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), (uint)(start + 18));
        BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), (uint)(start + 19));
        var tableL = new byte[2048]; tableL[0] = 1; BinaryPrimitives.WriteUInt32LittleEndian(tableL.AsSpan(2), (uint)(start + 20)); tableL[6] = 1;
        var tableM = new byte[2048]; tableM[0] = 1; BinaryPrimitives.WriteUInt32BigEndian(tableM.AsSpan(2), (uint)(start + 20)); tableM[7] = 1;
        var term = new byte[2048]; term[0] = 255; "CD001"u8.CopyTo(term.AsSpan(1)); term[6] = 1;
        var directory = new byte[2048]; int offset = Record(directory, 0, start + 20, 2048, 2, [0]);
        offset += Record(directory, offset, start + 20, 2048, 2, [1]); Record(directory, offset, start + 30, 4, 0, "DATA.BIN;1"u8.ToArray());
        return new() { [start + 16] = pvd, [start + 17] = term, [start + 18] = tableL, [start + 19] = tableM, [start + 20] = directory };
    }
    private static byte[] Expected(int start, Dictionary<int, byte[]> metadata)
    {
        var image = new byte[40 * 2352];
        for (int n = 0; n < 40; n++)
        {
            byte[] payload = metadata.TryGetValue(start + n, out var value) ? value : new byte[2048];
            if (n == 30) new byte[] { 1, 2, 3, 4 }.CopyTo(payload, 0);
            SkeletonResurrectionService.BuildMode1Sector(start + n, payload, image.AsSpan(n * 2352, 2352));
        }
        return image;
    }
    private static void Both(Span<byte> field, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(field, value); BinaryPrimitives.WriteUInt32BigEndian(field[4..], value); }
    private static int Record(byte[] data, int offset, int lba, int length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var record = data.AsSpan(offset, size);
        record[0] = (byte)size; Both(record[2..], (uint)lba); Both(record[10..], (uint)length);
        record[25] = flags; record[28] = 1; record[31] = 1; record[32] = (byte)name.Length; name.CopyTo(record[33..]); return size;
    }
    private static void Dump(StringBuilder text, int lba, byte[] data)
    {
        text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
        for (int offset = 0; offset < data.Length; offset += 16) text.AppendLine($"{offset:X4} : " + string.Join(" ", data.AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
    }
}
