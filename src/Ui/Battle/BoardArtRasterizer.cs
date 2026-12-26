using System;
using System.Diagnostics;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Identical board art rasterization without per-pixel Godot interop.
/// Input is the existing converted RGBA8 Image; the caller supplies the
/// same logical silhouette, source crop and SpanAt as its legacy loop.
/// No texture/scene access, resampling changes or quality setting changes.
/// Unknown native RGBA8 codec semantics fail closed to the caller's loop.
/// </summary>
internal static class BoardArtRasterizer
{
    private const int Supersample=3;
    private const int OneBits=0x3f800000;
    private static PixelCodec _codec;
    private static bool _prepared;

    private sealed class PixelCodec
    {
        internal readonly float[] R=new float[256],G=new float[256],B=new float[256],A=new float[256];
        internal int Mode;
    }

    // Native Godot revisions differ in exactly how Color channels are
    // normalized and quantized. The read LUT is derived from actual native
    // GetPixel for every byte in every channel. The write codec is admitted
    // only if the installed native SetPixel matches the candidate monotone,
    // clamped quantizer at EVERY float transition and adjacent float value.
    // This covers trunc/nearest, float/double multiplication, and half ties.
    // The first-call calibration can be performed outside measured battle
    // frames using PrepareCodec() before real gameplay.
    internal static bool PrepareCodec()
    {
        if(_prepared)return _codec!=null;
        _prepared=true;
        try
        {
            using var trace=BattleFrameTrace.Measure("art.boardCodec");
            var codec=new PixelCodec();
            var raw=new byte[256*4];
            for(int i=0;i<256;i++)
                for(int c=0;c<4;c++)raw[4*i+c]=(byte)i;
            using(var map=Image.CreateFromData(256,1,false,Image.Format.Rgba8,raw))
            {
                if(map==null||map.IsEmpty())return false;
                for(int i=0;i<256;i++)
                {
                    Color c=map.GetPixel(i,0);
                    codec.R[i]=c.R;codec.G[i]=c.G;codec.B[i]=c.B;codec.A[i]=c.A;
                }
            }
            // Every candidate is monotone on [0,1]. For each possible
            // result byte compute its first IEEE float threshold. Testing the
            // threshold and adjacent predecessor is sufficient to select the
            // candidate on a monotone native quantizer. First likely match
            // costs only ~512 native calls, not the union of every mode.
            const int modes=8, width=512;
            for(int mode=0;mode<modes;mode++)
            {
                using var test=Image.CreateEmpty(width,1,false,Image.Format.Rgba8);
                if(test==null||test.IsEmpty())return false;
                var empty=test.GetData();
                if(empty.Length!=width*4)return false;
                foreach(byte b in empty)if(b!=0)return false;
                var input=new float[width];
                input[0]=0f;input[1]=1f;
                for(int value=1;value<=255;value++)
                {
                    int lo=0,hi=OneBits;
                    while(lo<hi)
                    {
                        int mid=lo+(hi-lo)/2;
                        if(Quantize(BitConverter.Int32BitsToSingle(mid),mode)>=value)hi=mid;
                        else lo=mid+1;
                    }
                    input[2*value]=BitConverter.Int32BitsToSingle(lo);
                    input[2*value+1]=BitConverter.Int32BitsToSingle(Math.Max(0,lo-1));
                }
                for(int i=0;i<width;i++)
                {
                    float f=input[i];
                    test.SetPixel(i,0,new Color(f,f,f,f));
                }
                var native=test.GetData();
                if(native.Length!=empty.Length)return false;
                bool agrees=true;
                for(int i=0;i<width&&agrees;i++)
                {
                    byte b=Quantize(input[i],mode);
                    int k=i*4;
                    agrees=native[k]==b&&native[k+1]==b&&native[k+2]==b&&native[k+3]==b;
                }
                if(!agrees)continue;
                codec.Mode=mode;
                _codec=codec;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static byte Quantize(float f,int mode)
    {
        int i=mode switch
        {
            0 => (int)(f*255f),
            1 => (int)((double)f*255.0),
            2 => (int)MathF.Floor(f*255f+.5f),
            3 => (int)Math.Floor((double)f*255.0+.5),
            4 => (int)MathF.Round(f*255f,MidpointRounding.ToEven),
            5 => (int)Math.Round((double)f*255.0,MidpointRounding.ToEven),
            6 => (int)MathF.Round(f*255f,MidpointRounding.AwayFromZero),
            _ => (int)Math.Round((double)f*255.0,MidpointRounding.AwayFromZero),
        };
        return (byte)Math.Clamp(i,0,255);
    }

    private static Color Read(byte[] data,int p,PixelCodec c)
        => new(c.R[data[p]],c.G[data[p+1]],c.B[data[p+2]],c.A[data[p+3]]);

    private readonly struct SampleX
    {
        internal readonly int A,B;
        internal readonly float F;
        internal SampleX(int a,int b,float f){A=a;B=b;F=f;}
    }

    private static (int w,int h) OutputSize(Rect2 art)
        => (Mathf.Max(1,Mathf.RoundToInt(art.Size.X))*Supersample,
            Mathf.Max(1,Mathf.RoundToInt(art.Size.Y))*Supersample);

    private static (int first,int end) RowSpan(Rect2 art,Vector2[] poly,int y,int dstW,
        Func<Vector2[],float,(float left,float right)> spanAt)
    {
        float logicalY=art.Position.Y+(y+.5f)/Supersample;
        var (left,right)=spanAt(poly,logicalY);
        if(right-left<=.5f)return (0,0);
        float ox=art.Position.X;
        int x0=Mathf.Clamp(Mathf.FloorToInt((left-ox)*Supersample),0,dstW-1);
        int x1=Mathf.Clamp(Mathf.CeilToInt((right-ox)*Supersample),0,dstW);
        return x1>x0?(x0,x1):(0,0);
    }

    /// <summary>
    /// Exact legacy sampling and output layout. Returned image is RGBA8 and
    /// does not yet have mipmaps: use the existing caller GenerateMipmaps()
    /// and single ImageTexture.CreateFromImage afterward. On failure caller
    /// should run its existing GetPixel/SetPixel loop.
    /// </summary>
    internal static bool TryRasterize(Image rgba8,Rect2 art,Rect2 src,Vector2[] poly,
        Func<Vector2[],float,(float left,float right)> spanAt,out Image output)
    {
        output=null;
        if(!PrepareCodec()||rgba8==null||rgba8.IsEmpty()||
            rgba8.GetFormat()!=Image.Format.Rgba8||spanAt==null||poly==null)return false;
        try
        {
            int w=rgba8.GetWidth(),h=rgba8.GetHeight();
            if(w<=0||h<=0||4L*w*h>int.MaxValue)return false;
            var (dstW,dstH)=OutputSize(art);
            if(dstW<=0||dstH<=0||4L*dstW*dstH>int.MaxValue)return false;
            // Base mip occupies the first width*height*4 bytes. GetData may
            // include lower mips; only base indices are read, exactly as GetPixel.
            byte[] source;
            using(BattleFrameTrace.Measure("art.boardGetData"))
                source=rgba8.GetData();
            if(source==null||source.Length<4L*w*h)return false;
            byte[] destination;
            using(BattleFrameTrace.Measure("art.boardRasterBytes"))
            {
            destination=new byte[checked(dstW*dstH*4)];
            var columns=new SampleX[dstW];
            for(int x=0;x<dstW;x++)
            {
                float u=src.Position.X+(x+.5f)/dstW*src.Size.X;
                float sx=Mathf.Clamp(u-.5f,0f,w-1f);
                int first=(int)sx,last=Mathf.Min(first+1,w-1);
                columns[x]=new SampleX(first*4,last*4,sx-first);
            }
            PixelCodec c=_codec;
            for(int y=0;y<dstH;y++)
            {
                var (first,end)=RowSpan(art,poly,y,dstW,spanAt);
                if(end<=first)continue;
                float v=src.Position.Y+(y+.5f)/dstH*src.Size.Y;
                float sy=Mathf.Clamp(v-.5f,0f,h-1f);
                int y0=(int)sy,y1=Mathf.Min(y0+1,h-1);
                float fy=sy-y0;
                int row0=y0*w*4,row1=y1*w*4,k=(y*dstW+first)*4;
                for(int x=first;x<end;x++,k+=4)
                {
                    SampleX sx=columns[x];
                    Color c00=Read(source,row0+sx.A,c),c10=Read(source,row0+sx.B,c);
                    Color c01=Read(source,row1+sx.A,c),c11=Read(source,row1+sx.B,c);
                    // Preserve the exact old Color.Lerp order, including alpha.
                    Color pixel=c00.Lerp(c10,sx.F).Lerp(c01.Lerp(c11,sx.F),fy);
                    destination[k]=Quantize(pixel.R,c.Mode);
                    destination[k+1]=Quantize(pixel.G,c.Mode);
                    destination[k+2]=Quantize(pixel.B,c.Mode);
                    destination[k+3]=Quantize(pixel.A,c.Mode);
                }
            }
            }
            using(BattleFrameTrace.Measure("art.boardCreateData"))
                output=Image.CreateFromData(dstW,dstH,false,Image.Format.Rgba8,destination);
            if(output!=null&&!output.IsEmpty())return true;
        }
        catch { }
        output?.Dispose();output=null;return false;
    }

    // Diagnostic-only reference, copied verbatim in arithmetic from the
    // original GetClippedArt. Do not use in the production fast path.
    private static Image Legacy(Image img,Rect2 art,Rect2 src,Vector2[] poly,
        Func<Vector2[],float,(float left,float right)> spanAt)
    {
        var (dstW,dstH)=OutputSize(art);
        var result=Image.CreateEmpty(dstW,dstH,false,Image.Format.Rgba8);
        int w=img.GetWidth(),h=img.GetHeight();
        for(int y=0;y<dstH;y++)
        {
            var (first,end)=RowSpan(art,poly,y,dstW,spanAt);
            for(int x=first;x<end;x++)
            {
                float u=src.Position.X+(x+.5f)/dstW*src.Size.X;
                float v=src.Position.Y+(y+.5f)/dstH*src.Size.Y;
                float sx=Mathf.Clamp(u-.5f,0f,w-1f),sy=Mathf.Clamp(v-.5f,0f,h-1f);
                int x0=(int)sx,y0=(int)sy,x1=Mathf.Min(x0+1,w-1),y1=Mathf.Min(y0+1,h-1);
                float fx=sx-x0,fy=sy-y0;
                Color c00=img.GetPixel(x0,y0),c10=img.GetPixel(x1,y0);
                Color c01=img.GetPixel(x0,y1),c11=img.GetPixel(x1,y1);
                result.SetPixel(x,y,c00.Lerp(c10,fx).Lerp(c01.Lerp(c11,fx),fy));
            }
        }
        return result;
    }

    internal readonly record struct RasterComparison(bool FastAvailable,int Width,int Height,
        int BaseDifferingBytes,int FirstBaseDifference,int MipDifferingBytes,int FirstMipDifference,
        double LegacyRasterMs,double FastRasterMs,int CodecMode)
    {
        internal bool ByteExact=>FastAvailable&&BaseDifferingBytes==0&&MipDifferingBytes==0;
    }

    private static (int count,int first) Diff(byte[] a,byte[] b)
    {
        int first=-1,count=0,n=Math.Min(a.Length,b.Length);
        for(int i=0;i<n;i++)
            if(a[i]!=b[i]){if(first<0)first=i;count++;}
        if(a.Length!=b.Length){if(first<0)first=n;count+=Math.Abs(a.Length-b.Length);}
        return (count,first);
    }

    /// <summary>
    /// Real-fixture byte comparison of old/new base image and post-mipmap
    /// payload, with native interop and managed fast raster timings. Caller
    /// supplies the actual base/evolved texture Image and exact geometry.
    /// No game/cache mutation. Codec preparation excluded from timings.
    /// </summary>
    internal static RasterComparison CompareWithLegacy(Image img,Rect2 art,Rect2 src,Vector2[] poly,
        Func<Vector2[],float,(float left,float right)> spanAt)
    {
        PrepareCodec();
        var (w,h)=OutputSize(art);
        long begin=Stopwatch.GetTimestamp();
        using var legacy=Legacy(img,art,src,poly,spanAt);
        double oldMs=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        begin=Stopwatch.GetTimestamp();
        if(!TryRasterize(img,art,src,poly,spanAt,out var fast))
            return new(false,w,h,-1,-1,-1,-1,oldMs,0,-1);
        using(fast)
        {
            double newMs=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            var (baseCount,baseFirst)=Diff(legacy.GetData(),fast.GetData());
            legacy.GenerateMipmaps();fast.GenerateMipmaps();
            var (mipCount,mipFirst)=Diff(legacy.GetData(),fast.GetData());
            if(baseCount!=0||mipCount!=0)
            {
                // A diagnostic mismatch is evidence that some assumption
                // failed. Disable the fast path for the rest of this run.
                _codec=null;
            }
            return new(true,w,h,baseCount,baseFirst,mipCount,mipFirst,oldMs,newMs,_codec?.Mode??-1);
        }
    }

    private static bool _circleDisabled;

    /// <summary>
    /// Apply only the legacy curved alpha edge to an already resized square
    /// RGBA8 image. The caller retains the original crop, Bilinear resize,
    /// 96-pixel diameter, mip generation and texture upload. Interior pixels
    /// are untouched; edge/exterior pixels retain the exact native Color
    /// read/write RGB round-trip as well as the feathered alpha.
    /// </summary>
    internal static bool TryMaskCircle(Image resizedRgba8,float feather,out Image output)
    {
        output=null;
        if(_circleDisabled||!PrepareCodec()||resizedRgba8==null||resizedRgba8.IsEmpty()||
           resizedRgba8.GetFormat()!=Image.Format.Rgba8||!float.IsFinite(feather)||feather<=0)return false;
        try
        {
            int size=resizedRgba8.GetWidth();
            if(size<=0||size!=resizedRgba8.GetHeight()||4L*size*size>int.MaxValue)return false;
            float r=size/2f;
            if(feather>r)return false;
            int baseBytes=checked(size*size*4);
            byte[] data;
            using(BattleFrameTrace.Measure("art.circleGetData"))
                data=resizedRgba8.GetData();
            if(data==null||data.Length<baseBytes)return false;
            if(data.Length!=baseBytes)Array.Resize(ref data,baseBytes); // do not include stale lower mips
            PixelCodec c=_codec;
            using(BattleFrameTrace.Measure("art.circleMaskBytes"))
            {
                for(int y=0;y<size;y++)
                for(int x=0;x<size;x++)
                {
                    float dx=x+0.5f-r;
                    float dy=y+0.5f-r;
                    float d=Mathf.Sqrt(dx*dx+dy*dy);
                    if(d<=r-feather)continue;
                    // Same as native GetPixel -> Color(R,G,B,A*a) ->
                    // SetPixel, even if normalization/truncation means a
                    // given outside RGB byte does not round-trip to itself.
                    int k=(y*size+x)*4;
                    float a=d>=r?0f:(r-d)/feather;
                    data[k]=Quantize(c.R[data[k]],c.Mode);
                    data[k+1]=Quantize(c.G[data[k+1]],c.Mode);
                    data[k+2]=Quantize(c.B[data[k+2]],c.Mode);
                    data[k+3]=Quantize(c.A[data[k+3]]*a,c.Mode);
                }
            }
            using(BattleFrameTrace.Measure("art.circleCreateData"))
                output=Image.CreateFromData(size,size,false,Image.Format.Rgba8,data);
            if(output!=null&&!output.IsEmpty())return true;
        }
        catch { }
        output?.Dispose();output=null;return false;
    }

    // Diagnostic-only reference: exact existing CardArtLoader.MakeRound
    // pixel loop after the existing 96x96 native Bilinear resize.
    private static Image LegacyCircle(Image resizedRgba8,float feather)
    {
        var scaled=resizedRgba8.Duplicate() as Image;
        if(scaled==null)return null;
        int size=scaled.GetWidth();
        float r=size/2f;
        for(int y=0;y<size;y++)
        for(int x=0;x<size;x++)
        {
            float dx=x+0.5f-r;
            float dy=y+0.5f-r;
            float d=Mathf.Sqrt(dx*dx+dy*dy);
            if(d<=r-feather)continue;
            var c=scaled.GetPixel(x,y);
            float a=d>=r?0f:(r-d)/feather;
            scaled.SetPixel(x,y,new Color(c.R,c.G,c.B,c.A*a));
        }
        return scaled;
    }

    private static (int count,int first) DiffBase(byte[] a,byte[] b,int bytes)
    {
        if(a.Length<bytes||b.Length<bytes)
            return (Math.Max(1,bytes-Math.Min(a.Length,b.Length)),Math.Min(a.Length,b.Length));
        int first=-1,count=0;
        for(int i=0;i<bytes;i++)if(a[i]!=b[i]){if(first<0)first=i;count++;}
        return (count,first);
    }

    /// <summary>
    /// Opt-in actual crest/faith art test. Caller supplies the same resized
    /// and converted square Image as MakeRound. Compare complete base payload
    /// then both independently generated mip chains. A mismatch disables only
    /// the circle fast path for this run (known-good board rasterizer remains).
    /// </summary>
    internal static RasterComparison CompareCircleWithLegacy(Image resizedRgba8,float feather=.8f)
    {
        PrepareCodec();
        int size=resizedRgba8.GetWidth();
        long begin=Stopwatch.GetTimestamp();
        using var legacy=LegacyCircle(resizedRgba8,feather);
        double oldMs=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        begin=Stopwatch.GetTimestamp();
        if(legacy==null||!TryMaskCircle(resizedRgba8,feather,out var fast))
            return new(false,size,size,-1,-1,-1,-1,oldMs,0,-1);
        using(fast)
        {
            double newMs=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            int baseBytes=checked(size*size*4);
            var (baseCount,baseFirst)=DiffBase(legacy.GetData(),fast.GetData(),baseBytes);
            legacy.GenerateMipmaps();fast.GenerateMipmaps();
            var (mipCount,mipFirst)=Diff(legacy.GetData(),fast.GetData());
            int mode=_codec?.Mode??-1;
            if(baseCount!=0||mipCount!=0)_circleDisabled=true;
            return new(true,size,size,baseCount,baseFirst,mipCount,mipFirst,oldMs,newMs,mode);
        }
    }
}
