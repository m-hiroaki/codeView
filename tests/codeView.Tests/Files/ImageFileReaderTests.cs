using System.Buffers.Binary;
using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Tests.Files;

public sealed class ImageFileReaderTests
{
    private string _root = null!;
    private readonly SourceAccess _access = new();

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-img-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private SourcePath Put(byte[] content, string name)
    {
        var path = SourcePath.Create(Path.Combine(_root, name), _root);
        File.WriteAllBytes(path.FullPath, content);
        return path;
    }

    [TestCase("a.png", true)]
    [TestCase("A.PNG", true)]
    [TestCase("b.jpg", true)]
    [TestCase("c.JPEG", true)]
    [TestCase("d.webp", true)]
    [TestCase("e.bmp", true)]
    [TestCase("f.gif", true)]
    [TestCase("g.ico", true)]
    [TestCase("h.svg", false)]
    [TestCase("i.cs", false)]
    [TestCase("j.md", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void IsSupportedExtensionRecognizesOnlyRasterImageExtensions(string? path, bool expected)
    {
        Assert.That(ImageFileReader.IsSupportedExtension(path), Is.EqualTo(expected));
    }

    [Test]
    public void FormatDisplayNameReturnsExpectedLabels()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.Png), Is.EqualTo("PNG"));
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.Jpeg), Is.EqualTo("JPEG"));
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.WebP), Is.EqualTo("WebP"));
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.Bmp), Is.EqualTo("BMP"));
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.Gif), Is.EqualTo("GIF"));
            Assert.That(ImageFileReader.FormatDisplayName(ImageFileFormat.Ico), Is.EqualTo("ICO"));
        });
    }

    [Test]
    public void PrepareParsesAllSupportedImageFormatsAndDimensions()
    {
        var reader = new ImageFileReader(_access);

        var png = reader.Prepare(Put(CreatePngHeader(320, 240), "sample.png"), CancellationToken.None);
        var jpegSof0 = reader.Prepare(Put(CreateJpegHeader(640, 480, progressive: false), "sample.jpg"), CancellationToken.None);
        var jpegSof2 = reader.Prepare(Put(CreateJpegHeader(800, 600, progressive: true), "prog.jpeg"), CancellationToken.None);
        var webpVp8 = reader.Prepare(Put(CreateWebPVp8(120, 90), "lossy.webp"), CancellationToken.None);
        var webpVp8L = reader.Prepare(Put(CreateWebPVp8L(200, 150), "lossless.webp"), CancellationToken.None);
        var webpVp8X = reader.Prepare(Put(CreateWebPVp8X(1024, 768), "extended.webp"), CancellationToken.None);
        var bmpInfo = reader.Prepare(Put(CreateBmpInfo(128, 64), "info.bmp"), CancellationToken.None);
        var bmpTopDown = reader.Prepare(Put(CreateBmpInfo(128, -64), "topdown.bmp"), CancellationToken.None);
        var bmpCore = reader.Prepare(Put(CreateBmpCore(32, 16), "core.bmp"), CancellationToken.None);
        var gif87 = reader.Prepare(Put(CreateGifHeader("GIF87a"u8, 50, 40), "a.gif"), CancellationToken.None);
        var gif89 = reader.Prepare(Put(CreateGifHeader("GIF89a"u8, 60, 45), "b.gif"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            AssertPrepared(png, ImageFileFormat.Png, 320, 240);
            AssertPrepared(jpegSof0, ImageFileFormat.Jpeg, 640, 480);
            AssertPrepared(jpegSof2, ImageFileFormat.Jpeg, 800, 600);
            AssertPrepared(webpVp8, ImageFileFormat.WebP, 120, 90);
            AssertPrepared(webpVp8L, ImageFileFormat.WebP, 200, 150);
            AssertPrepared(webpVp8X, ImageFileFormat.WebP, 1024, 768);
            AssertPrepared(bmpInfo, ImageFileFormat.Bmp, 128, 64);
            AssertPrepared(bmpTopDown, ImageFileFormat.Bmp, 128, 64);
            AssertPrepared(bmpCore, ImageFileFormat.Bmp, 32, 16);
            AssertPrepared(gif87, ImageFileFormat.Gif, 50, 40);
            AssertPrepared(gif89, ImageFileFormat.Gif, 60, 45);
        });
    }

    [Test]
    public void PrepareSelectsLargestIcoFrameAndPreservesPayload()
    {
        var reader = new ImageFileReader(_access);

        var smallDib = CreateIcoDibFrame(16, 16);
        var largePng = CreatePngHeader(256, 256);
        var pngIco = CreateMultiEntryIco(
            (16, 16, 32, smallDib),
            (0, 0, 32, largePng));
        var pngResult = reader.Prepare(Put(pngIco, "multi-png.ico"), CancellationToken.None);

        var dib48 = CreateIcoDibFrame(48, 48);
        var dibIco = CreateMultiEntryIco(
            (16, 16, 32, smallDib),
            (48, 48, 32, dib48));
        var dibResult = reader.Prepare(Put(dibIco, "multi-dib.ico"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            AssertPrepared(pngResult, ImageFileFormat.Ico, 256, 256);
            Assert.That(pngResult.Value.EncodedBytes, Is.EqualTo(largePng));
            AssertPrepared(dibResult, ImageFileFormat.Ico, 48, 48);
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(dibResult.Value.EncodedBytes.AsSpan(4, 2)), Is.EqualTo(1));
            Assert.That(dibResult.Value.EncodedBytes.Length, Is.EqualTo(22 + dib48.Length));
        });
    }

    [Test]
    public void PrepareReadsRepositoryBinaryAssetsAccurately()
    {
        var repoRoot = FindRepoRoot();
        var reader = new ImageFileReader(_access);

        var icoPath = SourcePath.Create(Path.Combine(repoRoot, "build", "codeView.ico"), repoRoot);
        var pngPath = SourcePath.Create(Path.Combine(repoRoot, "src", "codeView", "Assets", "welcome-icon.png"), repoRoot);

        var icoResult = reader.Prepare(icoPath, CancellationToken.None);
        var pngResult = reader.Prepare(pngPath, CancellationToken.None);

        Assert.Multiple(() =>
        {
            AssertPrepared(icoResult, ImageFileFormat.Ico, 256, 256);
            Assert.That(pngResult.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(pngResult.Value.Format, Is.EqualTo(ImageFileFormat.Png));
            Assert.That(pngResult.Value.Width, Is.GreaterThan(0));
            Assert.That(pngResult.Value.Height, Is.GreaterThan(0));
        });
    }

    [Test]
    public void PrepareEnforcesPixelDimensionAndFileSizeBoundaries()
    {
        var reader = new ImageFileReader(_access);

        var exactMaxDim = reader.Prepare(Put(CreatePngHeader(ImageFileReader.MaxPixelDimension, 1), "max-dim.png"), CancellationToken.None);
        var exactMaxTotal = reader.Prepare(Put(CreatePngHeader(8192, 8192), "max-mp.png"), CancellationToken.None);
        var overWidth = reader.Prepare(Put(CreatePngHeader(ImageFileReader.MaxPixelDimension + 1, 1), "over-w.png"), CancellationToken.None);
        var overHeight = reader.Prepare(Put(CreatePngHeader(1, ImageFileReader.MaxPixelDimension + 1), "over-h.png"), CancellationToken.None);
        var overTotal = reader.Prepare(Put(CreatePngHeader(8193, 8192), "over-mp.png"), CancellationToken.None);

        var realFile = Put(CreatePngHeader(16, 16), "huge.png");
        var hugeAccess = new StampedAccess(_access, _ => new SourceStamp(ImageFileReader.MaxFileBytes + 1, DateTime.UtcNow));
        var overBytes = new ImageFileReader(hugeAccess).Prepare(realFile, CancellationToken.None);

        Assert.Multiple(() =>
        {
            AssertPrepared(exactMaxDim, ImageFileFormat.Png, ImageFileReader.MaxPixelDimension, 1);
            AssertPrepared(exactMaxTotal, ImageFileFormat.Png, 8192, 8192);
            Assert.That(overWidth.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(overWidth.Error!.Code, Is.EqualTo(ErrorCode.UnsupportedSize));
            Assert.That(overHeight.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(overHeight.Error!.Code, Is.EqualTo(ErrorCode.UnsupportedSize));
            Assert.That(overTotal.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(overTotal.Error!.Code, Is.EqualTo(ErrorCode.UnsupportedSize));
            Assert.That(overBytes.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(overBytes.Error!.Code, Is.EqualTo(ErrorCode.UnsupportedSize));
        });
    }

    [Test]
    public void PrepareRejectsAbnormalAndCorruptedInputs()
    {
        var reader = new ImageFileReader(_access);

        var empty = reader.Prepare(Put([], "empty.png"), CancellationToken.None);
        var badText = reader.Prepare(Put("not an image"u8.ToArray(), "fake.png"), CancellationToken.None);
        var badJpeg = reader.Prepare(Put([0xFF, 0xD8, 0xFF, 0xD9], "empty.jpg"), CancellationToken.None);
        var badWebP = reader.Prepare(Put("RIFF\x10\x00\x00\x00WEBPVP8 \x04\x00\x00\x00\x00\x00\x00\x00"u8.ToArray(), "bad.webp"), CancellationToken.None);
        var zeroPng = reader.Prepare(Put(CreatePngHeader(0, 10), "zero.png"), CancellationToken.None);
        var minIntBmp = reader.Prepare(Put(CreateBmpInfo(10, int.MinValue), "minint.bmp"), CancellationToken.None);
        var emptyIco = reader.Prepare(Put([0, 0, 1, 0, 0, 0], "zero.ico"), CancellationToken.None);
        var unsupportedExt = reader.Prepare(Put(CreatePngHeader(10, 10), "vector.svg"), CancellationToken.None);
        var missing = reader.Prepare(SourcePath.Create(Path.Combine(_root, "missing.png"), _root), CancellationToken.None);
        var folderPath = SourcePath.Create(_root, Path.GetDirectoryName(_root)!);
        var folderAsPng = Directory.CreateDirectory(Path.Combine(_root, "dir.png"));
        var dirResult = reader.Prepare(SourcePath.Create(folderAsPng.FullName, _root), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = reader.Prepare(Put(CreatePngHeader(10, 10), "cancel.png"), cts.Token);

        var changingPath = Put(CreatePngHeader(10, 10), "changing.png");
        var calls = 0;
        var changingAccess = new StampedAccess(_access, _ =>
            Interlocked.Increment(ref calls) == 1
                ? new SourceStamp(24, DateTime.UtcNow)
                : new SourceStamp(24, DateTime.UtcNow.AddSeconds(5)));
        var changedMidRead = new ImageFileReader(changingAccess).Prepare(changingPath, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(empty.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(badText.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(badJpeg.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(badWebP.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(zeroPng.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(minIntBmp.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(emptyIco.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(unsupportedExt.Error!.Code, Is.EqualTo(ErrorCode.InvalidPath));
            Assert.That(missing.Error!.Code, Is.EqualTo(ErrorCode.NotFound));
            Assert.That(dirResult.Error!.Code, Is.EqualTo(ErrorCode.NotRegularFile));
            Assert.That(cancelled.Status, Is.EqualTo(OperationStatus.Cancelled));
            Assert.That(changedMidRead.Error!.Code, Is.EqualTo(ErrorCode.ChangedDuringRead));
            _ = folderPath;
        });
    }

    [Test]
    public void TextFileReaderTreatsWebPAndIcoAsBinary()
    {
        var textReader = new FileReader(_access);
        var webp = textReader.Prepare(Put(CreateWebPVp8L(8, 8), "img.webp"), EncodingChoice.Auto, CancellationToken.None);
        var ico = textReader.Prepare(Put(CreateMultiEntryIco((16, 16, 32, CreateIcoDibFrame(16, 16))), "app.ico"),
            EncodingChoice.Auto, CancellationToken.None);
        var bmp = textReader.Prepare(Put(CreateBmpInfo(4, 4), "pic.bmp"), EncodingChoice.Auto, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(webp.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(webp.Error!.Code, Is.EqualTo(ErrorCode.Binary));
            Assert.That(ico.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(ico.Error!.Code, Is.EqualTo(ErrorCode.Binary));
            Assert.That(bmp.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(bmp.Error!.Code, Is.EqualTo(ErrorCode.Binary));
        });
    }

    private static void AssertPrepared(OperationResult<PreparedImage> result, ImageFileFormat format, int width, int height)
    {
        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(result.Value.Format, Is.EqualTo(format));
        Assert.That(result.Value.Width, Is.EqualTo(width));
        Assert.That(result.Value.Height, Is.EqualTo(height));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    internal static byte[] CreatePngHeader(int width, int height)
    {
        var data = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(data.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20, 4), height);
        return data;
    }

    private static byte[] CreateJpegHeader(int width, int height, bool progressive)
    {
        var data = new byte[22];
        data[0] = 0xFF;
        data[1] = 0xD8;
        // APP0 segment (length 6)
        data[2] = 0xFF;
        data[3] = 0xE0;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4, 2), 6);
        // SOF0 (0xC0) or SOF2 (0xC2)
        data[10] = 0xFF;
        data[11] = progressive ? (byte)0xC2 : (byte)0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(12, 2), 8);
        data[14] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(15, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(17, 2), (ushort)width);
        data[19] = 3;
        data[20] = 0xFF;
        data[21] = 0xD9;
        return data;
    }

    private static byte[] CreateWebPVp8(int width, int height)
    {
        var data = new byte[30];
        "RIFF"u8.CopyTo(data.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 22);
        "WEBP"u8.CopyTo(data.AsSpan(8, 4));
        "VP8 "u8.CopyTo(data.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 10);
        data[23] = 0x9D;
        data[24] = 0x01;
        data[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28, 2), (ushort)height);
        return data;
    }

    private static byte[] CreateWebPVp8L(int width, int height)
    {
        var data = new byte[25];
        "RIFF"u8.CopyTo(data.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 17);
        "WEBP"u8.CopyTo(data.AsSpan(8, 4));
        "VP8L"u8.CopyTo(data.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 5);
        data[20] = 0x2F;
        uint bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(21, 4), bits);
        return data;
    }

    private static byte[] CreateWebPVp8X(int width, int height)
    {
        var data = new byte[40];
        "RIFF"u8.CopyTo(data.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 32);
        "WEBP"u8.CopyTo(data.AsSpan(8, 4));
        // Dummy ICCP chunk (2 bytes payload) before VP8X
        "ICCP"u8.CopyTo(data.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 2);
        // VP8X chunk at offset 22
        "VP8X"u8.CopyTo(data.AsSpan(22, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(26, 4), 10);
        var w = width - 1;
        var h = height - 1;
        data[34] = (byte)(w & 0xFF);
        data[35] = (byte)((w >> 8) & 0xFF);
        data[36] = (byte)((w >> 16) & 0xFF);
        data[37] = (byte)(h & 0xFF);
        data[38] = (byte)((h >> 8) & 0xFF);
        data[39] = (byte)((h >> 16) & 0xFF);
        return data;
    }

    private static byte[] CreateBmpInfo(int width, int height)
    {
        var data = new byte[54];
        "BM"u8.CopyTo(data.AsSpan(0, 2));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28, 2), 24);
        return data;
    }

    private static byte[] CreateBmpCore(int width, int height)
    {
        var data = new byte[26];
        "BM"u8.CopyTo(data.AsSpan(0, 2));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(10, 4), 26);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20, 2), (ushort)height);
        return data;
    }

    private static byte[] CreateGifHeader(ReadOnlySpan<byte> signature, int width, int height)
    {
        var data = new byte[10];
        signature.CopyTo(data.AsSpan(0, 6));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8, 2), (ushort)height);
        return data;
    }

    private static byte[] CreateIcoDibFrame(int width, int height)
    {
        var dib = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), height * 2);
        return dib;
    }

    private static byte[] CreateMultiEntryIco(params (byte Width, byte Height, ushort Bpp, byte[] Payload)[] frames)
    {
        var headerSize = 6 + frames.Length * 16;
        var totalSize = headerSize + frames.Sum(f => f.Payload.Length);
        var data = new byte[totalSize];
        data[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), (ushort)frames.Length);

        var payloadOffset = headerSize;
        for (var i = 0; i < frames.Length; i++)
        {
            var entry = data.AsSpan(6 + i * 16, 16);
            entry[0] = frames[i].Width;
            entry[1] = frames[i].Height;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(4, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(6, 2), frames[i].Bpp);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8, 4), (uint)frames[i].Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(12, 4), (uint)payloadOffset);
            frames[i].Payload.CopyTo(data.AsSpan(payloadOffset));
            payloadOffset += frames[i].Payload.Length;
        }
        return data;
    }

    private sealed class StampedAccess(ISourceAccess inner, Func<SourcePath, SourceStamp> stampOverride) : ISourceAccess
    {
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => inner.OpenRead(path, ct);
        public SourceStamp GetStamp(SourcePath path) => stampOverride(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => inner.ResolveDirectory(path, ct);
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => inner.EnumerateChildren(path, ct);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => inner.InspectPath(path, ct);
    }
}
