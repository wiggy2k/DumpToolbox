using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class AssociatedResourceForkTests
{
    [Fact]
    public async Task PrivateForkNamesIdentifyOwnersWithoutTrustingEnvelopeGeometry()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string provider = Path.Combine(root, IsoExtractionManifestService.PrivateDirectoryName, "files"); Directory.CreateDirectory(provider);
        try
        {
            var entries = new List<SkeletonContentEntry>();
            foreach (var (name,n) in new[] { ("FIRST.BIN",0),("SECOND.BIN",1) })
            {
                var bytes = new byte[350]; Write(bytes,0,256);Write(bytes,4,320);Write(bytes,8,64);Write(bytes,12,30);bytes.AsSpan(0,16).CopyTo(bytes.AsSpan(320));
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(344),28);BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(346),30);BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(348),ushort.MaxValue);bytes[50]=(byte)n;
                File.WriteAllBytes(Path.Combine(provider,"DIR_99999999_OFF_99999999_LBA_99999999_FLAGS_04_"+name),bytes);
                entries.Add(new("[Associated ISO records]/"+name,(uint)(20+n),350,null,null,RequiresSource:true,IsoOriginalPath:"/"+name,IsoFileFlags:4));
            }
            var inspection = new SkeletonInspectionResult("unused","",SkeletonImageKind.Cooked2048,2048,0,40,entries,"",0,0,SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection,root,true);
            Assert.Equal(2,matches.Count);Assert.All(matches.Values,m=>Assert.Contains("no source geometry",m.MatchMethod));
        }
        finally { Directory.Delete(root,true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EqualSizeForkPoolIsAcceptedOnlyWhenAllCandidateBytesAgree(bool different)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            for (int n = 0; n < 2; n++)
            {
                var bytes = new byte[350]; Write(bytes,0,256);Write(bytes,4,320);Write(bytes,8,64);Write(bytes,12,30);
                bytes.AsSpan(0,16).CopyTo(bytes.AsSpan(320));BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(344),28);BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(346),30);BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(348),ushort.MaxValue);
                bytes[50] = different ? (byte)n : (byte)0; File.WriteAllBytes(Path.Combine(root,$"opaque-{n}"),bytes);
            }
            var entries = new[] { "A", "B" }.Select((name,n)=>new SkeletonContentEntry("[Associated ISO records]/"+name,(uint)(20+n),350,null,null,RequiresSource:true,IsoFileFlags:4)).ToArray();
            var inspection = new SkeletonInspectionResult("unused","",SkeletonImageKind.Cooked2048,2048,0,40,entries,"",0,0,SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection,root,true);
            Assert.Equal(different ? 0 : 2,matches.Count);
        }
        finally { Directory.Delete(root,true); }
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    public void RenamedForkRequiresCompleteBoundsAndValidMapHeader(bool badCopy, bool truncated, bool zeroMapHeader, bool valid)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var bytes = new byte[350]; Write(bytes, 0, 256); Write(bytes, 4, 320); Write(bytes, 8, 64); Write(bytes, 12, 30);
            bytes.AsSpan(0, 16).CopyTo(bytes.AsSpan(320));
            if (zeroMapHeader) Array.Clear(bytes, 320, 16);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(344), 28); BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(346), 30);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(348), ushort.MaxValue);
            if (badCopy) bytes[320] ^= 1; File.WriteAllBytes(path, truncated ? bytes[..349] : bytes);
            Assert.Equal(valid, SkeletonResurrectionService.IsClassicResourceFork(path));
        }
        finally { File.Delete(path); }
    }
    private static void Write(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), value);
}
