using System.Buffers.Binary;

namespace DumpToolbox.Core;

/// <summary>Hash-verified empty ISO initializer residue selected by native APLIX evidence.</summary>
public sealed class DicAplixEmptyInitializerRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default)
        => new DicJolietLowercaseNativeLayoutRecoveryService().TryRecoverLayoutAsync(inspection,imagePath,
            matches,sourceDirectory,current,baseline,false,progress,cancellationToken,aplixInitializer:true);

    internal static IReadOnlyList<ImageBytePatch>? BuildPatches(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<long,(byte[] Data,bool[] Known)> known,CancellationToken token)
    {
        JolietNamingRuleService.ResolveForInspection(inspection,out var identity,out _);
        if(!DicLogImportService.HasAplixCdWriterOrdinalOrderingEvidence(identity))return null;
        using var input=File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[] Read(long lba){var frame=new byte[2352];input.Position=lba*2352;input.ReadExactly(frame);return frame;}
        byte[]? primary=null;var descriptors=new List<byte[]>();int terminator=-1;
        for(int lba=16;lba<Math.Min(64,inspection.SectorCount);lba++)
        {
            token.ThrowIfCancellationRequested();var frame=Read(lba);int user=DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
            if(user<0||!frame.AsSpan(user+1,5).SequenceEqual("CD001"u8))return null;
            var data=frame.AsSpan(user,2048).ToArray();if(data[0]==255){terminator=lba;break;}
            if(data[0] is 1 or 2)descriptors.Add(data);
            if(data[0]==1)
            {
                if(primary is not null||!known.TryGetValue(lba,out var capture)||
                    Enumerable.Range(156,34).Any(n=>!capture.Known[n]||capture.Data[n]!=data[n]))return null;
                primary=data;
            }
        }
        if(primary is null||terminator<16||terminator+3>=inspection.SectorCount)return null;
        uint root=(uint)(terminator+3);
        foreach(var descriptor in descriptors)
        {
            if(BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(158))<=root)return null;
            foreach(int at in new[]{140,144,148,152})
            {
                uint table=at<148?BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(at)):BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(at));
                if(table!=0&&table<=root)return null;
            }
        }
        var payloads=Enumerable.Range(0,3).Select(_=>new byte[2048]).ToArray();
        payloads[0][0]=payloads[1][0]=1;
        BinaryPrimitives.WriteUInt32LittleEndian(payloads[0].AsSpan(2),root);BinaryPrimitives.WriteUInt16LittleEndian(payloads[0].AsSpan(6),1);
        BinaryPrimitives.WriteUInt32BigEndian(payloads[1].AsSpan(2),root);BinaryPrimitives.WriteUInt16BigEndian(payloads[1].AsSpan(6),1);
        for(int n=0;n<2;n++)
        {
            int at=n*34;var data=payloads[2];data[at]=34;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at+2),root);BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at+6),root);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at+10),2048);BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at+14),2048);
            primary.AsSpan(174,7).CopyTo(data.AsSpan(at+18));data[at+25]=2;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at+28),1);BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at+30),1);
            data[at+32]=1;data[at+33]=(byte)n;
        }
        var patches=new List<ImageBytePatch>();
        for(int n=0;n<3;n++)
        {
            token.ThrowIfCancellationRequested();long lba=terminator+1+n;var original=Read(lba);
            int user=DicJolietPathTableOrderingRecoveryService.PayloadOffset(original);
            if(user<0||original.AsSpan(user,2048).IndexOfAnyExcept((byte)0)>=0)return null;
            var replacement=original.ToArray();payloads[n].CopyTo(replacement,user);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement,inspection.DicMode2Form1QFaultLbas?.Contains(lba)==true);
            patches.Add(new(lba*2352,original,replacement));
        }
        return patches;
    }
}
