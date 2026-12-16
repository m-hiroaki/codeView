using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Operations;

internal sealed class ImageHandle(IDisposable? resource) : IDisposable
{
    private IDisposable? _resource = resource;
    private int _disposed;

    public IDisposable? Resource => Volatile.Read(ref _disposed) == 0 ? Volatile.Read(ref _resource) : null;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _resource, null)?.Dispose();
    }
}

internal enum ImageBackgroundMode
{
    Default,
    Checkerboard
}

internal readonly record struct ImageViewState(
    double Zoom,
    bool IsFitToWindow,
    double OffsetX,
    double OffsetY,
    ImageBackgroundMode BackgroundMode)
{
    public static ImageViewState Default { get; } = new(1.0, true, 0.0, 0.0, ImageBackgroundMode.Default);
}

internal sealed class LoadedImage(
    SourcePath path,
    SourceStamp stamp,
    ImageFileFormat format,
    int pixelWidth,
    int pixelHeight,
    long fileSizeBytes,
    ImageHandle? handle)
{
    private ImageHandle? _handle = handle;

    public SourcePath Path { get; } = path;
    public SourceStamp Stamp { get; } = stamp;
    public ImageFileFormat Format { get; } = format;
    public int PixelWidth { get; } = pixelWidth;
    public int PixelHeight { get; } = pixelHeight;
    public long FileSizeBytes { get; } = fileSizeBytes;
    public long DecodedByteEstimate { get; } = (long)pixelWidth * pixelHeight * 4;
    public ImageHandle? Handle => Volatile.Read(ref _handle);
    public bool HasHandle => Handle is { IsDisposed: false };

    internal void DisposeHandle() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
