using System.Buffers.Binary;
namespace DumpToolbox.Core.Tests;
public sealed class DicResourceTimestampTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ForksRequireUniqueTimestampAndValidMap(bool duplicateTime, bool invalidMap, bool privateExtraction)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); try
        {
            var time = new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero); var entries = new[] { new SkeletonContentEntry("[Associated ISO records]/A.TXT", 20, 350, null, null) { RequiresSource = true, IsoFileFlags = 4, RecordingTime = time }, new SkeletonContentEntry("[Associated ISO records]/B.TXT", 21, 350, null, null) { RequiresSource = true, IsoFileFlags = 4, RecordingTime = duplicateTime ? time : time.AddHours(2) } };
            for (int n = 0; n < 2; n++) { var bytes = new byte[350]; void W(int p, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(p), value); W(0, 256); W(4, 320); W(8, 64); W(12, 30); bytes.AsSpan(0, 16).CopyTo(bytes.AsSpan(320)); BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(344), 28); BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(346), 30); BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(348), ushort.MaxValue); bytes[50] = (byte)n; if (invalidMap) bytes[320] ^= 1; string provider = privateExtraction ? Path.Combine(root, IsoExtractionManifestService.PrivateDirectoryName, "files") : root; Directory.CreateDirectory(provider); string file = Path.Combine(provider, $"fork-{n}.dat"); File.WriteAllBytes(file, bytes); File.SetLastWriteTimeUtc(file, (duplicateTime ? time : time.AddHours(n * 2)).UtcDateTime); }
            var i = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 32, entries, "", 0, 0, SkeletonSourceKind.DiscImageCreator); var matches = await new SkeletonResurrectionService().MatchSourcesAsync(i, root, true, false, false); Assert.Equal(!duplicateTime && !invalidMap ? 2 : 0, matches.Count); if (matches.Count == 2) Assert.All(matches.Values, m => Assert.Contains("mutually unique", m.MatchMethod));
        }
        finally { Directory.Delete(root, true); }
    }
}

