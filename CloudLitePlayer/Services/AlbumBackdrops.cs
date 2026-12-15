using System.Buffers;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer.Services;

/// <summary>Frozen textures for the two lyric backdrops, generated once on the artwork worker.</summary>
internal sealed class AlbumBackdrops
{
    private const int Side = 256;
    private const int Output = 576;
    private readonly record struct Pair(BitmapSource Dark, BitmapSource Light);
    private readonly Pair _soft, _artwork;

    private AlbumBackdrops(Pair soft, Pair artwork) => (_soft, _artwork) = (soft, artwork);

    public BitmapSource? Select(string effect, bool light) => effect switch
    {
        "CinematicCover" => light ? _soft.Light : _soft.Dark,
        "Artwork" => light ? _artwork.Light : _artwork.Dark,
        _ => null
    };

    public static AlbumBackdrops? Create(BitmapSource source, CancellationToken token)
    {
        const int count = Side * Side;
        var pixels = ArrayPool<Vector3>.Shared.Rent(count);
        var scratch = ArrayPool<Vector3>.Shared.Rent(count);
        var bytes = ArrayPool<byte>.Shared.Rent(Output * Output * 4);
        try
        {
            token.ThrowIfCancellationRequested();
            int w = source.PixelWidth, h = source.PixelHeight, edge = Math.Min(w,h);
            if (edge <= 0) return null;
            var square = w == h ? source :
                new CroppedBitmap(source, new Int32Rect((w-edge)/2, (h-edge)/2, edge, edge));
            var scaled = new TransformedBitmap(square, new ScaleTransform((double)Side/edge, (double)Side/edge));
            var image = new FormatConvertedBitmap(scaled, PixelFormats.Pbgra32, null, 0);
            image.CopyPixels(bytes, Side*4, 0);
            for (int i=0; i<count; ++i)
                pixels[i] = new Vector3(bytes[4*i], bytes[4*i+1], bytes[4*i+2]);

            // The narrow blur preserves the album composition. Additional passes
            // soften it into the classic colour field. No intermediate byte casts.
            Blur(pixels, scratch, 4);
            var artwork = Render(pixels, false, bytes, token);
            Blur(pixels, scratch, 18);
            GradeSoft(pixels);
            return new AlbumBackdrops(Render(pixels, true, bytes, token), artwork);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
            NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        finally
        {
            ArrayPool<Vector3>.Shared.Return(pixels);
            ArrayPool<Vector3>.Shared.Return(scratch);
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static void Blur(Vector3[] pixels, Vector3[] scratch, int radius)
    {
        for (int i=0; i<3; ++i)
        {
            Pass(pixels, scratch, radius);
            Pass(scratch, pixels, radius);
        }
    }

    // Sliding box filter. Transposing as we write lets both passes read contiguous rows.
    private static void Pass(Vector3[] src, Vector3[] dest, int r)
    {
        float k = 1f / (2*r+1);
        for (int y=0; y<Side; ++y)
        {
            int row = y*Side;
            var sum = src[row]*(r+1);
            for (int x=1; x<=r; ++x) sum += src[row+x];
            for (int x=0; x<Side; ++x)
            {
                dest[x*Side+y] = sum*k;
                sum += src[row+Math.Min(x+r+1,Side-1)] - src[row+Math.Max(x-r,0)];
            }
        }
    }

    private static void GradeSoft(Vector3[] pixels)
    {
        var weights = new Vector3(.114f,.587f,.299f); // BGR
        double total = 0;
        for (int i=0; i<Side*Side; ++i) total += Vector3.Dot(pixels[i], weights);
        float keep = 1f - Math.Clamp(.22f + .36f*(float)(total/(Side*Side*255)), .22f, .55f);
        var floor = new Vector3(12,7,6);
        static float Grade(float c) => MathF.Pow(Math.Clamp(c/255f,0,1),1.15f)*255f;
        for (int y=0; y<Side; ++y)
        for (int x=0; x<Side; ++x)
        {
            int i=y*Side+x;
            var c=pixels[i];
            c=new Vector3(Grade(c.X), Grade(c.Y), Grade(c.Z));
            var gray=new Vector3(Vector3.Dot(c,weights));
            c=Vector3.Clamp(gray+(c-gray)*1.42f,Vector3.Zero,new Vector3(255));
            float dx=(x/(Side-1f)-.5f)*1.38f, dy=(y/(Side-1f)-.5f)*1.38f;
            pixels[i]=Vector3.Lerp(floor,c,keep*(1-.26f*Math.Min(1,dx*dx+dy*dy)));
        }
    }

    private static Pair Render(Vector3[] src, bool soft, byte[] bytes, CancellationToken token)
    {
        // Composite the veil before quantization. Repeated blending in 8-bit
        // space otherwise turns several neighbouring tones into the same value.
        BitmapSource Make(float gain, float offset)
        {
            const float scale = (Side-1f)/(Output-1);
            var bias = new Vector3(offset);
            for (int y=0; y<Output; ++y)
            {
                if ((y & 31)==0) token.ThrowIfCancellationRequested();
                float v=y*scale;
                int top=Math.Min((int)v,Side-2);
                float fy=v-top;
                int row=top*Side;
                for (int x=0; x<Output; ++x)
                {
                    float u=x*scale;
                    int left=Math.Min((int)u,Side-2);
                    float fx=u-left;
                    int i=row+left;
                    var a=Vector3.Lerp(src[i],src[i+1],fx);
                    var b=Vector3.Lerp(src[i+Side],src[i+Side+1],fx);
                    int p=y*Output+x;
                    // A fixed, shared threshold for all channels avoids tinted noise
                    // and does not shimmer when changing songs or moving the window.
                    uint hash=unchecked((uint)p*747796405u+2891336453u);
                    hash=unchecked(((hash >> (int)((hash >> 28)+4))^hash)*277803737u);
                    float d=(hash >> 16)*(1f/65536);
                    var rgb=Vector3.Lerp(a,b,fy)*gain+bias+new Vector3(d);
                    bytes[4*p]=(byte)Math.Clamp(rgb.X,0,255);
                    bytes[4*p+1]=(byte)Math.Clamp(rgb.Y,0,255);
                    bytes[4*p+2]=(byte)Math.Clamp(rgb.Z,0,255);
                    bytes[4*p+3]=255;
                }
            }
            var image=new WriteableBitmap(Output,Output,96,96,PixelFormats.Pbgra32,null);
            image.WritePixels(new Int32Rect(0,0,Output,Output),bytes,Output*4,0);
            image.Freeze();
            return image;
        }
        return soft ? new Pair(Make(1,0),Make(90f/255,165))
                    : new Pair(Make(100f/255,0),Make(63f/255,192));
    }
}
