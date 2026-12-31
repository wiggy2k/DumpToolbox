using System.Text;
using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;
using static DumpToolbox.Core.Tests.DicJolietPathTableTerminatorRecoveryTests;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietRetainedRecordWidthTests
{
    [Theory]
    [InlineData(1,"direct")][InlineData(2,"direct")]
    [InlineData(1,"shared")][InlineData(2,"shared")]
    [InlineData(1,"md5")][InlineData(2,"sha1")]
    [InlineData(1,"nohash")][InlineData(2,"missing")]
    [InlineData(1,"capture")][InlineData(2,"root-evidence")]
    [InlineData(1,"semantic")][InlineData(2,"mixed-width")]
    [InlineData(1,"image-source")][InlineData(2,"generated")]
    [InlineData(1,"source-length")][InlineData(2,"not-updated")]
    [InlineData(1,"base")][InlineData(2,"native-disagreement")]
    [InlineData(1,"padding-two")][InlineData(2,"padding-eight")]
    [InlineData(1,"ambiguous")][InlineData(2,"partial-primary")]
    public async Task LoggedPhysicalWidthsAndOrdinaryNamesRequireCompleteEvidenceAndEveryHash(int mode,string fault)
    {
        string root=Path.Combine(Path.GetTempPath(),"retained-width-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string files=Path.Combine(root,"files"),image=Path.Combine(root,"base.bin"),target=Path.Combine(root,"target.bin"),log=Path.Combine(root,"disc_volDesc.txt"),main=Path.Combine(root,"disc_mainInfo.txt");Directory.CreateDirectory(files);
            var pages=Enumerable.Range(0,128).Select(_=>new byte[2048]).ToArray();
            Descriptor(pages[16],1,28,2048,20,22,30);Descriptor(pages[17],2,29,2048,24,26,38);
            pages[18][0]=255;"CD001"u8.CopyTo(pages[18].AsSpan(1));pages[18][6]=1;
            foreach(int at in new[]{20,22,24,26})
            {
                bool joliet=at>=24,be=at is 22 or 26;int n=Table(pages[at],joliet?29u:28u,1,[0],be);
                Table(pages[at].AsSpan(n),joliet?31u:30u,1,joliet?Encoding.BigEndianUnicode.GetBytes("Photos"):"FOLDER~1"u8.ToArray(),be);
            }
            var entries=new List<SkeletonContentEntry>();var matches=new Dictionary<string,SkeletonSourceMatch>();
            string[] names=["a photograph.bin","Readme.txt","data.raw","Photos/another picture.bin"];
            for(int n=0;n<names.Length;n++)
            {
                uint lba=(uint)(60+n);byte[] data=[(byte)lba,3,7,9];data.CopyTo(pages[lba],0);
                string source=Path.Combine(files,names[n].Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(source)!);File.WriteAllBytes(source,data);
                string alias=n==3?"/FOLDER~1/F3.BIN":"/F"+n+".BIN";
                var entry=new SkeletonContentEntry(alias,lba,4,null,null,RequiresSource:true,RecordingTime:new(2010,1,1,0,0,0,TimeSpan.Zero));entries.Add(entry);
                matches[alias]=new(entry,source,"",false,"ordinary exact file size",names[n]);
            }
            int Header(byte[] page,uint self,uint parent)
            {int n=Record(page,self,2048,2,[0]);return n+Record(page.AsSpan(n),parent,2048,2,[1]);}
            int Padded(Span<byte> page,uint extent,uint length,byte flags,byte[] id,int total)
            {int n=Record(page,extent,length,flags,id);Assert.True(total>=n);page.Slice(n,total-n).Clear();page[0]=(byte)total;return total;}
            int selectedPadding=fault=="padding-two"?2:fault=="padding-eight"?8:4;
            int Width(string name,int? padding=null)=>33+Encoding.BigEndianUnicode.GetByteCount(name)+1+(padding??selectedPadding);
            int n0=Header(pages[28],28,28),n1=Header(pages[30],30,28);
            n0+=Padded(pages[28].AsSpan(n0),30,2048,2,"FOLDER~1"u8.ToArray(),Width("Photos"));
            for(int n=0;n<4;n++)
            {
                string name=names[n].Split('/')[^1];int total=Width(name,fault=="mixed-width"&&n==1?6:selectedPadding);byte[] alias=Encoding.ASCII.GetBytes("F"+n+".BIN");
                if(n<3){int at=n0;n0+=Padded(pages[28].AsSpan(n0),(uint)(fault=="ambiguous"&&n==1?60:60+n),4,0,alias,total);if(fault=="semantic"&&n==0)pages[28][at+total-1]=1;}
                else n1+=Padded(pages[30].AsSpan(n1),63,4,0,alias,total);
            }
            void Joliet(byte[][] data,bool padded)
            {
                int a=Header(data[29],29,29),b=Header(data[31],31,29);
                byte[] id=Encoding.BigEndianUnicode.GetBytes("Photos");a+=Padded(data[29].AsSpan(a),31,2048,2,id,34+id.Length+(padded?selectedPadding:0));
                for(int n=0;n<4;n++)
                {
                    string name=names[n].Split('/')[^1]+(padded?"":";1");id=Encoding.BigEndianUnicode.GetBytes(name);int size=34+id.Length+(padded?selectedPadding:0);
                    if(n<3)a+=Padded(data[29].AsSpan(a),(uint)(60+n),4,0,id,size);else b+=Padded(data[31].AsSpan(b),63,4,0,id,size);
                }
            }
            var wanted=pages.Select(p=>p.ToArray()).ToArray();Joliet(pages,false);Joliet(wanted,true);
            byte[] before=DicJolietPrimaryExtentTests.Raw(pages,mode),expected=DicJolietPrimaryExtentTests.Raw(wanted,mode);File.WriteAllBytes(image,before);File.WriteAllBytes(target,expected);
            File.WriteAllText(log,"========== LBA[000016, test]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 128\n");
            var text=new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach(int lba in new[]{16,20,22,28,30})
            {
                if(fault=="partial-primary"&&lba==30)continue;
                byte[] captured=pages[lba].ToArray();if(fault=="native-disagreement"&&lba==28)captured[110]^=1;
                DicJolietPrimaryExtentTests.Dump(text,lba,captured);
            }
            if(fault!="root-evidence")DicJolietPrimaryExtentTests.Dump(text,17,pages[17]);
            if(fault=="capture")DicJolietPrimaryExtentTests.Dump(text,29,pages[29]);File.WriteAllText(main,text.ToString());
            var hasher=new HashCalculationService();var hashes=await hasher.CalculateAsync(target,new());
            var inspection=new SkeletonInspectionResult(image,log,SkeletonImageKind.Raw2352,2352,0,128,entries,"",4,0,SkeletonSourceKind.DiscImageCreator,hashes.Hashes["CRC32"],hashes.Hashes["MD5"],hashes.Hashes["SHA-1"],CompanionPaths:[main]);
            if(fault=="md5")inspection=inspection with{ExpectedImageMd5=new string('0',32)};if(fault=="sha1")inspection=inspection with{ExpectedImageSha1=new string('0',40)};
            if(fault=="nohash")inspection=inspection with{ExpectedImageMd5=null,ExpectedImageSha1=null};if(fault=="base")inspection=inspection with{BaseLba=1};
            if(fault=="missing")matches.Remove(entries[0].Path);if(fault=="image-source")matches[entries[0].Path]=matches[entries[0].Path] with{SourceImageLba=60};
            if(fault=="generated")matches[entries[0].Path]=matches[entries[0].Path] with{GeneratedPayload=[60,3,7,9]};if(fault=="source-length")File.AppendAllText(matches[entries[0].Path].SourcePath,"x");
            var current=new DicJolietNameUpdateResult(fault!="not-updated",4,0,4,"ordinary source names",[]){RecordOrdering=JolietRecordOrdering.CaseSensitiveUcs2Identifier,PathTableOrdering=JolietPathTableOrdering.PreservePrimaryDirectoryOrder};
            var baseline=await hasher.CalculateAsync(image,new());bool accepted;
            if(fault=="shared")accepted=await new DicRebuildRecoveryService().TryRecoverAsync(inspection,new(image,4,0,before.Length),matches,files,current,false,baseline)==true;
            else accepted=await new DicJolietRetainedRecordWidthRecoveryService().TryRecoverAsync(inspection,image,matches,files,current,baseline) is not null;
            Assert.Equal(fault is "direct" or "shared" or "padding-two" or "padding-eight",accepted);Assert.Equal(accepted?expected:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
}
