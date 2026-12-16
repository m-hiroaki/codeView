using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using CodeView.Contracts;
using OperationStatus = CodeView.Contracts.OperationStatus;

namespace CodeView.Files;

internal enum EncodingChoice { Auto, Utf8, Cp932, Utf16Le, Utf16Be, Utf32Le, Utf32Be }

internal sealed class PreparedText : IDisposable
{
    internal Stream Stream { get; }
    public SourcePath Path { get; }
    public SourceStamp Stamp { get; }
    public Encoding Encoding { get; }
    public int BomBytes { get; }
    internal long MaximumBytes { get; }
    internal bool VerifyStampOnRead { get; }

    internal PreparedText(Stream stream, SourcePath path, SourceStamp stamp, Encoding encoding, int bomBytes,
        long maximumBytes = long.MaxValue, bool verifyStampOnRead = true)
        => (Stream, Path, Stamp, Encoding, BomBytes, MaximumBytes, VerifyStampOnRead)
            = (stream, path, stamp, encoding, bomBytes, maximumBytes, verifyStampOnRead);

    public void Dispose() => Stream.Dispose();
}

internal readonly record struct SearchPrepareResult(PreparedText? Prepared, SourceStamp Stamp, bool SkippedNoMatch);

internal sealed class FileReader(ISourceAccess access)
{
    internal ISourceAccess Access => access;

    public Task<OperationResult<SourceStamp>> CheckStampAsync(SourcePath path, CancellationToken ct) =>
        Task.Run(() => CheckStamp(path, ct));

    internal OperationResult<SourceStamp> CheckStamp(SourcePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var stamp = access.GetStamp(path);
            ct.ThrowIfCancellationRequested();
            return OperationResult<SourceStamp>.Success(stamp);
        }
        catch (FileNotFoundException) { return Failure(ErrorCode.NotFound); }
        catch (DirectoryNotFoundException) { return Failure(ErrorCode.NotFound); }
        catch (UnauthorizedAccessException) { return Failure(ErrorCode.AccessDenied); }
        catch (IOException) { return Failure(ErrorCode.IoFailure); }
        OperationResult<SourceStamp> Failure(ErrorCode code) => OperationResult<SourceStamp>.Failure(new(code, path.DisplayPath, true));
    }

    internal const int SampleBytes = 8 * 1024;
    internal const int ChunkChars = 16 * 1024;
    internal const int PrefilterMaximumNeedleBytes = 16 * 1024;
    private const int DecodeBytes = 64 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public OperationResult<PreparedText> Prepare(SourcePath path, EncodingChoice choice, CancellationToken ct,
        long maximumBytes = long.MaxValue)
    {
        var result = PrepareCore(path, choice, ReadOnlySpan<byte>.Empty, usePrefilter: false, ct, maximumBytes);
        return result.Status == OperationStatus.Success
            ? OperationResult<PreparedText>.Success(result.Value.Prepared!)
            : OperationResult<PreparedText>.Failure(result.Error!);
    }

    public OperationResult<PreparedText> PrepareFromBytes(SourcePath path, byte[] bytes, EncodingChoice choice,
        CancellationToken ct, long maximumBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(bytes);
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        ct.ThrowIfCancellationRequested();
        if (maximumBytes != long.MaxValue && bytes.Length > maximumBytes)
            return OperationResult<PreparedText>.Failure(new(ErrorCode.UnsupportedSize, path.DisplayPath));

        var stream = new MemoryStream(bytes, writable: false);
        var stamp = new SourceStamp(bytes.Length, DateTime.UnixEpoch);
        var result = PrepareStreamCore(stream, path, stamp, verifyStamp: false, choice,
            ReadOnlySpan<byte>.Empty, usePrefilter: false, ct, maximumBytes);
        return result.Status == OperationStatus.Success
            ? OperationResult<PreparedText>.Success(result.Value.Prepared!)
            : OperationResult<PreparedText>.Failure(result.Error!);
    }

    internal OperationResult<SearchPrepareResult> PrepareForSearch(SourcePath path, EncodingChoice choice,
        ReadOnlySpan<byte> utf8Needle, CancellationToken ct, long maximumBytes = long.MaxValue)
    {
        var usePrefilter = !utf8Needle.IsEmpty && utf8Needle.Length <= PrefilterMaximumNeedleBytes;
        return PrepareCore(path, choice, usePrefilter ? utf8Needle : ReadOnlySpan<byte>.Empty, usePrefilter, ct, maximumBytes);
    }

    private OperationResult<SearchPrepareResult> PrepareCore(SourcePath path, EncodingChoice choice,
        ReadOnlySpan<byte> utf8Needle, bool usePrefilter, CancellationToken ct, long maximumBytes)
    {
        var opened = access.OpenRead(path, ct);
        if (opened.Status != OperationStatus.Success)
            return OperationResult<SearchPrepareResult>.Failure(opened.Error!);
        return PrepareStreamCore(opened.Value, path, initialStamp: null, verifyStamp: true, choice, utf8Needle, usePrefilter, ct, maximumBytes);
    }

    private OperationResult<SearchPrepareResult> PrepareStreamCore(Stream stream, SourcePath path, SourceStamp? initialStamp,
        bool verifyStamp, EncodingChoice choice, ReadOnlySpan<byte> utf8Needle, bool usePrefilter, CancellationToken ct, long maximumBytes)
    {
        var transferred = false;
        byte[]? sample = null;
        try
        {
            var stamp = initialStamp ?? access.GetStamp(path);
            if (maximumBytes != long.MaxValue && (stamp.LengthBytes > maximumBytes || stream.Length > maximumBytes))
                return Fail(ErrorCode.UnsupportedSize);
            sample = ArrayPool<byte>.Shared.Rent(SampleBytes);
            var length = stream.ReadAtLeast(sample.AsSpan(0, SampleBytes), SampleBytes, false);
            var bytes = sample.AsSpan(0, length);
            var (bomChoice, bomLength) = DetectBom(bytes);
            if (IsKnownBinary(bytes) || IsPortableExecutable(stream, bytes, ct)
                || (bomLength == 0 && choice == EncodingChoice.Auto && LooksBinary(bytes)))
                return Fail(ErrorCode.Binary);
            if (bomChoice is not null && choice != EncodingChoice.Auto && choice != bomChoice)
                return Fail(ErrorCode.DecodeFailed);

            var selected = bomChoice ?? (choice == EncodingChoice.Auto ? EncodingChoice.Utf8 : choice);
            var encoding = StrictEncoding(selected);
            var matched = true;
            var canFilterUtf8 = usePrefilter && selected == EncodingChoice.Utf8;
            var valid = canFilterUtf8
                ? ValidateUtf8WithPrefilter(stream, encoding, bomLength, utf8Needle, ct, maximumBytes, out matched)
                : Validate(stream, encoding, bomLength, ct, maximumBytes);
            var canSkip = canFilterUtf8 && valid && !matched;
            if (!valid)
            {
                if (choice != EncodingChoice.Auto || bomChoice is not null)
                    return Fail(ErrorCode.DecodeFailed);
                encoding = StrictEncoding(EncodingChoice.Cp932);
                if (!Validate(stream, encoding, 0, ct, maximumBytes))
                    return Fail(ErrorCode.DecodeFailed);
            }

            if (verifyStamp && access.GetStamp(path) != stamp)
                return Fail(ErrorCode.ChangedDuringRead);
            if (canSkip)
                return OperationResult<SearchPrepareResult>.Success(new(null, stamp, SkippedNoMatch: true));

            stream.Position = bomLength;
            var prepared = new PreparedText(stream, path, stamp, encoding, bomLength, maximumBytes, verifyStamp);
            transferred = true;
            return OperationResult<SearchPrepareResult>.Success(new(prepared, stamp, SkippedNoMatch: false));
        }
        catch (FileNotFoundException) { return Fail(ErrorCode.ChangedDuringRead); }
        catch (DirectoryNotFoundException) { return Fail(ErrorCode.ChangedDuringRead); }
        catch (UnauthorizedAccessException) { return Fail(ErrorCode.AccessDenied); }
        catch (ReadLimitExceeded) { return Fail(ErrorCode.UnsupportedSize); }
        catch (IOException) { return Fail(ErrorCode.IoFailure); }
        finally
        {
            if (sample is not null) ArrayPool<byte>.Shared.Return(sample, clearArray: true);
            if (!transferred)
                stream.Dispose();
        }

        OperationResult<SearchPrepareResult> Fail(ErrorCode code)
            => OperationResult<SearchPrepareResult>.Failure(new(code, path.DisplayPath));
    }

    public OperationResult<long> ReadChunks(PreparedText prepared, Action<ReadOnlyMemory<char>> consume, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(consume);
        try
        {
            var count = Decode(prepared.Stream, prepared.Encoding, prepared.BomBytes, consume, ct, prepared.MaximumBytes);
            if (prepared.VerifyStampOnRead && access.GetStamp(prepared.Path) != prepared.Stamp)
                return OperationResult<long>.Failure(new(ErrorCode.ChangedDuringRead, prepared.Path.DisplayPath));
            return OperationResult<long>.Success(count);
        }
        catch (DecoderFallbackException)
        {
            return OperationResult<long>.Failure(new(ErrorCode.DecodeFailed, prepared.Path.DisplayPath));
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return OperationResult<long>.Failure(new(ErrorCode.ChangedDuringRead, prepared.Path.DisplayPath));
        }
        catch (UnauthorizedAccessException)
        {
            return OperationResult<long>.Failure(new(ErrorCode.AccessDenied, prepared.Path.DisplayPath));
        }
        catch (ReadLimitExceeded)
        {
            return OperationResult<long>.Failure(new(ErrorCode.UnsupportedSize, prepared.Path.DisplayPath));
        }
        catch (IOException)
        {
            return OperationResult<long>.Failure(new(ErrorCode.IoFailure, prepared.Path.DisplayPath));
        }
    }

    private sealed class ReadLimitExceeded : IOException;

    private static bool Validate(Stream stream, Encoding encoding, int bomBytes, CancellationToken ct, long maximumBytes)
    {
        try
        {
            Decode(stream, encoding, bomBytes, null, ct, maximumBytes);
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    private static bool ValidateUtf8WithPrefilter(Stream stream, Encoding encoding, int bomBytes,
        ReadOnlySpan<byte> utf8Needle, CancellationToken ct, long maximumBytes, out bool matched)
    {
        matched = false;
        stream.Position = bomBytes;
        // Keep rented arrays within SOH (64 KiB bytes / 16 Ki chars) so LOH stays untouched.
        var bytes = ArrayPool<byte>.Shared.Rent(DecodeBytes);
        char[]? characters = null;
        try
        {
            characters = ArrayPool<char>.Shared.Rent(ChunkChars);
            var decoder = encoding.GetDecoder();
            var overlapMax = utf8Needle.Length - 1;
            var overlap = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = stream.Read(bytes, overlap, DecodeBytes - overlap);
                if (maximumBytes != long.MaxValue && stream.Position > maximumBytes) throw new ReadLimitExceeded();
                var offset = 0;
                bool completed;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    decoder.Convert(bytes.AsSpan(overlap + offset, read - offset), characters.AsSpan(0, ChunkChars),
                        flush: read == 0, out var bytesUsed, out _, out completed);
                    offset += bytesUsed;
                    ct.ThrowIfCancellationRequested();
                } while (!completed);
                if (read == 0) return true;
                if (!matched)
                {
                    var window = bytes.AsSpan(0, overlap + read);
                    if (window.IndexOf(utf8Needle) >= 0)
                    {
                        matched = true;
                        overlap = 0;
                    }
                    else if (overlapMax > 0)
                    {
                        var nextOverlap = Math.Min(overlapMax, window.Length);
                        window.Slice(window.Length - nextOverlap, nextOverlap).CopyTo(bytes.AsSpan(0, nextOverlap));
                        overlap = nextOverlap;
                    }
                }
            }
        }
        catch (DecoderFallbackException)
        {
            matched = false;
            return false;
        }
        finally
        {
            if (characters is not null) ArrayPool<char>.Shared.Return(characters, clearArray: true);
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private static long Decode(Stream stream, Encoding encoding, int bomBytes,
        Action<ReadOnlyMemory<char>>? consume, CancellationToken ct, long maximumBytes)
    {
        stream.Position = bomBytes;
        var bytes = ArrayPool<byte>.Shared.Rent(DecodeBytes);
        char[]? characters = null;
        try
        {
            characters = ArrayPool<char>.Shared.Rent(ChunkChars);
            var decoder = encoding.GetDecoder();
            long count = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = stream.Read(bytes, 0, DecodeBytes);
                if (maximumBytes != long.MaxValue && stream.Position > maximumBytes) throw new ReadLimitExceeded();
                var offset = 0;
                bool completed;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    decoder.Convert(bytes.AsSpan(offset, read - offset), characters.AsSpan(0, ChunkChars),
                        flush: read == 0, out var bytesUsed, out var charsUsed, out completed);
                    offset += bytesUsed;
                    if (charsUsed > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        consume?.Invoke(characters.AsMemory(0, charsUsed));
                        count = checked(count + charsUsed);
                    }
                    ct.ThrowIfCancellationRequested();
                } while (!completed);
                if (read == 0) return count;
            }
        }
        finally
        {
            if (characters is not null) ArrayPool<char>.Shared.Return(characters, clearArray: true);
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private static Encoding StrictEncoding(EncodingChoice choice) => choice switch
    {
        EncodingChoice.Utf8 => StrictUtf8,
        EncodingChoice.Cp932 => Cp932(),
        EncodingChoice.Utf16Le => new UnicodeEncoding(false, false, true),
        EncodingChoice.Utf16Be => new UnicodeEncoding(true, false, true),
        EncodingChoice.Utf32Le => new UTF32Encoding(false, false, true),
        EncodingChoice.Utf32Be => new UTF32Encoding(true, false, true),
        _ => throw new ArgumentOutOfRangeException(nameof(choice))
    };

    private static Encoding Cp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    internal static Encoding? DetectDiffBodyEncoding(ReadOnlySpan<byte> sample)
    {
        var (bomChoice, _) = DetectBom(sample);
        if (bomChoice is EncodingChoice.Utf16Le or EncodingChoice.Utf16Be or EncodingChoice.Utf32Le or EncodingChoice.Utf32Be)
            return null;

        if (sample.IndexOf((byte)0) >= 0)
            return null;

        if (bomChoice == EncodingChoice.Utf8)
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        if (sample.IsEmpty)
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        try
        {
            _ = StrictUtf8.GetCharCount(sample);
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932);
        }
    }

    private static (EncodingChoice? Choice, int Length) DetectBom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return (EncodingChoice.Utf32Le, 4);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return (EncodingChoice.Utf32Be, 4);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return (EncodingChoice.Utf8, 3);
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe })) return (EncodingChoice.Utf16Le, 2);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff })) return (EncodingChoice.Utf16Be, 2);
        return (null, 0);
    }

    private static bool LooksBinary(ReadOnlySpan<byte> sample)
    {
        var control = 0;
        foreach (var b in sample)
        {
            if (b == 0) return true;
            if (b < 32 && b is not (9 or 10 or 12 or 13)) control++;
        }
        return control * 100 > sample.Length;
    }

    private static bool IsPortableExecutable(Stream stream, ReadOnlySpan<byte> sample, CancellationToken ct)
    {
        if (sample.Length < 64 || !sample.StartsWith("MZ"u8)) return false;
        // PE images locate the four-byte signature through the DOS header's e_lfanew field.
        var offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(sample.Slice(0x3c, 4));
        if (offset < 64 || offset > stream.Length - 4) return false;
        if (offset <= sample.Length - 4)
            return sample.Slice((int)offset, 4).SequenceEqual("PE\0\0"u8);
        ct.ThrowIfCancellationRequested();
        stream.Position = offset;
        Span<byte> signature = stackalloc byte[4];
        return stream.ReadAtLeast(signature, signature.Length, false) == 4
            && signature.SequenceEqual("PE\0\0"u8);
    }

    private static bool IsKnownBinary(ReadOnlySpan<byte> sample)
        => sample.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 })
        || sample.StartsWith(new byte[] { 0xff, 0xd8, 0xff })
        || sample.StartsWith("GIF87a"u8) || sample.StartsWith("GIF89a"u8)
        || (sample.Length >= 12 && sample.StartsWith("RIFF"u8) && sample.Slice(8, 4).SequenceEqual("WEBP"u8))
        || (sample.Length >= 18 && sample.StartsWith("BM"u8) && BinaryPrimitives.ReadUInt32LittleEndian(sample.Slice(6, 4)) == 0)
        || (sample.Length >= 6 && sample.StartsWith(new byte[] { 0x00, 0x00, 0x01, 0x00 })
            && BinaryPrimitives.ReadUInt16LittleEndian(sample.Slice(4, 2)) > 0)
        || sample.StartsWith("%PDF-"u8) || sample.StartsWith(new byte[] { 0x50, 0x4b, 3, 4 })
        || sample.StartsWith(new byte[] { 0x7f, 0x45, 0x4c, 0x46 })
        || sample.StartsWith(new byte[] { 0xcf, 0xfa, 0xed, 0xfe })
        || sample.StartsWith(new byte[] { 0xfe, 0xed, 0xfa, 0xcf });
}
