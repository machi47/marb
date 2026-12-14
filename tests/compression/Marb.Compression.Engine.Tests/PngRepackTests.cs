using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Marb.Workers.Media;
using Xunit;

namespace Marb.Compression.Engine.Tests;

public sealed class PngRepackTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("marb-png-repack-").FullName;
    private readonly ProcessingLimits limits=new(MaxInputBytes:2*1024*1024,MaxOutputBytes:2*1024*1024);
    private CancellationToken Ct=>TestContext.Current.CancellationToken;
    internal const int Width=127,Height=95;
    internal static byte[] Rows()
    {
        var data=new byte[(Width*4+1)*Height];
        for(int y=0;y<Height;y++)for(int x=0;x<Width;x++)
        {
            int i=y*(Width*4+1)+1+x*4;
            data[i]=73;data[i+1]=50;data[i+2]=114;data[i+3]=(byte)(y%17);
        }
        return data;
    }
    internal static byte[] Fixture(bool animated=false,bool unsafeChunk=false,bool invalidFilter=false)
    {
        byte[] rows=Rows();
        if(invalidFilter) rows[0]=5;
        using var file=new MemoryStream();
        file.Write(new byte[]{137,80,78,71,13,10,26,10});
        var header=new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header,Width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4),Height);
        header[8]=8;header[9]=6;
        Chunk(file,"IHDR",header);
        Chunk(file,"gAMA",[0,0,177,143]);
        Chunk(file,"tEXt",Encoding.ASCII.GetBytes("Comment\0Marb synthetic fixture"));
        Chunk(file,"vpAg",[1,2,3,4]); // unknown safe ancillary; copied exactly
        if(unsafeChunk)Chunk(file,"vpAG",[1]);
        if(animated)Chunk(file,"acTL",[0,0,0,1,0,0,0,0]);
        using var idat=new MemoryStream();
        using(var z=new ZLibStream(idat,CompressionLevel.NoCompression,true))z.Write(rows);
        var encoded=idat.ToArray();int midpoint=encoded.Length/2;
        Chunk(file,"IDAT",encoded[..midpoint]);Chunk(file,"IDAT",encoded[midpoint..]);
        Chunk(file,"tEXt",Encoding.ASCII.GetBytes("Description\0Post IDAT text"));
        Chunk(file,"IEND",[]);
        return file.ToArray();
    }
    private static void Chunk(Stream output,string type,byte[] data)
    {
        var name=Encoding.ASCII.GetBytes(type);
        byte[] header=new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header,(uint)data.Length);name.CopyTo(header,4);
        output.Write(header);output.Write(data);
        uint crc=0xffffffff;
        foreach(byte b in name.Concat(data))
        {
            crc^=b;
            for(int i=0;i<8;i++)crc=(crc&1)!=0?0xedb88320U^(crc>>1):crc>>1;
        }
        byte[] tail=new byte[4];BinaryPrimitives.WriteUInt32BigEndian(tail,crc^0xffffffff);output.Write(tail);
    }
    private static byte[][] Metadata(byte[] png)
    {
        var chunks=new List<byte[]>();
        for(int i=8;i<png.Length;)
        {
            int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(i,4)));
            if(!png.AsSpan(i+4,4).SequenceEqual("IDAT"u8))chunks.Add(png.AsSpan(i,n+12).ToArray());
            i+=n+12;
        }
        return chunks.ToArray();
    }
    private async Task<string> WriteAsync(byte[] bytes)
    {
        string path=Path.Combine(root,Guid.NewGuid().ToString("N")+".png");
        await File.WriteAllBytesAsync(path,bytes,Ct);return path;
    }

    [Fact]
    public async Task RepackRetainsEveryNonIdatByteAndAllFilteredRows()
    {
        byte[] fixture=Fixture();string input=await WriteAsync(fixture),output=Path.Combine(root,"out.png");
        var result=await PngLosslessRepacker.RepackAsync(input,output,fixture.Length,limits,Ct);
        var actual=await File.ReadAllBytesAsync(output,Ct);
        Assert.Equal(Width,result.Width);Assert.Equal(Height,result.Height);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Rows())),result.FilteredScanlineSha256);
        Assert.True(actual.Length<fixture.Length/4);
        var before=Metadata(fixture);var after=Metadata(actual);
        Assert.Equal(before.Length,after.Length);
        for(int i=0;i<before.Length;i++)Assert.Equal(before[i],after[i]);
        Assert.Equal(fixture,await File.ReadAllBytesAsync(input,Ct));
    }

    [Fact]
    public async Task CapAndAlreadyOptimizedRejectionNeverLeaveOutput()
    {
        var input=await WriteAsync(Fixture());string tooSmall=Path.Combine(root,"small.png");
        var capped=await Assert.ThrowsAsync<CompressionFailure>(()=>
            PngLosslessRepacker.RepackAsync(input,tooSmall,32,limits,Ct));
        Assert.Equal("byte_limit_exceeded",capped.Code);Assert.False(File.Exists(tooSmall));
        string optimized=Path.Combine(root,"optimized.png"),duplicate=Path.Combine(root,"duplicate.png");
        await PngLosslessRepacker.RepackAsync(input,optimized,limits.MaxOutputBytes,limits,Ct);
        var noSavings=await Assert.ThrowsAsync<CompressionFailure>(()=>
            PngLosslessRepacker.RepackAsync(optimized,duplicate,limits.MaxOutputBytes,limits,Ct));
        Assert.Equal("no_savings",noSavings.Code);Assert.False(File.Exists(duplicate));
    }

    [Fact]
    public async Task MalformedOrUnsupportedPngIsRejectedBeforePublication()
    {
        byte[] crc=Fixture();crc[^1]^=1;
        foreach(var (data,code) in new[]{
            (Fixture(animated:true),"image_metadata_profile_unsupported"),
            (Fixture(unsafeChunk:true),"image_metadata_profile_unsupported"),
            (Fixture(invalidFilter:true),"invalid_png"),
            (crc,"invalid_png"),(Fixture().Concat(new byte[]{0}).ToArray(),"invalid_png")})
        {
            string input=await WriteAsync(data),output=Path.Combine(root,"rejected.png");
            var error=await Assert.ThrowsAsync<CompressionFailure>(()=>
                PngLosslessRepacker.RepackAsync(input,output,limits.MaxOutputBytes,limits,Ct));
            Assert.Equal(code,error.Code);Assert.False(File.Exists(output));
        }
    }
    public void Dispose()=>Directory.Delete(root,true);
}
