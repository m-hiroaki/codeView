using Avalonia.Media.Imaging;
using CodeView.Files;
using CodeView.Operations;

namespace CodeView.Presentation;

internal static class AvaloniaImageDecoder
{
    public static ImageHandle Decode(PreparedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var stream = new MemoryStream(image.EncodedBytes, writable: false);
        var bitmap = new Bitmap(stream);
        if (bitmap.PixelSize.Width <= 0 || bitmap.PixelSize.Height <= 0)
        {
            bitmap.Dispose();
            throw new InvalidDataException("Decoded image has empty pixel dimensions.");
        }
        return new ImageHandle(bitmap);
    }
}
