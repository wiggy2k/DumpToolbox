using System.Text;
using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPathTableTerminatorRecoveryTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicAplixEmptyInitializerTests
{
    [Theory]
    [InlineData(1,"direct")][InlineData(2,"direct")]
    [InlineData(1,"shared")][InlineData(2,"shared")]
    [InlineData(1,"stub-only")][InlineData(2,"stub-only")]
    [InlineData(1,"shifted-terminator")][InlineData(2,"shifted-terminator")]
    [InlineData(1,"omit-versions")][InlineData(2,"omit-versions")]
    [InlineData(1,"omit-shared")][InlineData(2,"omit-shared")]
    [InlineData(1,"omit-md5")][InlineData(2,"omit-sha1")]
    [InlineData(1,"omit-capture")][InlineData(2,"omit-capture")]
    [InlineData(1,"occupied")][InlineData(2,"table-overlap")]
    [InlineData(1,"writer")][InlineData(2,"writer")]
    [InlineData(1,"md5")][InlineData(2,"sha1")]
    [InlineData(1,"capture")][InlineData(2,"root-evidence")]
    [InlineData(1,"table-evidence")]
    [InlineData(1,"missing")][InlineData(2,"image-source")]
    [InlineData(1,"generated")][InlineData(2,"source-length")]
    [InlineData(1,"nohash")][InlineData(2,"not-updated")]
    [InlineData(1,"base")][InlineData(2,"untrusted-name")]
    public async Task CapturedRootAndDescriptorGeometrySelectInitializerAloneOrWithPlacement(int mode,string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),"aplix-initializer-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string files=Path.Combine(root,"files"),image=Path.Combine(root,"base.bin"),target=Path.Combine(root,"target.bin"),log=Path.Combine(root,"disc_volDesc.txt"),main=Path.Combine(root,"disc_mainInfo.txt");Directory.CreateDirectory(files);
            string z="Z",boot="boot.dat";
            var pages=Enumerable.Range(0,128).Select(_=>new byte[2048]).ToArray();
            Descriptor(pages[16],1,28,2048,24,26,30);Descriptor(pages[17],2,40,2048,34,36,32);
            pages[16].AsSpan(574,128).Clear();
            byte[] clock=[105,9,8,7,6,5,36];clock.CopyTo(pages[16],174);Encoding.ASCII.GetBytes(fault=="writer"?"UNRELATED FORMATTER":"CDWRITER(TM) ISO 9660 FORMATTER VERSION 3.00 RELEASE 3.20, APLIX CORPORATION, TOKYO, JAPAN").CopyTo(pages[16],446);
            Encoding.ASCII.GetBytes("2006090807060500").CopyTo(pages[16],813);pages[16][829]=0;
            pages[18][0]=255;"CD001"u8.CopyTo(pages[18].AsSpan(1));pages[18][6]=1;
            foreach(int at in new[]{24,26}){bool be=at==26;int n=Table(pages[at],28,1,[0],be);n+=Table(pages[at].AsSpan(n),32,1,"A"u8.ToArray(),be);Table(pages[at].AsSpan(n),30,1,Encoding.ASCII.GetBytes(z),be);}
            int Header(byte[] page,uint self,uint parent){int n=Record(page,self,2048,2,[0]);return n+Record(page.AsSpan(n),parent,2048,2,[1]);}
            int pos=Header(pages[28],28,28);pos+=Record(pages[28].AsSpan(pos),32,2048,2,"A"u8.ToArray());pos+=Record(pages[28].AsSpan(pos),30,2048,2,Encoding.ASCII.GetBytes(z));
            int a=Header(pages[32],32,28),b=Header(pages[30],30,28);
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            var paths=new[]{("/A/A.BIN","a/a.bin",60),("/"+z+"/Z.BIN",z+"/z.bin",61),("/DATA.DAT","data.dat",62),("/"+boot.ToUpperInvariant(),boot,63)};
            foreach(var row in paths)
            {
                string source=Path.Combine(files,row.Item2.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(source)!);byte[] data=[(byte)row.Item3,1,3,7];File.WriteAllBytes(source,data);data.CopyTo(pages[row.Item3],0);
                var entry=new SkeletonContentEntry(row.Item1,(uint)row.Item3,4,null,null,RequiresSource:true,RecordingTime:new(2010,1,1,0,0,0,TimeSpan.Zero));entries.Add(entry);matches[entry.Path]=new(entry,source,"",false,"Joliet collision alias -> DIC primary ISO9660 record + exact unique size",row.Item2);
                byte[] id=Encoding.ASCII.GetBytes(row.Item1.Split('/')[^1]+";1");if(row.Item3==60)a+=Record(pages[32].AsSpan(a),60,4,0,id);else if(row.Item3==61)b+=Record(pages[30].AsSpan(b),61,4,0,id);else pos+=Record(pages[28].AsSpan(pos),(uint)row.Item3,4,0,id);
            }
            int term=18;if(fault=="shifted-terminator"){pages[18][0]=3;term=19;pages[19][0]=255;"CD001"u8.CopyTo(pages[19].AsSpan(1));pages[19][6]=1;}
            File.WriteAllBytes(image,DicJolietPrimaryExtentTests.Raw(pages,mode));File.WriteAllText(log,"========== LBA[000016, test]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 128\n");
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");foreach(int lba in new[]{16,26,28,30,32})DicJolietPrimaryExtentTests.Dump(text,lba,pages[lba]);if(fault!="table-evidence")DicJolietPrimaryExtentTests.Dump(text,24,pages[24]);if(fault!="root-evidence")DicJolietPrimaryExtentTests.Dump(text,17,pages[17]);File.WriteAllText(main,text.ToString());
            var inspection=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,128,entries,"",4,0,SkeletonSourceKind.DiscImageCreator,CompanionPaths:[main]);
            var current=await new DicLogImportService().ApplyMatchedJolietNamesAsync(inspection,matches,files,false);Assert.True(current.Updated,string.Join(";",current.Warnings));
            byte[] before=File.ReadAllBytes(image),expected=before.ToArray();int user=mode==1?16:24;
            uint Le(byte[] bytes,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
            List<byte[]> Rows(uint lba)
            {
                var list=new List<byte[]>();int start=checked((int)lba*2352+user);for(int n=0;n<2048&&before[start+n]>0;){int length=before[start+n];list.Add(before.AsSpan(start+n,length).ToArray());n+=length;}return list;
            }
            string Name(byte[] row)=>row[32]==1&&row[33] is 0 or 1?"#"+row[33]:Encoding.BigEndianUnicode.GetString(row,33,row[32]);
            var rootRows=Rows(40);var dirA=rootRows.Single(r=>Name(r)=="a");var dirZ=rootRows.Single(r=>Name(r)==z);uint oldA=Le(dirA,2),oldZ=Le(dirZ,2);var aRows=Rows(oldA);var zRows=Rows(oldZ);
            void Both(Span<byte> bytes,uint value){BinaryPrimitives.WriteUInt32LittleEndian(bytes,value);BinaryPrimitives.WriteUInt32BigEndian(bytes[4..],value);}
            void WriteRows(int lba,int parent,List<byte[]> rows)
            {
                var payload=new byte[2048];int at=0;foreach(var original in rows)
                {
                    var row=original.ToArray();
                    if(fault.StartsWith("omit-",StringComparison.Ordinal)&&(row[25]&2)==0)
                    {
                        string name=Name(row);Assert.EndsWith(";1",name);
                        byte[] id=Encoding.BigEndianUnicode.GetBytes(name[..^2]);
                        row=new byte[33+id.Length+(id.Length%2==0?1:0)];
                        original.AsSpan(0,33).CopyTo(row);row[0]=(byte)row.Length;row[32]=(byte)id.Length;id.CopyTo(row,33);
                    }
                    if(row[32]==1&&row[33] is 0 or 1)Both(row.AsSpan(2),row[33]==0?(uint)lba:(uint)parent);row.CopyTo(payload,at);at+=row.Length;
                }
                Iso2BinService.BuildRawSectorFromCooked(payload,expected.AsSpan(lba*2352,2352),lba,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);
            }
            if(fault!="stub-only")
            {
            // Independent fixed physical order: native root, native Z, native A.
            foreach(uint old in new[]{40u,oldA,oldZ})Iso2BinService.BuildRawSectorFromCooked(new byte[2048],expected.AsSpan((int)old*2352,2352),(int)old,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);
            Both(dirZ.AsSpan(2),41);Both(dirA.AsSpan(2),42);
            WriteRows(40,40,rootRows);WriteRows(41,40,zRows);WriteRows(42,40,aRows);
            // Keep the independently generated table's names, order and parent
            // numbers. Only physical directory addresses change.
            foreach(int lba in new[]{34,36})
            {
                var data=before.AsSpan(lba*2352+user,2048).ToArray();bool be=lba==36;
                for(int n=0;n<2048&&data[n]>0;)
                {
                    int length=data[n];string name=length==1?"/":Encoding.BigEndianUnicode.GetString(data,n+8,length);
                    uint extent=name=="/"?40u:name=="Z"?41u:name=="a"?42u:throw new InvalidDataException("Unexpected fixture directory");
                    if(be)BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(n+2),extent);else BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(n+2),extent);
                    n+=8+length+(length&1);
                }
                Iso2BinService.BuildRawSectorFromCooked(data,expected.AsSpan(lba*2352,2352),lba,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);
            }
            }
            // Independent standard empty initializer: two root-only path tables
            // and two 34-byte records. The timestamp is the captured ROOT date,
            // deliberately different from the volume-creation date above.
            uint stubRoot=(uint)(term+3);var stubs=Enumerable.Range(0,3).Select(_=>new byte[2048]).ToArray();Table(stubs[0],stubRoot,1,[0],false);Table(stubs[1],stubRoot,1,[0],true);
            int size=Record(stubs[2],stubRoot,2048,2,[0]);Record(stubs[2].AsSpan(size),stubRoot,2048,2,[1]);clock.CopyTo(stubs[2],18);clock.CopyTo(stubs[2],size+18);
            for(int n=0;n<3;n++)Iso2BinService.BuildRawSectorFromCooked(stubs[n],expected.AsSpan((term+1+n)*2352,2352),term+1+n,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);
            File.WriteAllBytes(target,expected);var hasher=new HashCalculationService();var hash=await hasher.CalculateAsync(target,new());inspection=inspection with{ExpectedImageCrc32=hash.Hashes["CRC32"],ExpectedImageMd5=hash.Hashes["MD5"],ExpectedImageSha1=hash.Hashes["SHA-1"]};
            if(fault=="capture"){var x=new StringBuilder(File.ReadAllText(main));DicJolietPrimaryExtentTests.Dump(x,term+1,new byte[2048]);File.WriteAllText(main,x.ToString());}
            if(fault=="omit-capture"){var x=new StringBuilder(File.ReadAllText(main));DicJolietPrimaryExtentTests.Dump(x,40,before.AsSpan(40*2352+user,2048).ToArray());File.WriteAllText(main,x.ToString());}
            if(fault=="omit-md5")inspection=inspection with{ExpectedImageMd5=new string('0',32)};if(fault=="omit-sha1")inspection=inspection with{ExpectedImageSha1=new string('0',40)};
            if(fault=="md5")inspection=inspection with{ExpectedImageMd5=new string('0',32)};if(fault=="sha1")inspection=inspection with{ExpectedImageSha1=new string('0',40)};if(fault=="nohash")inspection=inspection with{ExpectedImageMd5=null,ExpectedImageSha1=null};if(fault=="base")inspection=inspection with{BaseLba=1};
            if(fault=="missing")matches.Remove(entries[0].Path);if(fault=="image-source")matches[entries[0].Path]=matches[entries[0].Path] with{SourceImageLba=60};if(fault=="generated")matches[entries[0].Path]=matches[entries[0].Path] with{GeneratedPayload=[60,1,3,7]};if(fault=="untrusted-name")matches[entries[0].Path]=matches[entries[0].Path] with{SourceRelativePath=null};if(fault=="source-length")File.AppendAllText(matches[entries[0].Path].SourcePath,"x");if(fault=="not-updated")current=current with{Updated=false};
            if(fault=="occupied"){var imageBytes=File.ReadAllBytes(image);var payload=new byte[2048];payload[111]=99;Iso2BinService.BuildRawSectorFromCooked(payload,imageBytes.AsSpan((term+1)*2352,2352),term+1,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);File.WriteAllBytes(image,imageBytes);}
            if(fault=="table-overlap"){var imageBytes=File.ReadAllBytes(image);var payload=imageBytes.AsSpan(16*2352+user,2048).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(140),20);Iso2BinService.BuildRawSectorFromCooked(payload,imageBytes.AsSpan(16*2352,2352),16,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);File.WriteAllBytes(image,imageBytes);}
            before=File.ReadAllBytes(image);
            var baseline=await hasher.CalculateAsync(image,new());bool accepted=fault is "shared" or "omit-shared"?await new DicRebuildRecoveryService().TryRecoverAsync(inspection,new(image,4,0,before.Length),matches,files,current,false,baseline)==true:await new DicAplixEmptyInitializerRecoveryService().TryRecoverAsync(inspection,image,matches,files,current,baseline) is not null;
            Assert.Equal(fault is "direct" or "shared" or "stub-only" or "shifted-terminator" or "omit-versions" or "omit-shared",accepted);Assert.Equal(accepted?expected:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
}
