using System.Buffers.Binary;
namespace DumpToolbox.Core.Tests;

public sealed class DicVersionedPackedNamespaceTests
{
    [Theory]
    [InlineData(0,true)]
    [InlineData(1,true)] // Physical allocation need not follow table numbering.
    [InlineData(2,false)] // Missing native capture.
    [InlineData(3,false)] // Gap before supplementary root.
    [InlineData(4,false)] // Overlapping table and directory.
    [InlineData(5,false)] // Native self-record length disagrees between byte orders.
    [InlineData(6,false)] // Repeated primary extent.
    [InlineData(7,false)] // Invalid path-table ancestry.
    [InlineData(8,false)] // Missing big-endian supplementary table.
    [InlineData(9,false)] // Root allocation length disagrees with PVD.
    [InlineData(10,false)] // Supplementary root outside image.
    [InlineData(11,false)] // Directory goes beyond packed allocation.
    [InlineData(12,false)] // Truncated path table.
    [InlineData(13,false)] // Invalid dot identifier.
    [InlineData(14,false)] // Duplicate table locations.
    [InlineData(15,false)] // Extended attributes shift directory data.
    public void PackedLayoutRequiresCompleteConsistentNativeGeometry(int fault,bool expected)
    {
        var pvd=new byte[2048];var svd=new byte[2048];var table=new byte[30];
        Both(pvd,158,30);Both(pvd,166,2048);Put(pvd,132,30);
        Both(svd,158,35);Both(svd,132,30);Put(svd,140,33);Big(svd,148,34);
        var self=new Dictionary<uint,byte[]>();
        for(int n=0;n<3;n++)
        {
            uint extent=(uint)(30+n);int p=n*10;table[p]=1;Put(table,p+2,extent);table[p+6]=1;table[p+8]=(byte)(n==0?0:'A'+n);
            var d=new byte[34];d[0]=34;Both(d,2,extent);Both(d,10,2048);d[25]=2;d[32]=1;self[extent]=d;
        }
        long count=100;
        switch(fault)
        {
            case 1:Put(table,12,32);Put(table,22,31);break;
            case 2:self.Remove(31);break;
            case 3:Both(svd,158,36);break;
            case 4:Put(svd,140,32);break;
            case 5:Big(self[31],14,4096);break;
            case 6:Put(table,22,31);break;
            case 7:table[26]=4;break;
            case 8:Big(svd,148,0);break;
            case 9:Both(pvd,166,4096);break;
            case 10:count=35;break;
            case 11:Both(self[32],10,4096);break;
            case 12:table=table[..^1];Put(pvd,132,29);break;
            case 13:self[31][33]=1;break;
            case 14:Big(svd,148,33);break;
            case 15:table[11]=1;break;
        }
        Assert.Equal(expected,DicJolietVersionSuffixRecoveryService.HasPackedNamespaceGeometry(pvd,svd,table,count,
            lba=>self.GetValueOrDefault(lba)));
    }

    private static void Put(byte[] b,int p,uint n)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),n);
    private static void Big(byte[] b,int p,uint n)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p),n);
    private static void Both(byte[] b,int p,uint n){Put(b,p,n);Big(b,p+4,n);}
}
