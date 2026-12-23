using SkiaSharp;

namespace MatPaper.Services;

/// <summary>
/// Opens pictures the way a person sees them: a phone saves a photo as the sensor lay and only notes how it was held (EXIF), so whoever ignores the note gets
/// the paper lying on its side.
/// </summary>
public static class PictureReader
{
    /// <summary>A picture handed to the text recognition has at most this many pixels: a sheet of A3 at 300 dpi fits, a poster does not take the memory of the server.</summary>
    public const double MaxPixels = 24_000_000;

    /// <summary>Below this a sheet has less than 150 dpi: its letters are too small for the text recognition and are doubled.</summary>
    private const double SmallPixels = 2_500_000;

    /// <summary>The picture as it is meant to be seen, or null when this format cannot be read here (TIFF, HEIC).</summary>
    public static SKBitmap? Load(string path)
    {
        using var data = SKData.Create(path);
        return Load(data);
    }

    private static SKBitmap? Load(SKData? data)
    {
        using var codec = data is null ? null : SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        // A JPEG with more pixels than anything here needs (the photos of some phones) is taken smaller out of the file, before it fills the memory.
        var pixels = (double)codec.Info.Width * codec.Info.Height;
        var size = pixels > MaxPixels ? codec.GetScaledDimensions((float)Math.Sqrt(MaxPixels / pixels)) : codec.Info.Size;
        var bitmap = SKBitmap.Decode(codec, new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, codec.Info.IsOpaque ? SKAlphaType.Opaque : SKAlphaType.Premul));
        if (bitmap is null || codec.EncodedOrigin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
        {
            return bitmap;
        }

        using (bitmap)
        {
            var turned = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            var (width, height) = turned ? (bitmap.Height, bitmap.Width) : (bitmap.Width, bitmap.Height);
            var upright = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(upright);
            canvas.SetMatrix(ToUpright(codec.EncodedOrigin, width, height));
            canvas.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default);
            return upright;
        }
    }

    /// <summary>The picture and its size once it is upright; the bytes stay as they are unless it has to be turned (or is no picture that can be read here: size 0).</summary>
    public static (byte[] Content, int Width, int Height) Upright(byte[] picture)
    {
        using var data = SKData.CreateCopy(picture);
        using (var codec = SKCodec.Create(data))
        {
            if (codec is null)
            {
                return (picture, 0, 0);
            }

            if (codec.EncodedOrigin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            {
                return (picture, codec.Info.Width, codec.Info.Height);
            }
        }

        using var upright = Load(data);
        if (upright is null)
        {
            return (picture, 0, 0);
        }

        using var image = SKImage.FromBitmap(upright);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        return (encoded.ToArray(), upright.Width, upright.Height);
    }

    /// <summary>Writes a picture for the text recognition: in shades of grey on white, not too big and, when it is a photo of unknown size, not too small.</summary>
    public static void WriteForRecognition(SKBitmap picture, string path, bool enlarge)
    {
        var pixels = (double)picture.Width * picture.Height;
        var factor = pixels > MaxPixels ? Math.Sqrt(MaxPixels / pixels) : enlarge && pixels < SmallPixels ? 2 : 1;
        var (width, height) = (Math.Max(1, (int)(picture.Width * factor)), Math.Max(1, (int)(picture.Height * factor)));

        using var grey = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(grey))
        {
            canvas.Clear(SKColors.White);
            var sampling = factor > 1 ? new SKSamplingOptions(SKCubicResampler.Mitchell) : factor < 1 ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : SKSamplingOptions.Default;
            canvas.DrawBitmap(picture, new SKRect(0, 0, width, height), sampling);
        }

        using var file = File.Create(path);
        using var pixmap = grey.PeekPixels();
        pixmap.Encode(file, new SKPngEncoderOptions(SKPngEncoderFilterFlags.Up, 1)); // read once and deleted: quick beats small
    }

    // Skia's own table (SkEncodedOriginToMatrix): from the stored picture to the upright one, whose size is given.
    private static SKMatrix ToUpright(SKEncodedOrigin origin, float width, float height) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, width, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, width, -1, 0, height, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, height, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
