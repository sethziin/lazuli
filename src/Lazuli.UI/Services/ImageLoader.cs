using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Lazuli.UI.Services;

internal static class ImageLoader
{
    public static Bitmap Decode(Stream stream, int maxDimension)
    {
        if (!stream.CanSeek) throw new InvalidDataException("The image stream must support seeking.");
        var start = stream.Position;
        int width, height;
        // Read dimensions before allocating a decoded image, including very narrow/tall inputs.
        using (var codec = SKCodec.Create(new SKManagedStream(stream, disposeManagedStream: false)))
        {
            if (codec is null) throw new InvalidDataException("The image format isn't supported.");
            width = codec.Info.Width; height = codec.Info.Height;
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > 64_000_000)
                throw new InvalidDataException("The image dimensions are too large.");
        }
        stream.Position = start;
        return width >= height ? Bitmap.DecodeToWidth(stream, Math.Min(width, maxDimension))
            : Bitmap.DecodeToHeight(stream, Math.Min(height, maxDimension));
    }
}
