using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicPathTableOverflowTests
{
    [Theory]
    [InlineData(0,"match")]
    [InlineData(1,"match")]
    [InlineData(2,"match")]
    [InlineData(1,"md5")]
    [InlineData(2,"sha1")]
    [InlineData(1,"captured")]
    [InlineData(1,"partial capture")]
    [InlineData(1,"ordinary file")]
    [InlineData(1,"inconsistent copy")]
    [InlineData(1,"different padding")]
    [InlineData(1,"size")]
    [InlineData(1,"cancel")]
    public async Task WrongRemainingOffsetIsOptionalBoundedAndRequiresEveryHash(int mode,string obstacle)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var pages=Enumerable.Range(0,512).Select(_=>new byte[2048]).ToArray();
            var pvd=pages[16];pvd[0]=1;"CD001"u8.CopyTo(pvd.AsSpan(1));pvd[6]=1;
            Both(pvd.AsSpan(80),512);Both(pvd.AsSpan(132),2060);BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140),18);BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148),20);
            foreach(bool big in new[]{false,true})
            {
                var table=new byte[4096];int at=0;int number=0;
                void Record(string name)
                {
                    byte[] id=name==""?[0]:Encoding.ASCII.GetBytes(name);table[at]=(byte)id.Length;
                    if(big){BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(at+2),40u+(uint)number);BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(at+6),1);}
                    else{BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at+2),40u+(uint)number);BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at+6),1);}
                    id.CopyTo(table,at+8);at+=8+id.Length+(id.Length&1);number++;
                }
                Record("");for(int n=0;n<167;n++)Record(n.ToString("D3"));Record("ALPHA");Record("BEFOREZ");Assert.Equal(2044,at);Record("STREETS");Assert.Equal(2060,at);
                int start=big?20:18;table.AsSpan(0,2048).CopyTo(pages[start]);table.AsSpan(2048,2048).CopyTo(pages[start+1]);
            }
            if(obstacle=="inconsistent copy")pages[21][3]=2;
            var expectedPages=pages.Select(p=>p.ToArray()).ToArray();
            new byte[]{(byte)'E',(byte)'T',(byte)'S',0}.CopyTo(expectedPages[21],0);Array.Fill(expectedPages[21],obstacle=="different padding"?(byte)0:(byte)0x20,4,8);
            byte[] Encode(byte[][] payloads){if(mode==0)return payloads.SelectMany(p=>p).ToArray();return DicJolietPrimaryExtentTests.Raw(payloads,mode);}
            byte[] before=Encode(pages),targetBytes=Encode(expectedPages);string image=Path.Combine(root,"disc.bin"),target=Path.Combine(root,"target.bin"),main=Path.Combine(root,"disc_mainInfo.txt");File.WriteAllBytes(image,before);File.WriteAllBytes(target,targetBytes);
            var hasher=new HashCalculationService();var baseline=await hasher.CalculateAsync(image,new());var wanted=await hasher.CalculateAsync(target,new());int size=mode==0?2048:2352;
            var inspection=new SkeletonInspectionResult(image,"",mode==0?SkeletonImageKind.Cooked2048:SkeletonImageKind.Raw2352,size,0,512,obstacle=="ordinary file"?[new("/DATA",21,1,null,null)]:[],"",0,0,SkeletonSourceKind.DiscImageCreator,wanted.Hashes["CRC32"],obstacle=="md5"?new string('0',32):wanted.Hashes["MD5"],obstacle=="sha1"?new string('0',40):wanted.Hashes["SHA-1"]);
            if(obstacle=="captured")inspection=inspection with{DicExactMainInfoLbas=new HashSet<long>{21}};
            if(obstacle=="partial capture")
            {
                byte[] scrambled=before.AsSpan(21*2352,2352).ToArray();CdPregapScrambleService.ScrambleSectorInPlace(scrambled);
                var capture=new byte[2352];scrambled.AsSpan(0,1328).CopyTo(capture.AsSpan(1024));
                var dump=new StringBuilder("========== OpCode[0xbe]: Check Drive + CD offset ==========\n========== LBA[000021, 0x00015]: Main Channel ==========\n");
                for(int n=0;n<capture.Length;n+=16)dump.AppendLine($"{n:X4} : "+string.Join(' ',capture.AsSpan(n,16).ToArray().Select(b=>b.ToString("X2"))));
                File.WriteAllText(main,dump.ToString());inspection=inspection with{CompanionPaths=[main]};
                Assert.True(DicLogImportService.ReadFillEvidence(inspection,default)[21].Known[0]);
            }
            if(obstacle=="size")inspection=inspection with{SectorCount=513};
            using var stop=new CancellationTokenSource();if(obstacle=="cancel")stop.Cancel();var service=new DicPathTableOverflowRecoveryService();
            if(obstacle=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.TryRecoverAsync(inspection,image,baseline,token:stop.Token));
            else Assert.Equal(obstacle=="match",await service.TryRecoverAsync(inspection,image,baseline) is not null);
            Assert.Equal(obstacle=="match"?targetBytes:before,File.ReadAllBytes(image));Assert.Empty(Directory.GetFiles(root,"*.poweriso-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }
    static void Both(Span<byte> bytes,uint value){BinaryPrimitives.WriteUInt32LittleEndian(bytes,value);BinaryPrimitives.WriteUInt32BigEndian(bytes[4..],value);}
}
