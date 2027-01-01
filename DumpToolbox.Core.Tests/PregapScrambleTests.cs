using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class PregapScrambleTests : IDisposable
{
    private const int Sector = 2352;
    private readonly string directory = Directory.CreateTempSubdirectory("pregap-").FullName;
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData(0, 2, true, true)]
    [InlineData(76, 5, false, true)]
    [InlineData(-32, 3, true, false)]
    public async Task RestoresScrambledZeroBodyAndFollowingSyncFromNextTrack(
        int shift, int pregap, bool md5, bool sha1)
    {
        var (source, target, results, expected) = CreateTracks(shift);
        target = target with { Md5 = md5 ? target.Md5 : null, Sha1 = sha1 ? target.Sha1 : null };
        byte[] original = File.ReadAllBytes(source);

        var repair = await new CdPregapScrambleService().TryRepairTrack2Async(
            source, target, 1, results, pregap, 3 * Sector, null);

        Assert.True(repair.Fixed);
        Assert.Equal(1, repair.ScrambledSectors);
        Assert.Equal(3 * Sector + shift, repair.Result!.Offset);
        Assert.Equal(expected, File.ReadAllBytes(repair.Result.OutputPath!));
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Theory]
    [InlineData("nonzero body")]
    [InlineData("nonzero sync")]
    [InlineData("short pregap")]
    [InlineData("no anchor")]
    [InlineData("crc only")]
    [InlineData("wrong md5")]
    [InlineData("wrong sha1")]
    [InlineData("wrong crc")]
    public async Task UnsafeOrUnverifiedCandidateLeavesFilesIntact(string reason)
    {
        var (source, target, results, _) = CreateTracks(48);
        int pregap = 3;
        byte[] original = File.ReadAllBytes(source);
        switch (reason)
        {
            case "nonzero body": original[3 * Sector + 48 + 20] = 1; break;
            case "nonzero sync": original[4 * Sector + 48 + 10] = 1; break;
            case "short pregap": pregap = 1; break;
            case "no anchor": results[2] = results[2] with { Found = false, Offset = null }; break;
            case "crc only": target = target with { Md5 = null, Sha1 = null }; break;
            case "wrong md5": target = target with { Md5 = new string('0', 32) }; break;
            case "wrong sha1": target = target with { Sha1 = new string('0', 40) }; break;
            case "wrong crc": target = target with { Crc32 = target.Crc32 ^ 1 }; break;
        }
        File.WriteAllBytes(source, original);
        string output = Path.Combine(directory, target.OutputFileName!);
        File.WriteAllText(output, "unchanged");

        var repair = await new CdPregapScrambleService().TryRepairTrack2Async(
            source, target, 1, results, pregap, 3 * Sector, null);

        Assert.False(repair.Fixed);
        Assert.Equal("unchanged", File.ReadAllText(output));
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    public static IEnumerable<object[]> Mode0Pairs()
    {
        string[] forms = ["Z", "M", "SZ", "SM"];
        foreach (string a in forms)
        foreach (string b in forms)
            yield return [a + " " + b];
    }

    [Theory]
    [MemberData(nameof(Mode0Pairs))]
    [InlineData("M")]
    [InlineData("SZ")]
    [InlineData("SM")]
    [InlineData("Z")]
    [InlineData("M - SZ SM - Z")]
    [InlineData("SM SZ M Z SZ M M Z SM Z SZ M")]
    public async Task AutomaticallyRecoversMixedMode0Sectors(string layout)
    {
        await CheckMode0(layout, null);
    }

    [Fact]
    public async Task RecoversAnEncodingChangeInALongRun()
    {
        await CheckMode0(string.Join(" ", Enumerable.Repeat("SM", 75).Concat(Enumerable.Repeat("Z", 75))), null);
    }

    [Fact]
    public async Task RepeatingLayoutCanSpanAnEntirePregap()
    {
        await CheckMode0(string.Join(" ", Enumerable.Repeat("Z SM M SZ", 38)), null);
    }

    [Fact]
    public async Task ExplicitLayoutSupportsIrregularRunsAndUnchangedSectors()
    {
        const string layout = "Z M SZ - M SM SZ Z SZ SM Z M M Z SM Z - SZ M";
        await CheckMode0(layout, layout.ToLowerInvariant());
    }

    [Theory]
    [InlineData("Z X")]
    [InlineData("Z M SM")]
    public async Task InvalidOrOverlongLayoutIsRejected(string layout)
    {
        var (source, target, results, _) = CreateTracks(0);
        await Assert.ThrowsAsync<ArgumentException>(() => new CdPregapScrambleService()
            .TryRepairTrack2Async(source, target, 1, results, 2, null, null, mode0Layout: layout));
        Assert.Single(Directory.GetFiles(directory));
    }

    private async Task CheckMode0(string layout, string? specified)
    {
        // The first two physical sectors straddle a minute boundary.
        const int first = 4349;
        const int start = 2 * Sector - 80;
        string[] forms = layout.Split(' ');
        byte[] input = new byte[(forms.Length + 1) * Sector];
        new Random(5).NextBytes(input.AsSpan(forms.Length * Sector));
        byte[] expected = (byte[])input.Clone();
        for (int i = 0; i < forms.Length; i++)
        {
            if (forms[i] == "-")
            {
                if (specified is not null) input[i * Sector + 123] = expected[i * Sector + 123] = 0x71;
                continue;
            }
            if (i % 3 == 1) PutSector(input, i, forms[i] == "SM" ? "Z" : "SM");
            PutSector(expected, i, forms[i]);
        }

        var target = new HashTarget(expected.Length, Crc32.Compute(expected), Convert.ToHexString(MD5.HashData(expected)),
            OutputFileName: "recovered.bin", Sha1: Convert.ToHexString(SHA1.HashData(expected)));
        byte[] image = new byte[start + input.Length + Sector];
        input.CopyTo(image, start);
        string path = Path.Combine(directory, "tracks.bin");
        File.WriteAllBytes(path, image);
        SearchResult[] results =
        [
            new(new HashTarget(first * Sector, 0), null, false, "absent"),
            new(target, null, false, "missing"),
            new(new HashTarget(Sector, 0), start + input.Length, true, "matched")
        ];
        var repair = await new CdPregapScrambleService().TryRepairTrack2Async(
            path, target, 1, results, forms.Length, null, null, mode0Layout: specified);
        Assert.True(repair.Fixed);
        Assert.Equal(forms.Count(f => f.StartsWith('S')), repair.ScrambledSectors);
        Assert.Equal(start, repair.Result!.Offset);
        Assert.Equal(expected, File.ReadAllBytes(repair.Result.OutputPath!));
        Assert.Equal(image, File.ReadAllBytes(path));

        static void PutSector(byte[] bytes, int i, string form)
        {
            var frame = bytes.AsSpan(i * Sector, Sector);
            frame.Slice(1, 10).Fill(0xff);
            if (form.EndsWith('M'))
            {
                int absolute = first + 150 + i;
                frame[12] = Bcd(absolute / 4500);
                frame[13] = Bcd(absolute / 75 % 60);
                frame[14] = Bcd(absolute % 75);
            }
            if (form.StartsWith('S')) CdPregapScrambleService.ScrambleSectorInPlace(frame);
        }
        static byte Bcd(int value) => (byte)(16 * (value / 10) + value % 10);
    }

    private (string Source, HashTarget Target, SearchResult[] Results, byte[] Expected) CreateTracks(int shift)
    {
        int start = 3 * Sector + shift;
        byte[] audio = new byte[8 * Sector];
        new Random(37).NextBytes(audio.AsSpan(5 * Sector));
        byte[] image = new byte[start + audio.Length + 2 * Sector];
        audio.CopyTo(image, start);
        string path = Path.Combine(directory, "disc.bin");
        File.WriteAllBytes(path, image);

        byte[] sync = Convert.FromHexString("00FFFFFFFFFFFFFFFFFFFF00");
        sync.CopyTo(audio, 0);
        CdPregapScrambleService.ScrambleSectorInPlace(audio.AsSpan(0, Sector));
        sync.CopyTo(audio, Sector);
        var target = new HashTarget(audio.Length, Crc32.Compute(audio), Convert.ToHexString(MD5.HashData(audio)),
            OutputFileName: "audio.bin", Sha1: Convert.ToHexString(SHA1.HashData(audio)));
        SearchResult[] results =
        [
            new(new HashTarget(3 * Sector, 0), 0, true, "matched"),
            new(target, null, false, "missing"),
            new(new HashTarget(2 * Sector, 0), start + audio.Length, true, "matched")
        ];
        return (path, target, results, audio);
    }
}
