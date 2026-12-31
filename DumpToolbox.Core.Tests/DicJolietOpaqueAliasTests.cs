using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietOpaqueAliasTests
{
    [Theory]
    [InlineData("XCD322.1",true)]
    [InlineData("XCD322.1 (13",true)]
    [InlineData("XCD322.1BAD",false)]
    [InlineData("OTHERXCD322.1",false)]
    [InlineData("XCD322.1 (unknown",false)]
    public void VersionStampCanHaveAParenthesizedDateAtTheFieldBoundary(string stamp,bool expected)
    {
        var p=new byte[2048];p[0]=1;p[6]=1;"CD001"u8.CopyTo(p.AsSpan(1));
        Encoding.ASCII.GetBytes(stamp).CopyTo(p,1395-stamp.Length);
        Assert.Equal(expected,DicJolietPairedLayoutRecoveryService.HasMarker(p));
    }

    [Theory]
    [InlineData(false, "1024\u0081~~1", true)]
    [InlineData(true, "1024×768", true)]
    [InlineData(true, "日本語", true)]
    [InlineData(false, "BAD/NAME", false)]
    [InlineData(false, "BAD\u0001NAME", false)]
    [InlineData(true, "BAD\u0081NAME", false)]
    public void ExtendedPolicyPreservesOpaqueBytesAndUnicodeWithoutAcceptingPathControls(bool unicode,string name,bool valid)
    {
        byte[] bytes=(unicode?Encoding.BigEndianUnicode:Encoding.Latin1).GetBytes(name);
        var table=new byte[10+8+bytes.Length+(bytes.Length&1)];table[0]=1;table[2]=28;table[6]=1;table[10]=(byte)bytes.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(12),31);table[16]=1;bytes.CopyTo(table,18);
        var method=typeof(DicLogImportService).Assembly.GetType("DumpToolbox.Core.DicJolietNativeNamespace")!.GetMethod("ParseTable",BindingFlags.Static|BindingFlags.NonPublic)!;
        Assert.Null(method.Invoke(null,[table,false,unicode,false,false]));
        var parsed=method.Invoke(null,[table,false,unicode,false,true]);Assert.Equal(valid,parsed is not null);
        if(parsed is System.Collections.IEnumerable list)
        {
            var node=list.Cast<object>().Last();Assert.Equal(name,node.GetType().GetProperty("Name")!.GetValue(node));
        }
    }
}
