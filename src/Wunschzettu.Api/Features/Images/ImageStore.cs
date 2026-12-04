using System.Runtime.InteropServices;
using ImageMagick;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Wunschzettu.Api.Infrastructure;

namespace Wunschzettu.Api.Features.Images;

/// Uploads become WebP files on disk (§4 WishImage). Re-encoding drops all metadata, including phone GPS.
/// SkiaSharp reads the common formats (JPEG, PNG, WebP, GIF, …); ImageMagick only what phones add: HEIC/HEIF and AVIF.
public class ImageStore(IOptions<AppOptions> options, ILogger<ImageStore> log)
{
    const int MaxEdge = 1600;
    const int ThumbEdge = 480;
    const int PreviewEdge = 320;
    /// Enough for 48 MP phone photos (8064x6048). JPEG and WebP decode at a smaller size; anything else needs
    /// up to ~200 MB, so bigger is refused, and the gate keeps parallel decodes from adding up.
    const long MaxPixels = 50_000_000;
    static readonly SemaphoreSlim Gate = new(2);

    string Dir => options.Value.ImagesDir;

    /// Returns the file key and stored size, or null if the data isn't a supported image.
    public (string Key, long Bytes)? Save(Stream input)
    {
        Gate.Wait();
        try { return SaveCore(input); }
        finally { Gate.Release(); }
    }

    (string Key, long Bytes)? SaveCore(Stream input)
    {
        using var upright = Decode(input);
        if (upright is null) return null;

        var key = Secrets.Token();
        Directory.CreateDirectory(Dir);
        var bytes = Write(upright, MaxEdge, 82, Path.Combine(Dir, $"{key}.webp"))
            + Write(upright, ThumbEdge, 75, Path.Combine(Dir, $"{key}_thumb.webp"));
        return (key, bytes);
    }

    /// Link previews only need the small version: {key}_thumb.webp.
    public string? SaveThumbnail(Stream input)
    {
        Gate.Wait();
        try { return SaveThumbnailCore(input); }
        finally { Gate.Release(); }
    }

    string? SaveThumbnailCore(Stream input)
    {
        using var upright = Decode(input);
        if (upright is null) return null;

        var key = Secrets.Token();
        Directory.CreateDirectory(Dir);
        Write(upright, ThumbEdge, 75, Path.Combine(Dir, $"{key}_thumb.webp"));
        return key;
    }

    /// A small WebP of a shop picture for the wish dialog's preview (or the full-size one for cropping). Nothing is stored: the browser never talks to the shop.
    public byte[]? RenderPreview(Stream input, bool full = false)
    {
        Gate.Wait();
        try
        {
            using var upright = Decode(input);
            if (upright is null) return null;
            // "full" is the size the stored picture would have: what the cropper works on.
            using var data = full ? Render(upright, MaxEdge, 85) : Render(upright, PreviewEdge, 70);
            return data.ToArray();
        }
        finally { Gate.Release(); }
    }

    /// Every refusal is logged: the person only sees "not a supported image", the log says why.
    SKBitmap? Decode(Stream input)
    {
        var head = Head(input); // before SkiaSharp, which closes the stream when it can't read it
        if (HeifFormat(head) is { } heif) return DecodeHeif(input, heif);

        using var codec = SKCodec.Create(input);
        if (codec is null)
        {
            log.LogWarning("Refused a picture in an unknown format: {Data}", Describe(input, head));
            return null;
        }
        var (format, width, height) = (codec.EncodedFormat, codec.Info.Width, codec.Info.Height);
        if ((long)width * height > MaxPixels)
        {
            log.LogWarning("Refused a {Format} picture of {Width}x{Height}: more than {MaxPixels} pixels", format, width, height, MaxPixels);
            return null;
        }

        var decoded = DecodeScaled(codec) ?? SKBitmap.Decode(codec);
        if (decoded is null)
        {
            log.LogWarning("Could not decode a {Format} picture of {Width}x{Height}", format, width, height);
            return null;
        }
        var upright = ApplyOrientation(decoded, codec.EncodedOrigin);
        if (upright != decoded) decoded.Dispose();
        return upright;
    }

    /// The first bytes, which tell the format. Leaves the stream where it was.
    static byte[] Head(Stream input)
    {
        if (!input.CanSeek) return [];
        var position = input.Position;
        var head = new byte[12];
        var n = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        input.Position = position;
        return head[..n];
    }

    /// Size and first bytes, readable for the log: HEIC shows as "....ftypheic".
    static string Describe(Stream input, byte[] head)
    {
        var text = new string(head.Select(b => b is >= 0x20 and < 0x7F ? (char)b : '.').ToArray());
        return input.CanSeek ? $"{input.Length} bytes starting with \"{text}\"" : $"a stream starting with \"{text}\"";
    }

    /// HEIC/HEIF (iPhones, many Androids) and AVIF are ISO media files: "....ftyp" plus a brand.
    static MagickFormat? HeifFormat(byte[] head)
    {
        if (head.Length < 12 || !head.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return null;
        return System.Text.Encoding.ASCII.GetString(head, 8, 4) switch
        {
            "avif" or "avis" => MagickFormat.Avif,
            "heic" or "heix" or "hevc" or "hevx" or "heim" or "heis" or "mif1" or "msf1" => MagickFormat.Heic,
            _ => null,
        };
    }

    /// ImageMagick is told the format, so it never guesses one from the data (it could also read SVG, PDF, RAW, …).
    /// libheif already turns the picture upright (HEIF stores rotation as a property, not just in EXIF).
    SKBitmap? DecodeHeif(Stream input, MagickFormat format)
    {
        var settings = new MagickReadSettings { Format = format };
        var start = input.Position;
        try
        {
            var info = new MagickImageInfo(input, settings); // the header only
            if ((long)info.Width * info.Height > MaxPixels)
            {
                log.LogWarning("Refused a {Format} picture of {Width}x{Height}: more than {MaxPixels} pixels", format, info.Width, info.Height, MaxPixels);
                return null;
            }
            input.Position = start;
            using var image = new MagickImage(input, settings);
            image.Resize(new MagickGeometry(MaxEdge, MaxEdge) { Greater = true }); // only ever smaller
            using var pixels = image.GetPixelsUnsafe();
            var rgba = pixels.ToByteArray(PixelMapping.RGBA)!;
            var bitmap = new SKBitmap(new SKImageInfo((int)image.Width, (int)image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
            return bitmap;
        }
        catch (MagickException e)
        {
            log.LogWarning("Could not decode a {Format} picture: {Error}", format, e.Message);
            return null;
        }
    }

    /// JPEG and WebP can decode straight at a smaller size, which saves most of the memory for big photos.
    static SKBitmap? DecodeScaled(SKCodec codec)
    {
        var scale = (float)MaxEdge / Math.Max(codec.Info.Width, codec.Info.Height);
        if (scale >= 1) return null;
        var size = codec.GetScaledDimensions(scale);
        if (Math.Max(size.Width, size.Height) < MaxEdge || size == codec.Info.Size) return null;
        return SKBitmap.Decode(codec, codec.Info.WithSize(size));
    }

    public void Delete(string key)
    {
        File.Delete(Path.Combine(Dir, $"{key}.webp"));
        File.Delete(Path.Combine(Dir, $"{key}_thumb.webp"));
    }

    static long Write(SKBitmap source, int maxEdge, int quality, string path)
    {
        using var data = Render(source, maxEdge, quality);
        using var file = File.Create(path);
        data.SaveTo(file);
        return data.Size;
    }

    static SKData Render(SKBitmap source, int maxEdge, int quality)
    {
        var scale = Math.Min(1.0, (double)maxEdge / Math.Max(source.Width, source.Height));
        var info = new SKImageInfo(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var resized = scale < 1 ? source.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell)) : null;
        using var image = SKImage.FromBitmap(resized ?? source);
        return image.Encode(SKEncodedImageFormat.Webp, quality);
    }

    /// Phones store photos sideways plus an EXIF hint; bake the rotation into the pixels. Returns src itself if upright.
    static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        float w = src.Width, h = src.Height;
        // x' = a*x + b*y + c, y' = d*x + e*y + f
        SKMatrix? m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (m is null) return src;

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height);
        using var canvas = new SKCanvas(result);
        canvas.SetMatrix(m.Value);
        using var image = SKImage.FromBitmap(src);
        canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default);
        return result;
    }
}
