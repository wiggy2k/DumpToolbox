using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class DicJolietVersionSuffixRecoveryService
{
    // Admit one native-order candidate when the entire logged primary tree and
    // the SVD's table copies form an exact packed run ending at the Joliet root.
    // Captured self records, not source ISO directory metadata, provide lengths.
    internal static bool HasPackedNamespaceGeometry(byte[] pvd, byte[] svd, byte[] loggedTable,
        long sectorCount, Func<uint, byte[]?> readLoggedSelf)
    {
        static uint Le(byte[] b,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
        static bool Both(byte[] b,int p)=>Le(b,p)==BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p+4));
        if(pvd.Length!=2048 || svd.Length!=2048 || loggedTable.Length is <10 or >65536 ||
            !Both(pvd,158) || !Both(pvd,166) || !Both(svd,158) || !Both(svd,132) ||
            Le(pvd,132)!=loggedTable.Length || Le(svd,132) is <10 or >65536) return false;
        uint root=Le(pvd,158), target=Le(svd,158);
        if(root<19 || target<=root || target>=sectorCount || target-root>256) return false;
        var spans=new List<(long Start,long End)>(); var extents=new HashSet<uint>();
        int directories=0;
        for(int p=0;p<loggedTable.Length;)
        {
            if(p+8>loggedTable.Length)return false;
            int n=loggedTable[p], size=8+n+(n&1);
            if(n==0 || p+size>loggedTable.Length || loggedTable[p+1]!=0 ||
                (n&1)!=0&&loggedTable[p+8+n]!=0)return false;
            uint extent=Le(loggedTable,p+2);
            ushort parent=BinaryPrimitives.ReadUInt16LittleEndian(loggedTable.AsSpan(p+6));
            if(directories==0 ? n!=1 || loggedTable[p+8]!=0 || extent!=root || parent!=1
                : parent==0 || parent>directories)return false;
            if(++directories>256 || !extents.Add(extent))return false;
            byte[]? self=readLoggedSelf(extent);
            if(self is null || self.Length<34 || self[0]<34 || self[1]!=0 || self[32]!=1 || self[33]!=0 ||
                (self[25]&2)==0 || !Both(self,2) || Le(self,2)!=extent || !Both(self,10))return false;
            uint length=Le(self,10);
            if(length is <2048 or >524288 || length%2048!=0 || directories==1&&length!=Le(pvd,166))return false;
            spans.Add((extent,extent+length/2048L)); p+=size;
        }
        bool little=false,big=false;
        var copies=new HashSet<uint>(); long tableSectors=(Le(svd,132)+2047L)/2048;
        foreach(var (field,isBig) in new[]{(140,false),(144,false),(148,true),(152,true)})
        {
            uint start=isBig?BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(field)):Le(svd,field);
            if(start==0)continue;
            if(!copies.Add(start))return false;
            spans.Add((start,start+tableSectors)); little|=!isBig;big|=isBig;
        }
        if(!little || !big)return false;
        long end=root;
        foreach(var span in spans.OrderBy(s=>s.Start))
        {
            if(span.Start!=end || span.End>target)return false;
            end=span.End;
        }
        return end==target;
    }
}
