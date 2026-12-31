using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class CeQuadratBridgeOrderingTests
{
    [Fact]
    public void SharedEmptyExtentRetainsUniqueJolietNamesAndRejectsAmbiguousProjection()
    {
        var primary = new DicDonorFile("/SCRIPT~1/ERRORS/CLERIC1.ERR", 60, 0);
        DicDonorFile[] source = [new("/ScriptCompiler/errors/Cleric1.err", 60, 0), new("/ScriptCompiler/errors/Mage1.err", 60, 0)];
        Assert.Equal(source[0], DicDonorImageService.FindUnambiguousJolietRecord(primary, source));
        Assert.Null(DicDonorImageService.FindUnambiguousJolietRecord(primary,
            [source[0], source[0] with { Path = "/Script Compiler/errors/Cleric1.err" }]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BridgeFollowsJolietNumberingWhileAllocationFollowsPrimaryExtents(bool mode2)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[][] data = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            void Both(byte[] b, int o, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), value); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o + 4), value); }
            int Record(byte[] b, int o, uint extent, uint length, bool directory, byte[] name)
            {
                int count = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); b[o] = (byte)count;
                Both(b, o + 2, extent); Both(b, o + 10, length); b[o + 18] = 98; b[o + 19] = 1; b[o + 20] = 1;
                b[o + 25] = directory ? (byte)2 : (byte)0; b[o + 28] = 1; b[o + 31] = 1; b[o + 32] = (byte)name.Length; name.CopyTo(b, o + 33); return count;
            }
            foreach(int lba in new[] {16,17}) { data[lba][0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(data[lba].AsSpan(1)); data[lba][6] = 1;
                Both(data[lba],80,64); Both(data[lba],132,36); data[lba][129]=8; data[lba][130]=8; data[lba][124]=1;data[lba][127]=1;
                "CeQuadrat 32bit ISO-9660 Formatter"u8.CopyTo(data[lba].AsSpan(446)); }
            data[18][0]=255;"CD001"u8.CopyTo(data[18].AsSpan(1));data[18][6]=1;
            BinaryPrimitives.WriteUInt32LittleEndian(data[16].AsSpan(140),20);BinaryPrimitives.WriteUInt32BigEndian(data[16].AsSpan(148),21);
            Record(data[16],156,24,2048,true,[0]);"%/E"u8.CopyTo(data[17].AsSpan(88));
            BinaryPrimitives.WriteUInt32LittleEndian(data[17].AsSpan(140),22);BinaryPrimitives.WriteUInt32BigEndian(data[17].AsSpan(148),23);Record(data[17],156,29,2048,true,[0]);
            int Table(byte[] b,int o,uint extent,byte[] name,bool little) {b[o]=(byte)name.Length;if(little){BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o+2),extent);b[o+6]=1;}else{BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o+2),extent);b[o+7]=1;}name.CopyTo(b,o+8);return 8+name.Length+(name.Length&1);}
            foreach(int table in new[]{20,21}) {int o=0;o+=Table(data[table],o,24,[0],table==20);o+=Table(data[table],o,25,"DATA"u8.ToArray(),table==20);Table(data[table],o,26,"MOVIES"u8.ToArray(),table==20);}
            foreach(int lba in new[]{24,25,26}) {int o=Record(data[lba],0,(uint)lba,2048,true,[0]);o+=Record(data[lba],o,24,2048,true,[1]);
                if(lba==24){o+=Record(data[lba],o,25,2048,true,"DATA"u8.ToArray());Record(data[lba],o,26,2048,true,"MOVIES"u8.ToArray());}
                else Record(data[lba],o,(uint)(lba==25?40:41),1,false,Encoding.ASCII.GetBytes(lba==25?"F.BIN;1":"G.BIN;1"));}
            var raw = new byte[64*2352];for(int l=0;l<64;l++) {SkeletonResurrectionService.BuildMode1Sector(l,data[l],raw.AsSpan(l*2352,2352));if(mode2){raw[l*2352+15]=2;data[l].CopyTo(raw,l*2352+24);}}
            string path=Path.Combine(root,"skeleton.bin"),log=Path.Combine(root,"disc_volDesc.txt"),files=Path.Combine(root,"files");File.WriteAllBytes(path,raw);
            Directory.CreateDirectory(Path.Combine(files,"data"));Directory.CreateDirectory(Path.Combine(files,"Movies"));File.WriteAllBytes(Path.Combine(files,"data","f.bin"),[1]);File.WriteAllBytes(Path.Combine(files,"Movies","g.bin"),[2]);
            var text=new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 64\nPath Table Size: 36\nLocation of Occurrence of Path Table: 20\n========== LBA[000020, 0x00014]: Path Table Record ==========\n");
            foreach(var p in new[]{(24, "\0"),(25,"DATA"),(26,"MOVIES")})text.Append($"Length of Directory Identifier: {p.Item2.Length}\nPosition of Extent: {p.Item1}\nNumber of Upper Directory: 1\nDirectory Identifier: {p.Item2}\n\n");File.WriteAllText(log,text.ToString());
            var entries=new[]{new SkeletonContentEntry("/DATA/F.BIN",40,1,null,null,IsoOriginalPath:"/DATA/F.BIN"),new SkeletonContentEntry("/MOVIES/G.BIN",41,1,null,null,IsoOriginalPath:"/MOVIES/G.BIN")};
            var inspection=new SkeletonInspectionResult(path,log,SkeletonImageKind.Raw2352,2352,0,64,entries,"TEST",2,0,SkeletonSourceKind.DiscImageCreator);
            var matches=entries.ToDictionary(e=>e.Path,e=>new SkeletonSourceMatch(e,Path.Combine(files,e.Path.Contains("DATA")?"data/f.bin":"Movies/g.bin"),"",false,"Joliet path",e.Path.Contains("DATA")?"data/f.bin":"Movies/g.bin"));
            var preview=await new DicLogImportService().PreviewMatchedJolietNamesAsync(inspection,matches,files,true);
            Assert.True(preview.Update.Updated,string.Join(" | ",preview.Update.Warnings));
            var bridge=Assert.Single(preview.Patches,p=>p.Offset==19L*2352).Replacement;
            int user=mode2?24:16;
            Assert.Equal(3u,BinaryPrimitives.ReadUInt32LittleEndian(bridge.AsSpan(user+44)));
            Assert.Equal(31u,BinaryPrimitives.ReadUInt32LittleEndian(bridge.AsSpan(user+56)));
            Assert.Equal(26u,BinaryPrimitives.ReadUInt32LittleEndian(bridge.AsSpan(user+60)));
            Assert.Equal(30u,BinaryPrimitives.ReadUInt32LittleEndian(bridge.AsSpan(user+64)));
            Assert.Equal(25u,BinaryPrimitives.ReadUInt32LittleEndian(bridge.AsSpan(user+68)));
        }
        finally {Directory.Delete(root,true);}
    }
}
