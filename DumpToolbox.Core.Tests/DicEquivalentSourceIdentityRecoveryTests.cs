using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicEquivalentSourceIdentityRecoveryTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(1, "MD5")]
    [InlineData(2, "SHA-1")]
    [InlineData(1, "too many")]
    [InlineData(1, "two plans")]
    [InlineData(2, "two plans")]
    public async Task SmallForwardFamilyCombinesWithIndependentSharedFileVersionRecovery(int mode,string? fault)
    {
        using var f=await Fixture.Create(mode,"rec orA1.dat","rec orB1.dat");
        int size=mode==0?2048:2352,user=mode==0?0:mode==1?16:24;
        foreach(var bytes in new[]{f.Before,f.Target})
        {
            "RECORB1.DAT;1"u8.CopyTo(bytes.AsSpan(29*size+user+68+33));
            if(mode!=0)SkeletonResurrectionService.RebuildForm1ProtectionFields(bytes.AsSpan(29*size,size));
        }
        // A logged formatter normally omits versions, but this independently
        // retained target uses ;1. Names alone under that profile cannot match.
        int record=21*size+user+68,identifier=f.Target[record+32],length=f.Target[record];
        Assert.EndsWith(";1",Encoding.BigEndianUnicode.GetString(f.Target,record+33,identifier));
        foreach(var bytes in new[]{f.Before,f.Target})foreach(int descriptor in new[]{16,17})
        {
            int at=descriptor*size+user+574;Array.Clear(bytes,at,128);
            (descriptor==16?Encoding.ASCII:Encoding.BigEndianUnicode).GetBytes("GEAR").CopyTo(bytes,at);
            if(mode!=0)SkeletonResurrectionService.RebuildForm1ProtectionFields(bytes.AsSpan(descriptor*size,size));
        }
        File.AppendAllText(f.Inspection.HashPath,"Data Preparer Identifier: GEAR\n");
        var original=f.Matches.Single().Value;var entry=original.Entry with{Path="/RECORB1.DAT"};f.Matches.Clear();f.Matches[entry.Path]=original with{Entry=entry};
        if(fault=="too many")foreach(string name in new[]{"re corB1.dat","r ecorB1.dat","recor B1.dat"})File.WriteAllBytes(Path.Combine(f.Sources,name),[1,2,3,4]);
        if(fault=="two plans")File.WriteAllBytes(Path.Combine(f.Sources,"re corB1.dat"),[1,2,3,4]);
        var inspection=f.Inspection with{Entries=[entry],ExpectedImageCrc32=Crc32.Compute(f.Target).ToString("x8"),
            ExpectedImageMd5=Convert.ToHexString(System.Security.Cryptography.MD5.HashData(f.Target)),ExpectedImageSha1=Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(f.Target))};
        if(fault=="MD5")inspection=inspection with{ExpectedImageMd5=new string('0',32)};
        if(fault=="SHA-1")inspection=inspection with{ExpectedImageSha1=new string('0',40)};
        Assert.Equal(fault=="too many"?4:fault=="two plans"?2:1,DicEquivalentSourceIdentityRecoveryService.BuildForwardProjectionPlans(inspection,f.Matches,f.Sources,default).Count);
        File.WriteAllBytes(f.Image,f.Before);
        var result=await new DicEquivalentSourceIdentityRecoveryService().TryRecoverAsync(inspection,f.Matches,f.Sources);
        Assert.Equal(fault is null or "two plans",result is not null);
        if(result is not null){Assert.Equal(f.Target,File.ReadAllBytes(result.VerifiedImagePath));Assert.Equal("rec orB1.dat",result.Matches[entry.Path].SourceRelativePath);}
        Assert.Equal(f.Before,File.ReadAllBytes(f.Image));Assert.Null(f.Matches[entry.Path].SourceRelativePath);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(2, "CRC32")]
    [InlineData(2, "MD5")]
    [InlineData(2, "SHA-1")]
    public async Task ForwardProjectionRecoversElidedSpacesOnlyAfterFullImageVerification(int mode, string? wrongHash)
    {
        using var f = await Fixture.Create(mode, "rec orA1.dat", "rec orB1.dat");
        int size = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
        foreach (var image in new[] { f.Before, f.Target })
        {
            "RECORB1.DAT;1"u8.CopyTo(image.AsSpan(29 * size + user + 68 + 33));
            if (mode != 0) SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(29 * size, size));
        }
        var original = f.Matches.Single().Value;
        var entry = original.Entry with { Path = "/RECORB1.DAT" };
        f.Matches.Clear(); f.Matches[entry.Path] = original with { Entry = entry };
        var i = f.Inspection with { Entries = [entry], ExpectedImageCrc32 = Crc32.Compute(f.Target).ToString("x8"),
            ExpectedImageMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(f.Target)),
            ExpectedImageSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(f.Target)) };
        if (wrongHash == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (wrongHash == "MD5") i = i with { ExpectedImageMd5 = new string('0',32) };
        if (wrongHash == "SHA-1") i = i with { ExpectedImageSha1 = new string('0',40) };
        File.WriteAllBytes(f.Image,f.Before);
        Assert.Empty(DicEquivalentSourceIdentityRecoveryService.BuildPlans(i,f.Matches,f.Sources,default));
        Assert.Single(DicEquivalentSourceIdentityRecoveryService.BuildForwardProjectionPlans(i,f.Matches,f.Sources,default));
        var result = await new DicEquivalentSourceIdentityRecoveryService().TryRecoverAsync(i,f.Matches,f.Sources);
        Assert.Equal(wrongHash is null,result is not null);
        if (result is not null)
        {
            Assert.Equal(f.Target,File.ReadAllBytes(result.VerifiedImagePath));
            Assert.Equal("rec orB1.dat",result.Matches[entry.Path].SourceRelativePath);
            Assert.Equal("DIC whole-image hash-verified ambiguous source",result.Matches[entry.Path].MatchMethod);
        }
        Assert.Equal(f.Before,File.ReadAllBytes(f.Image));Assert.Null(f.Matches[entry.Path].SourceRelativePath);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(2, "CRC32")]
    [InlineData(2, "MD5")]
    [InlineData(2, "SHA-1")]
    [InlineData(2, "no strong hash")]
    [InlineData(2, "changed source")]
    [InlineData(2, "wrong size")]
    [InlineData(2, "capture")]
    [InlineData(2, "image source")]
    [InlineData(2, "fixed owner")]
    [InlineData(2, "other source")]
    public async Task RetainedOrdinaryPathIsOnlyTrustedAfterEveryImageHashMatches(int mode, string? obstacle)
    {
        using var f = await Fixture.Create(mode);
        int size = mode == 0 ? 2048 : 2352, user = mode == 0 ? 0 : mode == 1 ? 16 : 24;
        // The native alias supplies no reversible relation to either source name.
        foreach (var image in new[] { f.Before, f.Target })
        {
            "UNKNOWN.DAT;1"u8.CopyTo(image.AsSpan(29 * size + user + 68 + 33));
            if (mode != 0) SkeletonResurrectionService.RebuildForm1ProtectionFields(image.AsSpan(29 * size, size));
        }
        var old = f.Matches.Single().Value;
        var entry = old.Entry with { Path = "/UNKNOWN.DAT" };
        f.Matches.Clear();
        f.Matches[entry.Path] = old with { Entry = entry, SourcePath = Path.Combine(f.Sources, "record beta.dat") };
        var i = f.Inspection with { Entries = [entry], ExpectedImageCrc32 = Crc32.Compute(f.Target).ToString("x8"),
            ExpectedImageMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(f.Target)),
            ExpectedImageSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(f.Target)) };
        if (obstacle == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (obstacle == "MD5") i = i with { ExpectedImageMd5 = new string('0',32) };
        if (obstacle == "SHA-1") i = i with { ExpectedImageSha1 = new string('0',40) };
        if (obstacle == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "changed source") File.WriteAllBytes(Path.Combine(f.Sources,"record beta.dat"),[9,9,9,9]);
        if (obstacle == "capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long,byte[]> { [21] = f.Before.AsSpan(21 * size,size).ToArray() } };
        if (obstacle == "image source") f.Matches[entry.Path] = f.Matches[entry.Path] with { SourceImageLba = 0 };
        if (obstacle == "fixed owner")
        {
            var owner = entry with { Path = "/OWNER.DAT", ExtentLba = 42 };
            f.Matches[owner.Path] = f.Matches[entry.Path] with { Entry = owner, MatchMethod = "exact", SourceRelativePath = "record beta.dat" };
        }
        if (obstacle == "other source") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        File.WriteAllBytes(f.Image, obstacle == "wrong size" ? f.Before.Concat(new byte[size]).ToArray() : f.Before);
        byte[] before = File.ReadAllBytes(f.Image);
        Assert.Empty(DicEquivalentSourceIdentityRecoveryService.BuildPlans(i,f.Matches,f.Sources,default));
        var result = await new DicEquivalentSourceIdentityRecoveryService().TryRecoverAsync(i,f.Matches,f.Sources);
        Assert.Equal(obstacle is null,result is not null);
        if (result is not null)
        {
            Assert.Equal(f.Target,File.ReadAllBytes(result.VerifiedImagePath));
            Assert.Equal("DIC whole-image hash-verified ambiguous source",result.Matches[entry.Path].MatchMethod);
        }
        Assert.Equal(before,File.ReadAllBytes(f.Image));
        Assert.Null(f.Matches[entry.Path].SourceRelativePath);
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void OneRetainedPlanDoesNotEnumerateEquivalentAssignments(int count, bool accepted)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var matches=new Dictionary<string,SkeletonSourceMatch>();
            for(int n=0;n<count;n++)
            {
                string path=Path.Combine(root,$"provided name {n:00}.dat");File.WriteAllBytes(path,[1]);
                var entry=new SkeletonContentEntry($"/NATIVE{n:00}.DAT",(uint)(100+n),1,null,null,RequiresSource:true);
                matches[entry.Path]=new(entry,path,"",false,SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
            }
            var i=new SkeletonInspectionResult("unused","",SkeletonImageKind.Cooked2048,2048,0,200,
                matches.Values.Select(m=>m.Entry).ToArray(),"",0,0,SkeletonSourceKind.DiscImageCreator);
            var plan=DicEquivalentSourceIdentityRecoveryService.BuildRetainedPathPlan(i,matches,root,default);
            Assert.Equal(accepted,plan is not null);
            if(plan is not null)Assert.All(plan.Values,m=>Assert.NotNull(m.SourceRelativePath));
            Assert.All(matches.Values,m=>Assert.Null(m.SourceRelativePath));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("/LONGDI~1/RECOR~12.DAT", "LongDirectory/record alpha.dat", true)]
    [InlineData("/LONGDI~1/RECOR~12.DAT", "OtherDirectory/record alpha.dat", false)]
    [InlineData("/LONGDI~1/RECOR~12.DAT", "LongDirectory/record alpha.bin", false)]
    [InlineData("/LONGDI~1/RECOR~12.DAT", "LongDirectory/extra/record alpha.dat", false)]
    [InlineData("/LONGDI~A/RECOR~12.DAT", "LongDirectory/record alpha.dat", false)]
    [InlineData("/LITERAL/FILE.DAT", "literal/file.dat", true)]
    public void CompleteAncestryConstrainsCandidateIdentities(string native, string visible, bool expected)
        => Assert.Equal(expected, DicEquivalentSourceIdentityRecoveryService.AliasAncestryMatches(native, visible));

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(0, "CRC32")]
    [InlineData(1, "MD5")]
    [InlineData(2, "SHA-1")]
    [InlineData(1, "no strong hash")]
    [InlineData(2, "length")]
    [InlineData(1, "changed source")]
    [InlineData(2, "capture")]
    public async Task VerifiedIdentityDoesNotChangeOriginalOrAcceptWrongHashes(int mode, string? obstacle)
    {
        using var f = await Fixture.Create(mode);
        var i = f.Inspection;
        if (obstacle == "CRC32") i = i with { ExpectedImageCrc32 = "00000000" };
        if (obstacle == "MD5") i = i with { ExpectedImageMd5 = new string('0', 32) };
        if (obstacle == "SHA-1") i = i with { ExpectedImageSha1 = new string('0', 40) };
        if (obstacle == "no strong hash") i = i with { ExpectedImageMd5 = null, ExpectedImageSha1 = null };
        if (obstacle == "length") i = i with { SectorCount = 65 };
        if (obstacle == "changed source") File.WriteAllBytes(Path.Combine(f.Sources, "record beta.dat"), [5, 5, 5, 5]);
        if (obstacle == "capture") i = i with { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [21] = f.Before.AsSpan(21 * 2352, 2352).ToArray() } };
        var result = await new DicEquivalentSourceIdentityRecoveryService().TryRecoverAsync(i, f.Matches, f.Sources);
        Assert.Equal(obstacle is null, result is not null);
        Assert.Equal(f.Before, File.ReadAllBytes(f.Image));
        Assert.Null(f.Matches["/RECOR~1.DAT"].SourceRelativePath);
        if (result is not null)
        {
            Assert.Equal(f.Target, File.ReadAllBytes(result.VerifiedImagePath));
            Assert.Equal("record beta.dat", result.Matches["/RECOR~1.DAT"].SourceRelativePath);
            Assert.Equal("DIC whole-image hash-verified ambiguous source", result.Matches["/RECOR~1.DAT"].MatchMethod);
            File.Delete(result.VerifiedImagePath);
        }
        Assert.Empty(Directory.GetFiles(f.Root, ".dic-equivalent-*"));
    }

    [Theory]
    [InlineData("fixed owner")]
    [InlineData("different bytes")]
    [InlineData("too many")]
    [InlineData("missing payload")]
    [InlineData("other source")]
    [InlineData("image source")]
    public async Task PlansPreserveOwnersBoundsAndOrdinaryPayloadEvidence(string obstacle)
    {
        using var f = await Fixture.Create(0);
        var i = f.Inspection; var m = f.Matches;
        if (obstacle == "fixed owner")
        {
            foreach (var name in new[] { "record alpha.dat", "record beta.dat" })
            { var e = new SkeletonContentEntry("/" + name, 42, 4, null, null); m[e.Path] = new(e, Path.Combine(f.Sources, name), "", false, "ordinary file", name); }
        }
        if (obstacle == "different bytes") File.WriteAllBytes(Path.Combine(f.Sources, "record beta.dat"), [9, 9, 9, 9]);
        if (obstacle == "too many") for (int n = 0; n < 8; n++) File.WriteAllBytes(Path.Combine(f.Sources, "record other" + n + ".dat"), [1, 2, 3, 4]);
        if (obstacle == "missing payload") i = i with { Entries = i.Entries.Append(new SkeletonContentEntry("/ABSENT", 44, 2, null, null, RequiresSource: true)).ToArray() };
        if (obstacle == "other source") i = i with { SourceKind = SkeletonSourceKind.Redumper };
        if (obstacle == "image source") m["/RECOR~1.DAT"] = m["/RECOR~1.DAT"] with { SourceImageLba = 4 };
        var plans = DicEquivalentSourceIdentityRecoveryService.BuildPlans(i, m, f.Sources, default);
        if (obstacle == "different bytes") Assert.Single(plans); else Assert.Empty(plans);
    }

    [Theory]
    [InlineData(5, 32)]
    [InlineData(6, 0)]
    public void CompletePlanBudgetDeclinesBeforeMaterializingImages(int groups, int expected)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-equivalent-budget-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int n = 0; n < groups; n++)
            {
                string a = Path.Combine(root, $"fam{n:00} alpha.dat"), b = Path.Combine(root, $"fam{n:00} beta.dat"); File.WriteAllBytes(a, [1]); File.WriteAllBytes(b, [1]);
                var entry = new SkeletonContentEntry($"/FAM{n:00}~1.DAT", (uint)(40 + n), 1, null, null, RequiresSource: true);
                matches[entry.Path] = new(entry, a, "", false, SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
            }
            var i = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 64, matches.Values.Select(m => m.Entry).ToArray(), "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            Assert.Equal(expected, DicEquivalentSourceIdentityRecoveryService.BuildPlans(i, matches, root, default).Count);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => DicEquivalentSourceIdentityRecoveryService.BuildPlans(i, matches, root, cancelled.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SharedCandidatesCannotClaimOneFileTwice()
    {
        using var f = await Fixture.Create(0);
        var first = f.Matches["/RECOR~1.DAT"];
        var second = first.Entry with { Path = "/RECOR~2.DAT", ExtentLba = 41 };
        f.Matches[second.Path] = first with { Entry = second };
        var i = f.Inspection with { Entries = [first.Entry, second] };
        var plans = DicEquivalentSourceIdentityRecoveryService.BuildPlans(i, f.Matches, f.Sources, default);
        Assert.Equal(2, plans.Count);
        Assert.All(plans, p => Assert.Equal(2, p.Values.Select(m => m.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dic-equivalent-test-" + Guid.NewGuid().ToString("N"));
        public string Sources => Path.Combine(Root, "files");
        public string Image => Path.Combine(Root, "input.bin");
        public byte[] Before { get; private set; } = [];
        public byte[] Target { get; private set; } = [];
        public SkeletonInspectionResult Inspection { get; private set; } = null!;
        public Dictionary<string, SkeletonSourceMatch> Matches { get; private set; } = [];
        public static async Task<Fixture> Create(int mode, string alphaName = "record alpha.dat", string betaName = "record beta.dat")
        {
            var f = new Fixture(); Directory.CreateDirectory(f.Sources);
            foreach (string name in new[] { alphaName, betaName })
            { string path = Path.Combine(f.Sources, name); File.WriteAllBytes(path, [1, 2, 3, 4]); File.SetLastWriteTimeUtc(path, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)); }
            File.WriteAllBytes(f.Image, ImageBytes(mode)); f.Before = File.ReadAllBytes(f.Image);
            var entry = new SkeletonContentEntry("/RECOR~1.DAT", 40, 4, null, null, RequiresSource: true);
            string log = Path.Combine(f.Root, "disc_volDesc.txt"); File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\n");
            f.Inspection = new(f.Image, log, mode == 0 ? SkeletonImageKind.Cooked2048 : SkeletonImageKind.Raw2352,
                mode == 0 ? 2048 : 2352, 0, 64, [entry], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            f.Matches[entry.Path] = new(entry, Path.Combine(f.Sources, alphaName), "", false, SkeletonResurrectionService.EquivalentDicPayloadMatchMethod);
            var chosen = new Dictionary<string, SkeletonSourceMatch>(f.Matches)
            { [entry.Path] = f.Matches[entry.Path] with { SourcePath = Path.Combine(f.Sources, betaName), SourceRelativePath = betaName, MatchMethod = "Generic hash-trial naming candidate: fixture" } };
            string skeleton = Path.Combine(f.Root, "target-skeleton.bin"), target = Path.Combine(f.Root, "target.bin"); File.Copy(f.Image, skeleton);
            var ti = f.Inspection with { SkeletonPath = skeleton };
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(ti, chosen, f.Sources, true);
            Assert.True(update.Updated);
            await new SkeletonResurrectionService().ResurrectAsync(ti, chosen, target, false);
            f.Target = File.ReadAllBytes(target); var hashes = await new HashCalculationService().CalculateAsync(target, new());
            f.Inspection = f.Inspection with { ExpectedImageCrc32 = hashes.Hashes["CRC32"], ExpectedImageMd5 = hashes.Hashes["MD5"], ExpectedImageSha1 = hashes.Hashes["SHA-1"] };
            return f;
        }
        private static byte[] ImageBytes(int mode)
        {
            var payloads = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            foreach (int lba in new[] { 16, 17 })
            {
                var d = payloads[lba]; d[0] = (byte)(lba == 16 ? 1 : 2); "CD001"u8.CopyTo(d.AsSpan(1)); d[6] = 1;
                Both(d.AsSpan(80), 64); Both(d.AsSpan(132), 10); d[129] = d[130] = 8; d[120] = d[123] = d[124] = d[127] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), (uint)(lba == 16 ? 24 : 19)); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), (uint)(lba == 16 ? 25 : 20));
                Record(d.AsSpan(156), (uint)(lba == 16 ? 29 : 21), 2048, 2, [0]);
            }
            "%/E"u8.CopyTo(payloads[17].AsSpan(88)); payloads[18][0] = 255; "CD001"u8.CopyTo(payloads[18].AsSpan(1)); payloads[18][6] = 1;
            foreach (int lba in new[] { 19, 20, 24, 25 }) { var d = payloads[lba]; d[0] = 1; if (lba is 19 or 24) { BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(2), (uint)(lba == 19 ? 21 : 29)); d[6] = 1; } else { BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(2), (uint)(lba == 20 ? 21 : 29)); d[7] = 1; } }
            Record(payloads[29], 29, 2048, 2, [0]); Record(payloads[29].AsSpan(34), 29, 2048, 2, [1]); Record(payloads[29].AsSpan(68), 40, 4, 0, Encoding.ASCII.GetBytes("RECOR~1.DAT;1"));
            Record(payloads[21], 21, 2048, 2, [0]); Record(payloads[21].AsSpan(34), 21, 2048, 2, [1]);
            if (mode == 0) return payloads.SelectMany(p => p).ToArray();
            var raw = new byte[64 * 2352]; for (int lba = 0; lba < 64; lba++) Iso2BinService.BuildRawSectorFromCooked(payloads[lba], raw.AsSpan(lba * 2352, 2352), lba, mode == 1 ? CdSectorMode.Mode1 : CdSectorMode.Mode2Form1); return raw;
        }
        private static void Both(Span<byte> b, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(b, value); BinaryPrimitives.WriteUInt32BigEndian(b[4..], value); }
        private static void Record(Span<byte> b, uint lba, uint bytes, byte flags, byte[] id)
        { b[0] = (byte)(33 + id.Length + (id.Length % 2 == 0 ? 1 : 0)); Both(b[2..], lba); Both(b[10..], bytes); b[18] = 100; b[19] = b[20] = b[28] = b[31] = 1; b[25] = flags; b[32] = (byte)id.Length; id.CopyTo(b[33..]); }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
