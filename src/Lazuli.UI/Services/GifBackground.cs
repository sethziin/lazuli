using SkiaSharp;

namespace Lazuli.UI.Services;

internal sealed record GifFrame(SKBitmap Pixels, int DurationMs) : IDisposable
{
    public void Dispose() => Pixels.Dispose();
}

/// <summary>Streams one frame at a time instead of retaining the entire decoded animation.</summary>
internal sealed class GifBackground : IDisposable
{
    private readonly object _gate = new();
    private readonly SKManagedStream _stream;
    private readonly SKCodec _codec;
    private readonly SKBitmap _canvas;
    private readonly SKCodecFrameInfo[] _frames;
    private int _index = -1;
    private int _repeats;
    private bool _disposed;

    internal int FrameCount => _frames.Length;

    internal GifBackground(string path)
    {
        _stream = new SKManagedStream(new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete), disposeManagedStream: true);
        try
        {
            _codec = SKCodec.Create(_stream) ?? throw new InvalidDataException("Invalid GIF.");
            var info = _codec.Info;
            // Larger animations fall back to a reduced static image.
            if (_codec.EncodedFormat != SKEncodedImageFormat.Gif || info.Width <= 0 || info.Height <= 0
                || info.Width > 4096 || info.Height > 4096 || (long)info.Width * info.Height > 4_000_000
                || _codec.FrameCount is < 1 or > 10000)
                throw new InvalidDataException("GIF exceeds animation limits.");
            _frames = _codec.FrameInfo;
            _canvas = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (_canvas.GetPixels() == IntPtr.Zero) throw new InvalidDataException("Couldn't allocate the GIF canvas.");
        }
        catch { _canvas?.Dispose(); _codec?.Dispose(); _stream.Dispose(); throw; }
    }

    internal GifFrame? ReadNextFrame(CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var next = _index + 1;
            if (next >= _frames.Length)
            {
                if (_codec.RepetitionCount >= 0 && _repeats >= _codec.RepetitionCount) return null;
                _repeats++;
                next = 0;
            }
            // RestorePrevious frames cannot serve as the prior compositing canvas.
            var prior = next > 0 && _index >= _frames[next].RequiredFrame
                && _frames[_index].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious ? _index : -1;
            var options = new SKCodecOptions(next) { PriorFrame = prior };
            var result = _codec.GetPixels(_canvas.Info, _canvas.GetPixels(), options);
            if (result != SKCodecResult.Success) throw new InvalidDataException($"GIF frame {next}: {result}.");
            _index = next;
            ct.ThrowIfCancellationRequested();
            return new GifFrame(_canvas.Copy() ?? throw new InvalidDataException("Couldn't copy the GIF frame."),
                Math.Clamp(_frames[next].Duration, 50, 60000));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _canvas.Dispose(); _codec.Dispose(); _stream.Dispose();
        }
    }
}
