using System.Buffers.Binary;
using CodeView.Contracts;

namespace CodeView.Files;

internal enum ImageFileFormat
{
    Png,
    Jpeg,
    WebP,
    Bmp,
    Gif,
    Ico
}

internal sealed record PreparedImage(
    SourcePath Path,
    SourceStamp Stamp,
    ImageFileFormat Format,
    int Width,
    int Height,
    long ByteLength,
    byte[] EncodedBytes);

internal sealed class ImageFileReader(ISourceAccess access)
{
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const int MaxPixelDimension = 16_384;
    public const long MaxTotalPixels = 64L * 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> IcoSignature => [0x00, 0x00, 0x01, 0x00];

    public static bool IsSupportedExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".ico" => true,
            _ => false
        };
    }

    public static string FormatDisplayName(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Png => "PNG",
        ImageFileFormat.Jpeg => "JPEG",
        ImageFileFormat.WebP => "WebP",
        ImageFileFormat.Bmp => "BMP",
        ImageFileFormat.Gif => "GIF",
        ImageFileFormat.Ico => "ICO",
        _ => "IMG"
    };

    public OperationResult<PreparedImage> Prepare(SourcePath path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSupportedExtension(path.FullPath))
                return Fail(ErrorCode.InvalidPath, path);

            var opened = access.OpenRead(path, ct);
            if (opened.Status != OperationStatus.Success)
                return opened.Status == OperationStatus.Cancelled
                    ? OperationResult<PreparedImage>.Cancelled()
                    : OperationResult<PreparedImage>.Failure(opened.Error!);

            SourceStamp beforeStamp;
            byte[] bytes;
            using (var stream = opened.Value)
            {
                ct.ThrowIfCancellationRequested();
                beforeStamp = access.GetStamp(path);
                if (beforeStamp.LengthBytes <= 0 || stream.Length <= 0)
                    return Fail(ErrorCode.DecodeFailed, path);
                if (beforeStamp.LengthBytes > MaxFileBytes || stream.Length > MaxFileBytes)
                    return Fail(ErrorCode.UnsupportedSize, path);

                using var buffer = new MemoryStream((int)Math.Min(beforeStamp.LengthBytes, MaxFileBytes));
                var chunk = new byte[81920];
                long total = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = stream.Read(chunk, 0, chunk.Length);
                    if (read == 0) break;
                    total += read;
                    if (total > MaxFileBytes)
                        return Fail(ErrorCode.UnsupportedSize, path);
                    buffer.Write(chunk, 0, read);
                }

                bytes = buffer.ToArray();
            }

            if (bytes.Length == 0)
                return Fail(ErrorCode.DecodeFailed, path);

            if (access.GetStamp(path) != beforeStamp)
                return Fail(ErrorCode.ChangedDuringRead, path);

            if (TryParseImage(bytes, out var format, out var width, out var height, out var payload) is { } parseError)
                return Fail(parseError, path);

            return OperationResult<PreparedImage>.Success(
                new PreparedImage(path, beforeStamp, format, width, height, bytes.Length, payload));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return OperationResult<PreparedImage>.Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ErrorCode.AccessDenied, path);
        }
        catch (FileNotFoundException)
        {
            return Fail(ErrorCode.NotFound, path);
        }
        catch (DirectoryNotFoundException)
        {
            return Fail(ErrorCode.NotFound, path);
        }
        catch (IOException)
        {
            return Fail(ErrorCode.IoFailure, path);
        }
    }

    private static ErrorCode? TryParseImage(
        byte[] bytes, out ImageFileFormat format, out int width, out int height, out byte[] payload)
    {
        format = default;
        width = 0;
        height = 0;
        payload = bytes;

        ReadOnlySpan<byte> span = bytes;
        bool parsed;
        if (span.StartsWith(PngSignature))
        {
            format = ImageFileFormat.Png;
            parsed = TryParsePng(span, out width, out height);
        }
        else if (span.Length >= 3 && span[0] == 0xFF && span[1] == 0xD8 && span[2] == 0xFF)
        {
            format = ImageFileFormat.Jpeg;
            parsed = TryParseJpeg(span, out width, out height);
        }
        else if (span.Length >= 12 && span.StartsWith("RIFF"u8) && span.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            format = ImageFileFormat.WebP;
            parsed = TryParseWebP(span, out width, out height);
        }
        else if (span.Length >= 18 && span.StartsWith("BM"u8))
        {
            format = ImageFileFormat.Bmp;
            parsed = TryParseBmp(span, out width, out height);
        }
        else if (span.Length >= 10 && (span.StartsWith("GIF87a"u8) || span.StartsWith("GIF89a"u8)))
        {
            format = ImageFileFormat.Gif;
            parsed = TryParseGif(span, out width, out height);
        }
        else if (span.Length >= 6 && span.StartsWith(IcoSignature))
        {
            format = ImageFileFormat.Ico;
            parsed = TryParseIco(span, out width, out height, out payload);
        }
        else
        {
            return ErrorCode.DecodeFailed;
        }

        if (!parsed || width <= 0 || height <= 0)
            return ErrorCode.DecodeFailed;

        if (width > MaxPixelDimension || height > MaxPixelDimension || (long)width * height > MaxTotalPixels)
            return ErrorCode.UnsupportedSize;

        return null;
    }

    private static bool TryParsePng(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (span.Length < 24) return false;
        if (!span.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8, 4));
        if (chunkLength < 8) return false;
        var w = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(20, 4));
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    private static bool TryParseJpeg(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        var offset = 2;
        while (offset + 1 < span.Length)
        {
            while (offset < span.Length && span[offset] != 0xFF) offset++;
            while (offset < span.Length && span[offset] == 0xFF) offset++;
            if (offset >= span.Length) break;

            var marker = span[offset++];
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                continue;
            if (marker == 0xD8) continue;
            if (marker == 0xD9 || marker == 0xDA) break;

            if (offset + 2 > span.Length) return false;
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset, 2));
            if (segmentLength < 2 || offset + segmentLength > span.Length) return false;

            if (IsStartOfFrameMarker(marker))
            {
                if (segmentLength < 7) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset + 5, 2));
                return width > 0 && height > 0;
            }

            offset += segmentLength;
        }

        return false;
    }

    private static bool IsStartOfFrameMarker(byte marker)
        => marker is (>= 0xC0 and <= 0xC3)
            or (>= 0xC5 and <= 0xC7)
            or (>= 0xC9 and <= 0xCB)
            or (>= 0xCD and <= 0xCF);

    private static bool TryParseWebP(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (span.Length < 20) return false;

        var offset = 12;
        while (offset + 8 <= span.Length)
        {
            var fourCc = span.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 4, 4));
            var payloadOffset = offset + 8;
            if ((long)payloadOffset + chunkSize > span.Length) return false;

            if (fourCc.SequenceEqual("VP8 "u8))
            {
                if (chunkSize < 10) return false;
                var frame = span.Slice(payloadOffset, (int)chunkSize);
                if (frame[3] != 0x9D || frame[4] != 0x01 || frame[5] != 0x2A) return false;
                width = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(6, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(8, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }

            if (fourCc.SequenceEqual("VP8L"u8))
            {
                if (chunkSize < 5) return false;
                var frame = span.Slice(payloadOffset, (int)chunkSize);
                if (frame[0] != 0x2F) return false;
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(1, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }

            if (fourCc.SequenceEqual("VP8X"u8))
            {
                if (chunkSize < 10) return false;
                var frame = span.Slice(payloadOffset, (int)chunkSize);
                width = (frame[4] | (frame[5] << 8) | (frame[6] << 16)) + 1;
                height = (frame[7] | (frame[8] << 8) | (frame[9] << 16)) + 1;
                return width > 0 && height > 0;
            }

            var paddedSize = (long)chunkSize + (chunkSize & 1);
            var nextOffset = payloadOffset + paddedSize;
            if (nextOffset > int.MaxValue) break;
            offset = (int)nextOffset;
        }

        return false;
    }

    private static bool TryParseBmp(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (span.Length < 26) return false;

        var pixelOffset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(10, 4));
        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(14, 4));
        if (dibSize == 12)
        {
            if (pixelOffset < 26 || pixelOffset > span.Length) return false;
            width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(18, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(20, 2));
            return width > 0 && height > 0;
        }

        if (dibSize < 40 || span.Length < 14 + 12) return false;
        if (pixelOffset < 14 + dibSize || pixelOffset > span.Length) return false;

        var rawWidth = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(22, 4));
        if (rawWidth <= 0 || rawHeight == 0 || rawHeight == int.MinValue) return false;

        width = rawWidth;
        height = Math.Abs(rawHeight);
        return true;
    }

    private static bool TryParseGif(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (span.Length < 10) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
        height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8, 2));
        return width > 0 && height > 0;
    }

    private static bool TryParseIco(ReadOnlySpan<byte> span, out int width, out int height, out byte[] payload)
    {
        width = 0;
        height = 0;
        payload = [];

        var count = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
        if (count == 0) return false;
        var directoryEnd = 6L + (long)count * 16;
        if (directoryEnd > span.Length) return false;

        var bestIndex = -1;
        long bestArea = -1;
        var bestBpp = -1;
        uint bestSize = 0;

        for (var i = 0; i < count; i++)
        {
            var entry = span.Slice(6 + i * 16, 16);
            var w = entry[0] == 0 ? 256 : entry[0];
            var h = entry[1] == 0 ? 256 : entry[1];
            var bpp = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(6, 2));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4));

            if (size == 0 || offset < directoryEnd || (long)offset + size > span.Length)
                continue;

            var area = (long)w * h;
            if (area > bestArea || (area == bestArea && (bpp > bestBpp || (bpp == bestBpp && size > bestSize))))
            {
                bestIndex = i;
                bestArea = area;
                bestBpp = bpp;
                bestSize = size;
            }
        }

        if (bestIndex < 0) return false;

        var bestEntry = span.Slice(6 + bestIndex * 16, 16);
        var entryWidth = bestEntry[0] == 0 ? 256 : bestEntry[0];
        var entryHeight = bestEntry[1] == 0 ? 256 : bestEntry[1];
        var bestOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bestEntry.Slice(12, 4));
        var slice = span.Slice(bestOffset, (int)bestSize);

        if (slice.StartsWith(PngSignature))
        {
            if (!TryParsePng(slice, out width, out height)) return false;
            payload = slice.ToArray();
            return true;
        }

        if (slice.Length < 40) return false;
        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(0, 4));
        if (dibSize < 40 || dibSize > slice.Length) return false;

        var dibWidth = BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(4, 4));
        var dibHeight = BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(8, 4));
        if (dibWidth <= 0 || dibHeight == 0 || dibHeight == int.MinValue) return false;

        width = Math.Max(1, entryWidth > 0 ? entryWidth : dibWidth);
        height = Math.Max(1, entryHeight > 0 ? entryHeight : Math.Abs(dibHeight) / 2);

        payload = BuildSingleEntryIco(bestEntry, slice);
        return true;
    }

    private static byte[] BuildSingleEntryIco(ReadOnlySpan<byte> entry, ReadOnlySpan<byte> frameSlice)
    {
        var single = new byte[6 + 16 + frameSlice.Length];
        single[2] = 1;
        single[4] = 1;
        entry.CopyTo(single.AsSpan(6, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(single.AsSpan(6 + 8, 4), (uint)frameSlice.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(single.AsSpan(6 + 12, 4), 22);
        frameSlice.CopyTo(single.AsSpan(22));
        return single;
    }

    private static OperationResult<PreparedImage> Fail(ErrorCode code, SourcePath path)
        => OperationResult<PreparedImage>.Failure(new OperationError(code, path.DisplayPath, CanRetry: code == ErrorCode.IoFailure));
}
