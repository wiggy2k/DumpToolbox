using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicC2AlignmentTests
{
    [Theory]
    [InlineData("ASUS BW-16D1HT",0)]
    [InlineData("PLEXTOR PREMIUM",294)] [InlineData("PLEXTOR PREMIUM2",294)]
    [InlineData("PLEXTOR PX-708A",294)] [InlineData("PLEXTOR PX-708A2",294)]
    [InlineData("PLEXTOR PX-704A",294)] [InlineData("PLEXTOR PX-320A",294)]
    [InlineData("PLEXTOR PX-W4012TA",294)] [InlineData("PLEXTOR PX-W4012TS",294)]
    [InlineData("PLEXTOR PX-W4824A",294)] [InlineData("PLEXTOR PX-W5224A",294)]
    [InlineData("PLEXTOR PX-712A",295)] [InlineData("PLEXTOR PX-714A",295)]
    [InlineData("PLEXTOR PX-716A",295)] [InlineData("PLEXTOR PX-716AL",295)]
    [InlineData("PLEXTOR PX-755A",295)] [InlineData("PLEXTOR PX-760A",295)]
    public void KnownDriveLatency(string drive,int expected) => Assert.Equal(expected,DicC2AlignmentRules.DriveOffset(drive));

    private static IEnumerable<object[]> BaseLayouts()
    {
        foreach(bool wrongSha in new[]{false,true})
        {
            yield return ["20210601","PLEXTOR PREMIUM",-492,4,-4L,1,wrongSha];
            yield return ["20221031","PLEXTOR PX-760A",-492,4,-12L,1,wrongSha];
            yield return ["20210701","PLEXTOR PREMIUM2",492,4,-4L,1,wrongSha];
            yield return ["20221102","PLEXTOR PREMIUM",-492,5,-1860L,1,wrongSha];
            yield return ["20230329","PLEXTOR PX-760A",-492,5,-1868L,1,wrongSha];
            yield return ["20221102","PLEXTOR PX-712A",492,5,-500L,1,wrongSha];
            yield return ["20230331","PLEXTOR PX-760A",-492,5,-1860L,1,wrongSha];
            yield return ["20261204","PLEXTOR PX-712A",492,5,-492L,1,wrongSha];
            yield return ["20230501","ASUS BW-16D1HT",1152,5,-1152L,1,wrongSha]; // Flags cross bitmap records.
            yield return ["20230501","PLEXTOR PX-760A",3000,6,-3000L,2,wrongSha];
            yield return ["20230501","PLEXTOR PREMIUM",-3000,6,-1704L,0,wrongSha];
            yield return ["20230501","PLEXTOR PX-760A\nProductRevisionLevel: 1.06",0,4,-2360L,2,wrongSha];
            yield return ["20230501","ASUS BW-16D1HT",0,4,0L,1,wrongSha];
        }
    }

    public static IEnumerable<object[]> Layouts()
    {
        foreach(var row in BaseLayouts()) yield return row.Concat(new object[]{null!}).ToArray();
        const string oldRewrite="good. Rewrote .scm[2844-5195(b1c-144b)] .c2[355-648(163-288)]";
        const string newRewrite="good. Rewrote .scm[2844-5195(b1c-144b)] .c2[294-587(126-24b)]";
        foreach(bool wrong in new[]{false,true})
        {
            yield return ["20210701","PLEXTOR PREMIUM",-492,4,4L,1,wrong,oldRewrite];
            yield return ["20221031","PLEXTOR PX-760A",-492,4,-4L,1,wrong,oldRewrite];
            yield return ["20221102","PLEXTOR PREMIUM",-492,5,492L,1,wrong,newRewrite];
            yield return ["20230329","PLEXTOR PX-760A",-492,5,484L,1,wrong,newRewrite];
            yield return ["20230331","PLEXTOR PX-760A\nProductRevisionLevel: 1.07",-492,5,492L,1,wrong,newRewrite];
        }
    }

    [Theory] [MemberData(nameof(Layouts))]
    public async Task ReplaysVersionedBitmapWithWholeImageHashGuard(string date,string drive,int combined,int records,
        long adjustment,int loggedLba,bool wrongSha,string? rewrite)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image=Path.Combine(root,"rebuilt.bin"), stem=Path.Combine(root,"disc");
            var bytes=new byte[4*2352];new Random(731).NextBytes(bytes);
            for(int i=0;i<4;i++)
            {
                var frame=bytes.AsSpan(i*2352,2352).ToArray();frame[15]=1;frame.AsSpan(2068,8).Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2064),CdRawSectorCodec.ComputeEdc(frame.AsSpan(0,2064)));
                CdRawSectorCodec.GenerateEcc(frame,false);frame.CopyTo(bytes,i*2352);
            }
            var flags=new HashSet<int>();foreach(int first in new[]{1140,1148,1156,1192,1200,1208})for(int i=0;i<4;i++)flags.Add(first+i);
            var target=(byte[])bytes.Clone();DicPlextorC2RecoveryService.Interpolate(bytes.AsSpan(2352,2352).ToArray(),flags).CopyTo(target,2352);
            File.WriteAllBytes(image,bytes);string expected=Path.Combine(root,"target.bin");File.WriteAllBytes(expected,target);
            var hashes=await new HashCalculationService().CalculateAsync(expected,new());
            var bitmap=new byte[records*294];
            foreach(int offset in flags){long bit=2352+offset-adjustment;bitmap[bit/8]|=(byte)(128>>(int)(bit%8));}
            File.WriteAllBytes(stem+".c2",bitmap);
            File.WriteAllText(stem+"_drive.txt",drive);
            File.WriteAllText(stem+"_disc.txt",$"Combined Offset(Byte) {combined}");
            File.WriteAllText(stem+$"_{date}T120000.txt","DiscImageCreator cd E image.bin 8 /c2 20");
            // Newer logs use LBA[n] without the old comma/hex field.
            File.WriteAllText(stem+"_c2Error.txt",$"LBA[{loggedLba}] Detected C2 error 24 bit");
            if(rewrite is not null)File.AppendAllText(stem+"_c2Error.txt","\n"+rewrite);
            var inspection=new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,4,[],"",0,0,
                SkeletonSourceKind.DiscImageCreator,hashes.Hashes["CRC32"],hashes.Hashes["MD5"],wrongSha?new string('0',40):hashes.Hashes["SHA-1"],[stem+"_disc.txt"]);
            var result=await new DicPlextorC2RecoveryService().TryCreateVersionsAsync(inspection,image);
            Assert.Equal(!wrongSha,result is not null);Assert.Equal(wrongSha?bytes:target,File.ReadAllBytes(image));
            var alternatives=Directory.GetFiles(root,"*.corrected-*.bin");
            if(wrongSha)Assert.Empty(alternatives);else Assert.Equal(bytes,File.ReadAllBytes(Assert.Single(alternatives)));
            Assert.Empty(Directory.GetFiles(root,"*.c2-candidate"));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("20221101",294,2)] [InlineData("20230330",295,2)]
    public void TransitionBuildsRetainOnlySourceSupportedAlternatives(string date,int native,int expected)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string stem=Path.Combine(root,"disc");File.WriteAllText(stem+$"_{date}T120000.txt","command");
            // Zero combined offset makes both November policies byte-identical: deduplicate.
            var plans=DicC2AlignmentRules.Resolve(stem,4,4*294,(native==295?"PLEXTOR PX-760A":"PLEXTOR PREMIUM")+"\nProductRevisionLevel: 1.07",0,out _);
            Assert.Equal(date=="20221101"?1:expected,plans.Count);
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("20200101","PLEXTOR PREMIUM")]
    [InlineData("20270101","PLEXTOR PREMIUM")]
    [InlineData("20210701","UNKNOWN")]
    public void UnknownEvidenceDeclines(string date,string drive)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try{string stem=Path.Combine(root,"disc");File.WriteAllText(stem+$"_{date}T120000.txt","command");Assert.Empty(DicC2AlignmentRules.Resolve(stem,4,4*294,drive,0,out _));}
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("1.07","command",0L)]
    [InlineData("1.06","command",-2360L)]
    [InlineData("1.07","DiscImageCreator cd E image.bin 8 /c2 20 0 294",-8L)]
    [InlineData("1.07","DiscImageCreator cd E image.bin 8 /c2 20 0 0",-2360L)]
    public void FirmwareAndManualWriterOffsetsAreSeparateFromHardwareLatency(string firmware,string command,long expected)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string stem=Path.Combine(root,"disc");File.WriteAllText(stem+"_20230501T120000.txt",command);
            var plans=DicC2AlignmentRules.Resolve(stem,4,4*294,"PLEXTOR PX-760A\nProductRevisionLevel: "+firmware,0,out _);
            Assert.Equal(expected,Assert.Single(plans).ByteAdjustment);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void ConflictingBuildsAndUnmodelledReadModesDecline()
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            string stem=Path.Combine(root,"disc"), command=stem+"_20230501T120000.txt";
            File.WriteAllText(command,"DiscImageCreator cd E image.bin /be");
            Assert.Empty(DicC2AlignmentRules.Resolve(stem,4,4*294,"PLEXTOR PREMIUM",0,out _));
            File.WriteAllText(command,"command");File.WriteAllText(stem+"_20210701T120000.txt","command");
            Assert.Empty(DicC2AlignmentRules.Resolve(stem,4,4*294,"PLEXTOR PREMIUM",0,out _));
        }
        finally{Directory.Delete(root,true);}
    }
}
