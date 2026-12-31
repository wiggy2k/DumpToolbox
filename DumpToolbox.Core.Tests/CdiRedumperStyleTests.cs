using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class CdiRedumperStyleTests
{
    [Theory]
    [InlineData(1,2352,0x00)][InlineData(1,2352,0x55)]
    [InlineData(2,2352,0x00)][InlineData(2,2352,0x55)]
    [InlineData(1,2368,0x00)][InlineData(1,2368,0x55)]
    [InlineData(2,2368,0x00)][InlineData(2,2368,0x55)]
    [InlineData(1,2448,0x00)][InlineData(1,2448,0x55)]
    [InlineData(2,2448,0x00)][InlineData(2,2448,0x55)]
    [InlineData(2,2336,0x00)][InlineData(2,2336,0x55)]
    [InlineData(1,2048,0x00)][InlineData(1,2048,0x55)]
    [InlineData(2,2048,0x00)][InlineData(2,2048,0x55)]
    public async Task ReadbackPolicyUsesStoredEdcAndKeepsSubchannelAligned(int mode,int stored,byte fill)
    {
        string root=NewRoot();try
        {
            var frames=Frames(mode);string source=Path.Combine(root,"input.cdi");
            byte[] cdi=Cdi([(mode,stored,2,0L,frames)]);File.WriteAllBytes(source,cdi);
            var result=await new Cdi2BinService().ConvertRedumperStyleAsync(source,Path.Combine(root,"out.bin"),Path.Combine(root,"out.cue"),stored==2448,errorFill:fill);
            byte[] actual=File.ReadAllBytes(result.OutputBinPath);
            Assert.Equal(4,result.SectorCount);Assert.Equal(4*2352,result.OutputBytes);Assert.Equal(2,result.OmittedFirstPregapSectors);
            bool hasStoredEdc=stored!=2048;Assert.Equal(hasStoredEdc?1:0,result.FilledUnreadableSectors);
            for(int n=0;n<4;n++)
            {
                byte[] expected=frames[n];
                if(stored==2048)
                {
                    expected=new byte[2352];Iso2BinService.BuildRawSectorFromCooked(frames[n].AsSpan(mode==1?16:24,2048),expected,n,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);
                }
                else if(n==1)
                {
                    // Independent expected error frame: sync + BCD 00:02:01,
                    // declared data mode, then exactly 2336 fill bytes.
                    expected=Enumerable.Repeat(fill,2352).ToArray();expected[0]=expected[11]=0;expected.AsSpan(1,10).Fill(255);
                    expected[12]=0;expected[13]=2;expected[14]=1;expected[15]=(byte)mode;
                }
                Assert.Equal(expected,actual.AsSpan(n*2352,2352).ToArray());
            }
            Assert.Contains("INDEX 01 00:00:00",File.ReadAllText(result.OutputCuePath));Assert.DoesNotContain("INDEX 00",File.ReadAllText(result.OutputCuePath));
            if(stored==2448)
            {
                byte[] expected=Enumerable.Range(0,4).SelectMany(n=>Enumerable.Repeat((byte)(0xA0+n),96)).ToArray();Assert.Equal(expected,File.ReadAllBytes(result.OutputSubPath!));
            }
            Assert.Equal(cdi,File.ReadAllBytes(source));Assert.Empty(Directory.GetFiles(root,"*.partial"));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory][InlineData(1)][InlineData(2)]
    public async Task StandardConversionOmitsFirstPregapAndPreservesInvalidRawBytes(int mode)
    {
        string root=NewRoot();try
        {
            var frames=Frames(mode);var original=Cdi([(mode,2352,2,0L,frames)]);string source=Path.Combine(root,"input.cdi");File.WriteAllBytes(source,original);
            var inspections = new List<Cdi2BinInspection>();
            var converter = new Cdi2BinService { InspectionCompleted = inspections.Add };
            var result = await converter.ConvertAsync(source, Path.Combine(root, "out.bin"), Path.Combine(root, "out.cue"), false);
            var layout = Assert.Single(inspections);
            Assert.Equal(layout.OutputSectors - layout.Tracks[0].PregapSectors, result.SectorCount);
            byte[] expected=frames.SelectMany(f=>f).ToArray();Assert.Equal(expected,File.ReadAllBytes(result.OutputBinPath));
            Assert.Equal(4,result.SectorCount);Assert.Equal(2,result.OmittedFirstPregapSectors);Assert.Equal(0,result.FilledUnreadableSectors);Assert.Contains("INDEX 01 00:00:00",File.ReadAllText(result.OutputCuePath));Assert.DoesNotContain("INDEX 00",File.ReadAllText(result.OutputCuePath));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task LaterStoredPregapAndAudioAreRetainedWithShiftedCueIndices()
    {
        string root=NewRoot();try
        {
            byte[][] data=Frames(1).Take(2).ToArray();byte[][] audio=[Enumerable.Repeat((byte)0xCC,2352).ToArray(),Enumerable.Repeat((byte)0xAA,2352).ToArray()];
            string source=Path.Combine(root,"mixed.cdi");File.WriteAllBytes(source,Cdi([(1,2352,2,0L,data),(0,2352,1,3L,audio)]));
            var result=await new Cdi2BinService().ConvertRedumperStyleAsync(source,Path.Combine(root,"out.bin"),Path.Combine(root,"out.cue"),false);
            Assert.Equal(5,result.SectorCount);Assert.Equal(1,result.FilledUnreadableSectors);byte[] output=File.ReadAllBytes(result.OutputBinPath);
            Assert.Equal(new byte[2352],output.AsSpan(2*2352,2352).ToArray());Assert.Equal(audio.SelectMany(f=>f).ToArray(),output.AsSpan(3*2352).ToArray());
            string cue=File.ReadAllText(result.OutputCuePath);Assert.Contains("TRACK 02 AUDIO",cue);Assert.Contains("INDEX 00 00:00:02",cue);Assert.Contains("INDEX 01 00:00:03",cue);
        }
        finally{Directory.Delete(root,true);}
    }

    private static string NewRoot(){string root=Path.Combine(Path.GetTempPath(),"cdi-readback-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);return root;}
    private static byte[][] Frames(int mode)
    {
        var frames=new byte[4][];
        for(int n=0;n<4;n++){frames[n]=new byte[2352];Iso2BinService.BuildRawSectorFromCooked(Enumerable.Repeat((byte)(65+n),2048).ToArray(),frames[n],n,mode==1?CdSectorMode.Mode1:CdSectorMode.Mode2Form1);}
        frames[1][mode==1?2064:2072]^=1;frames[2][2248]^=1; // EDC error, then ECC-only control.
        if(mode==2){frames[3][18]=frames[3][22]=0x28;frames[3][2348]^=1;} // Form2 must remain untouched.
        return frames;
    }
    private static byte[] Cdi((int Mode,int Stored,int Pregap,long Lba,byte[][] Frames)[] tracks)
    {
        using var image=new MemoryStream();
        foreach(var t in tracks)
        {
            image.Write(new byte[t.Pregap*t.Stored]);
            for(int n=0;n<t.Frames.Length;n++)
            {
                int offset=t.Stored==2048?(t.Mode==1?16:24):t.Stored==2336?16:0;int length=Math.Min(t.Stored,2352);image.Write(t.Frames[n],offset,length);
                if(t.Stored>2352)image.Write(Enumerable.Repeat((byte)(0xA0+n),t.Stored-2352).ToArray());
            }
        }
        uint descriptor=(uint)image.Length;
        using(var w=new BinaryWriter(image,Encoding.ASCII,true))
        {
            w.Write((ushort)1);w.Write((ushort)tracks.Length);
            for(int n=0;n<tracks.Length;n++)
            {
                var t=tracks[n];w.Write(0u);byte[] mark=[0,0,1,0,0,0,255,255,255,255];w.Write(mark);w.Write(mark);w.Write(new byte[4]);w.Write((byte)0);
                w.Write(new byte[31]);w.Write((ushort)2);w.Write((uint)t.Pregap);w.Write((uint)t.Frames.Length);w.Write(0u);w.Write(new byte[2]);w.Write((byte)t.Mode);w.Write(new byte[7]);
                w.Write(0u);w.Write((uint)n);w.Write((uint)t.Lba);w.Write(t.Frames.Length);w.Write(new byte[16]);w.Write(t.Stored==2048?0u:t.Stored==2336?1u:t.Stored==2352?2u:3u);
                w.Write(new byte[5]);w.Write(t.Pregap+t.Frames.Length);w.Write(new byte[107]);w.Write(0u);w.Write(new byte[2]);w.Write((byte)0);w.Write(new byte[5]);
            }
            w.Write(0x80000004u);w.Write(descriptor);
        }
        return image.ToArray();
    }
}
