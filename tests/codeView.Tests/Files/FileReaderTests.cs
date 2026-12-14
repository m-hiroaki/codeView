using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Tests.Files;

public sealed class FileReaderTests
{
    private string _root = null!;
    private readonly SourceAccess _access = new();

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private SourcePath Put(byte[] content, string name = "source.txt")
    {
        var path = SourcePath.Create(Path.Combine(_root, name), _root);
        File.WriteAllBytes(path.FullPath, content);
        return path;
    }

    [TestCase((int)EncodingChoice.Utf8)]
    [TestCase((int)EncodingChoice.Cp932)]
    [TestCase((int)EncodingChoice.Utf16Le)]
    [TestCase((int)EncodingChoice.Utf16Be)]
    [TestCase((int)EncodingChoice.Utf32Le)]
    [TestCase((int)EncodingChoice.Utf32Be)]
    public void ReadsSupportedEncodingsWithoutChangingSource(int choiceValue)
    {
        var choice = (EncodingChoice)choiceValue;
        const string text = "// 日本語\r\nclass C { }\n";
        Encoding encoding = choice switch
        {
            EncodingChoice.Cp932 => Encoding.GetEncoding(932),
            EncodingChoice.Utf16Le => new UnicodeEncoding(false, true),
            EncodingChoice.Utf16Be => new UnicodeEncoding(true, true),
            EncodingChoice.Utf32Le => new UTF32Encoding(false, true),
            EncodingChoice.Utf32Be => new UTF32Encoding(true, true),
            _ => new UTF8Encoding(true)
        };
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        var path = Put(bytes);
        var reader = new FileReader(_access);
        var result = reader.Prepare(path, EncodingChoice.Auto, CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        using (var prepared = result.Value)
        {
            var actual = new StringBuilder();
            var consumed = reader.ReadChunks(prepared, chunk => actual.Append(chunk.Span), CancellationToken.None);
            Assert.That(consumed.Value, Is.EqualTo(text.Length));
            Assert.That(actual.ToString(), Is.EqualTo(text));
            Assert.That(prepared.Encoding.CodePage, Is.EqualTo(encoding.CodePage));
        }
        Assert.That(SHA256.HashData(File.ReadAllBytes(path.FullPath)), Is.EqualTo(SHA256.HashData(bytes)));
        File.Delete(path.FullPath); // The reader did not retain its file handle.
    }

    [Test]
    public void EmptyAndBomOnlyFilesProduceEmptyText()
    {
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[] { 0xef, 0xbb, 0xbf } })
        {
            var reader = new FileReader(_access);
            using var prepared = reader.Prepare(Put(bytes), EncodingChoice.Auto, CancellationToken.None).Value;
            Assert.That(reader.ReadChunks(prepared, _ => Assert.Fail("Empty file emitted a chunk."), CancellationToken.None).Value, Is.Zero);
        }
    }

    [Test]
    public void RejectsBinaryAndInvalidExplicitEncoding()
    {
        var reader = new FileReader(_access);
        var binary = Put(new byte[] { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 });
        Assert.That(reader.Prepare(binary, EncodingChoice.Auto, CancellationToken.None).Error!.Code, Is.EqualTo(ErrorCode.Binary));
        Assert.That(reader.Prepare(binary, EncodingChoice.Cp932, CancellationToken.None).Error!.Code, Is.EqualTo(ErrorCode.Binary));
        Assert.That(reader.Prepare(Put(new byte[] { 0xc3 }), EncodingChoice.Utf8, CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.DecodeFailed));
    }

    [Test]
    public void AutomaticDecodingRejectsInputInvalidAsBothUtf8AndCp932()
    {
        var reader = new FileReader(_access);
        var path = Put(new byte[] { 0x82 });
        var result = reader.Prepare(path, EncodingChoice.Auto, default);
        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.DecodeFailed));
        File.Delete(path.FullPath);
    }

    [TestCase(1, false)]
    [TestCase(2, true)]
    public void AutomaticBinaryDetectionUsesControlCharacterThreshold(int controlCount, bool binary)
    {
        var bytes = Enumerable.Repeat((byte)'a', 100).ToArray();
        bytes.AsSpan(0, controlCount).Fill(0x01);
        bytes[10] = (byte)'\t';
        bytes[11] = (byte)'\n';
        bytes[12] = (byte)'\r';
        bytes[13] = (byte)'\f';
        var result = new FileReader(_access).Prepare(Put(bytes), EncodingChoice.Auto, default);
        if (binary)
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.Binary));
        else
        {
            using var prepared = result.Value;
            Assert.That(prepared.Encoding.CodePage, Is.EqualTo(65001));
        }
    }

    [Test]
    public void RejectsContentWhenFileStampChangesDuringPreparation()
    {
        var path = Put("plain text"u8.ToArray());
        var firstStamp = _access.GetStamp(path);
        var stampReads = 0;
        var source = new OneByteSource(_ => ++stampReads == 1
            ? firstStamp : firstStamp with { LastWriteUtc = firstStamp.LastWriteUtc.AddSeconds(1) });
        var result = new FileReader(source).Prepare(path, EncodingChoice.Auto, default);
        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ChangedDuringRead));
        Assert.That(stampReads, Is.EqualTo(2));
        File.Delete(path.FullPath);
    }

    [TestCase(64)]
    [TestCase(128)]
    [TestCase(8188)]
    [TestCase(8189)]
    [TestCase(8192)]
    [TestCase(65536)]
    public void PortableExecutableIsRejectedForEveryEncodingIncludingOutsideSample(int signatureOffset)
    {
        var bytes = Enumerable.Repeat((byte)'A', signatureOffset + 4).ToArray();
        "MZ"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3c, 4), (uint)signatureOffset);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(signatureOffset));
        var path = Put(bytes, "renamed.txt");
        var reader = new FileReader(_access);
        foreach (var choice in Enum.GetValues<EncodingChoice>())
        {
            var result = reader.Prepare(path, choice, CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(OperationStatus.Failure));
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.Binary));
        }
        Assert.That(SHA256.HashData(File.ReadAllBytes(path.FullPath)), Is.EqualTo(SHA256.HashData(bytes)));
        File.Delete(path.FullPath);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(59)]
    [TestCase(63)]
    public void TruncatedMzHeaderDoesNotClassifyOrdinaryTextAsPe(int length)
    {
        var bytes = Enumerable.Repeat((byte)'A', length).ToArray();
        if (length > 0) bytes[0] = (byte)'M';
        if (length > 1) bytes[1] = (byte)'Z';
        using var prepared = new FileReader(_access).Prepare(Put(bytes), EncodingChoice.Auto, CancellationToken.None).Value;
        Assert.That(prepared.Encoding.CodePage, Is.EqualTo(65001));
    }

    [TestCase(0u)]
    [TestCase(1u)]
    [TestCase(60u)]
    [TestCase(63u)]
    [TestCase(64u)]
    [TestCase(65u)]
    [TestCase(uint.MaxValue)]
    public void InvalidOrMissingPeSignatureDoesNotBecomeAnExecutable(uint offset)
    {
        var bytes = Enumerable.Repeat((byte)'A', 68).ToArray();
        "MZ"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3c, 4), offset);
        var result = new FileReader(_access).Prepare(Put(bytes), EncodingChoice.Utf8, CancellationToken.None);
        if (result.Status == OperationStatus.Success) result.Value.Dispose();
        else Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
    }

    [Test]
    public void NonPeMzTextOutsideSampleIsRewoundBeforeValidationAndRead()
    {
        const int offset = 131072;
        var bytes = Enumerable.Repeat((byte)'A', offset + 4).ToArray();
        "MZ"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3c, 4), offset);
        "TEXT"u8.CopyTo(bytes.AsSpan(offset));
        var reader = new FileReader(_access);
        using var prepared = reader.Prepare(Put(bytes), EncodingChoice.Utf8, CancellationToken.None).Value;
        var text = new StringBuilder();
        Assert.That(reader.ReadChunks(prepared, chunk => text.Append(chunk.Span), CancellationToken.None).Value, Is.EqualTo(bytes.Length));
        Assert.That(text.ToString(), Is.EqualTo(Encoding.UTF8.GetString(bytes)));
    }

    [Test]
    public void MzPrefixAloneDoesNotRejectText()
    {
        var bytes = Encoding.UTF8.GetBytes("MZ is a prefix in this plain text. " + new string('A', 128));
        using var prepared = new FileReader(_access).Prepare(Put(bytes), EncodingChoice.Auto, CancellationToken.None).Value;
        Assert.That(prepared.Encoding.CodePage, Is.EqualTo(65001));
    }

    [Test]
    public void MultibyteCharactersSurviveChunkBoundariesAndNoFinalNewline()
    {
        var text = new string('x', 65535) + "😀日本語\r\n" + new string('y', 65535) + "終";
        var reader = new FileReader(_access);
        using var prepared = reader.Prepare(Put(Encoding.UTF8.GetBytes(text)), EncodingChoice.Auto, CancellationToken.None).Value;
        var builder = new StringBuilder();
        Assert.That(reader.ReadChunks(prepared, chunk => builder.Append(chunk.Span), CancellationToken.None).Status,
            Is.EqualTo(OperationStatus.Success));
        Assert.That(builder.ToString(), Is.EqualTo(text));
    }

    [Test]
    public void ManualUtf16CanRetryBinaryHeuristicAndBomMismatchIsRejected()
    {
        var reader = new FileReader(_access);
        var noBom = Put(new UnicodeEncoding(false, false).GetBytes("abc"));
        Assert.That(reader.Prepare(noBom, EncodingChoice.Auto, CancellationToken.None).Error!.Code, Is.EqualTo(ErrorCode.Binary));
        using var manual = reader.Prepare(noBom, EncodingChoice.Utf16Le, CancellationToken.None).Value;
        var withBom = Put(new byte[] { 0xff, 0xfe, 0x61, 0 }, "bom.txt");
        Assert.That(reader.Prepare(withBom, EncodingChoice.Utf8, CancellationToken.None).Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
    }

    [Test]
    public void ChangedAndCancelledReadsDoNotReturnSuccess()
    {
        var path = Put(Encoding.UTF8.GetBytes("initial"));
        var reader = new FileReader(_access);
        using var prepared = reader.Prepare(path, EncodingChoice.Auto, CancellationToken.None).Value;
        File.WriteAllText(path.FullPath, "changed and longer");
        Assert.That(reader.ReadChunks(prepared, _ => { }, CancellationToken.None).Error!.Code, Is.EqualTo(ErrorCode.ChangedDuringRead));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => reader.Prepare(path, EncodingChoice.Auto, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => reader.ReadChunks(prepared, _ => { }, cancelled.Token));
    }

    [TestCase((int)EncodingChoice.Auto, 65001, "é")]
    [TestCase((int)EncodingChoice.Cp932, 932, "ﾃｩ")]
    public void AmbiguousBytesPreferUtf8UnlessCp932IsExplicit(int choice, int codePage, string expected)
    {
        var reader = new FileReader(_access);
        using var prepared = reader.Prepare(Put([0xc3, 0xa9]), (EncodingChoice)choice, default).Value;
        var actual = new StringBuilder();
        Assert.That(reader.ReadChunks(prepared, chunk => actual.Append(chunk.Span), default).Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(prepared.Encoding.CodePage, Is.EqualTo(codePage));
        Assert.That(actual.ToString(), Is.EqualTo(expected));
    }

    [TestCase(65001)]
    [TestCase(932)]
    [TestCase(1200)]
    [TestCase(12001)]
    public void OneByteReadsPreserveMultibyteTextAndFinalCr(int codePage)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var text = codePage == 932 ? "日本語\r\n終\r" : "日本語😀\r\n終\r";
        var path = Put(encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray());
        var reader = new FileReader(new OneByteSource());
        using var prepared = reader.Prepare(path, EncodingChoice.Auto, default).Value;
        var actual = new StringBuilder();
        var read = reader.ReadChunks(prepared, chunk => actual.Append(chunk.Span), default);
        Assert.That(read.Value, Is.EqualTo(text.Length));
        Assert.That(actual.ToString(), Is.EqualTo(text));
    }

    [TestCase((int)EncodingChoice.Cp932, new byte[] { 0x82 })]
    [TestCase((int)EncodingChoice.Utf16Le, new byte[] { 0xff, 0xfe, 0x00, 0xd8 })]
    [TestCase((int)EncodingChoice.Utf32Be, new byte[] { 0x00, 0x00, 0xfe, 0xff, 0x00, 0x00, 0x01 })]
    public void StrictDecodersRejectIncompleteFinalCharacter(int choice, byte[] bytes)
    {
        var reader = new FileReader(new OneByteSource());
        var result = reader.Prepare(Put(bytes), (EncodingChoice)choice, default);
        Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.DecodeFailed));
    }

    [Test]
    public void DeletedAfterPreparationIsAChangedSource()
    {
        var path = Put("text"u8.ToArray());
        var reader = new FileReader(_access);
        using var prepared = reader.Prepare(path, EncodingChoice.Auto, default).Value;
        File.Delete(path.FullPath);
        Assert.That(reader.ReadChunks(prepared, _ => { }, default).Error!.Code, Is.EqualTo(ErrorCode.ChangedDuringRead));
        Assert.That(reader.Prepare(path, EncodingChoice.Auto, default).Error!.Code, Is.EqualTo(ErrorCode.NotFound));
    }

    private sealed class OneByteSource(Func<SourcePath, SourceStamp>? getStamp = null) : ISourceAccess
    {
        private readonly SourceAccess _source = new();
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) =>
            OperationResult<FileStream>.Success(new OneByteStream(path.FullPath));
        public SourceStamp GetStamp(SourcePath path) => getStamp is null ? _source.GetStamp(path) : getStamp(path);
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class OneByteStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(1, buffer.Length)]);
    }

    [Test]
    public void PrepareForSearchSkipsNonMatchingUtf8AndClosesStreamImmediately()
    {
        var reader = new FileReader(_access);
        var needle = "TargetSymbol"u8.ToArray();

        foreach (var (name, bytes) in new[]
        {
            ("empty.cs", Array.Empty<byte>()),
            ("bom-only.cs", new byte[] { 0xef, 0xbb, 0xbf }),
            ("plain-miss.cs", Encoding.UTF8.GetBytes("namespace App { class Other {} }\n")),
            ("bom-miss.cs", new byte[] { 0xef, 0xbb, 0xbf }.Concat("namespace App { class Other {} }\n"u8.ToArray()).ToArray()),
        })
        {
            var path = Put(bytes, name);
            var expectedStamp = _access.GetStamp(path);
            var result = reader.PrepareForSearch(path, EncodingChoice.Auto, needle, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(result.Value.SkippedNoMatch, Is.True);
                Assert.That(result.Value.Prepared, Is.Null);
                Assert.That(result.Value.Stamp, Is.EqualTo(expectedStamp));
            });
            // The stream must be closed immediately on skip so file deletion succeeds.
            File.Delete(path.FullPath);
        }

        var bomHitBytes = new byte[] { 0xef, 0xbb, 0xbf }.Concat("class TargetSymbol {}"u8.ToArray()).ToArray();
        var bomHitPath = Put(bomHitBytes, "bom-hit.cs");
        var hit = reader.PrepareForSearch(bomHitPath, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(hit.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(hit.Value.SkippedNoMatch, Is.False);
        using (var prepared = hit.Value.Prepared!)
        {
            Assert.That(prepared.BomBytes, Is.EqualTo(3));
            Assert.That(prepared.Stream.Position, Is.EqualTo(3));
            var sb = new StringBuilder();
            Assert.That(reader.ReadChunks(prepared, c => sb.Append(c.Span), CancellationToken.None).Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(sb.ToString(), Is.EqualTo("class TargetSymbol {}"));
        }
        File.Delete(bomHitPath.FullPath);
    }

    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(0, true)]
    public void PrepareForSearchMatchesUtf8Across64KiBChunkBoundaryAndMultibyteText(int positionKind, bool withBom)
    {
        var needleText = "日本語Target😀境界";
        var needle = Encoding.UTF8.GetBytes(needleText);
        const int chunkBytes = 64 * 1024;
        var prefixLen = positionKind switch
        {
            0 => chunkBytes - (needle.Length - 1), // Start-heavy: only last byte in next chunk
            1 => chunkBytes - needle.Length / 2,   // Centered across 64 KiB boundary
            _ => chunkBytes - 1                    // End-heavy: only first byte in first chunk
        };
        var payload = new List<byte>();
        if (withBom) payload.AddRange(new byte[] { 0xef, 0xbb, 0xbf });
        // Leave partial prefix match inside chunk 0 to ensure sliding overlap never corrupts state.
        payload.AddRange(Encoding.UTF8.GetBytes(new string('a', prefixLen)));
        payload.AddRange(needle);
        payload.AddRange(Encoding.UTF8.GetBytes(new string('z', 1024)));

        var path = Put(payload.ToArray(), $"boundary-{positionKind}-{withBom}.cs");
        var reader = new FileReader(_access);
        var result = reader.PrepareForSearch(path, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(result.Value.SkippedNoMatch, Is.False);
        using var prepared = result.Value.Prepared!;
        var decoded = new StringBuilder();
        var read = reader.ReadChunks(prepared, c => decoded.Append(c.Span), CancellationToken.None);
        Assert.That(read.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(decoded.ToString(), Does.Contain(needleText));
    }

    [Test]
    public void PrepareForSearchOneByteReadsPreserveOverlapAcrossPartialReads()
    {
        const string needleText = "Needle日本語😀";
        var needle = Encoding.UTF8.GetBytes(needleText);
        var text = "Needle日本語X_" + needleText + "_tail";
        var path = Put(Encoding.UTF8.GetBytes(text), "onebyte-hit.cs");
        var reader = new FileReader(new OneByteSource());

        var hit = reader.PrepareForSearch(path, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(hit.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(hit.Value.SkippedNoMatch, Is.False);
        hit.Value.Prepared!.Dispose();

        var missPath = Put(Encoding.UTF8.GetBytes("Needle日本語X_Needle日本_tail"), "onebyte-miss.cs");
        var miss = reader.PrepareForSearch(missPath, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(miss.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(miss.Value.SkippedNoMatch, Is.True);
        Assert.That(miss.Value.Prepared, Is.Null);
    }

    [Test]
    public void PrepareForSearchHandlesNeedleLengthBoundariesAndEmptyFallback()
    {
        var reader = new FileReader(_access);

        // 1-byte needle: match at chunk tail and skip when absent.
        var oneByteHit = Put(Encoding.UTF8.GetBytes(new string('a', 65535) + "Q" + new string('b', 100)), "onebyte.txt");
        using (var hit = reader.PrepareForSearch(oneByteHit, EncodingChoice.Auto, "Q"u8, CancellationToken.None).Value.Prepared!)
            Assert.That(hit, Is.Not.Null);
        var oneByteMiss = reader.PrepareForSearch(Put(Encoding.UTF8.GetBytes(new string('a', 70000)), "onebyte-miss.txt"),
            EncodingChoice.Auto, "Q"u8, CancellationToken.None);
        Assert.That(oneByteMiss.Value.SkippedNoMatch, Is.True);

        // Exact PrefilterMaximumNeedleBytes (16 KiB) across 64 KiB boundary.
        var maxNeedle = Encoding.UTF8.GetBytes(new string('K', FileReader.PrefilterMaximumNeedleBytes));
        var maxHit = Put(Encoding.UTF8.GetBytes(new string('a', 65536 - 8192) + new string('K', FileReader.PrefilterMaximumNeedleBytes) + "end"), "max-hit.txt");
        var maxHitRes = reader.PrepareForSearch(maxHit, EncodingChoice.Auto, maxNeedle, CancellationToken.None);
        Assert.That(maxHitRes.Value.SkippedNoMatch, Is.False);
        maxHitRes.Value.Prepared!.Dispose();

        var maxMiss = Put(Encoding.UTF8.GetBytes(new string('a', 70000) + new string('K', FileReader.PrefilterMaximumNeedleBytes - 1)), "max-miss.txt");
        Assert.That(reader.PrepareForSearch(maxMiss, EncodingChoice.Auto, maxNeedle, CancellationToken.None).Value.SkippedNoMatch, Is.True);

        // Over limit (16 KiB + 1) and empty needle bypass prefilter (never skip).
        var overNeedle = new byte[FileReader.PrefilterMaximumNeedleBytes + 1];
        Array.Fill(overNeedle, (byte)'Z');
        var plainMiss = Put(Encoding.UTF8.GetBytes("abc"), "small.txt");
        var overRes = reader.PrepareForSearch(plainMiss, EncodingChoice.Auto, overNeedle, CancellationToken.None);
        Assert.That(overRes.Value.SkippedNoMatch, Is.False);
        overRes.Value.Prepared!.Dispose();

        var emptyRes = reader.PrepareForSearch(plainMiss, EncodingChoice.Auto, ReadOnlySpan<byte>.Empty, CancellationToken.None);
        Assert.That(emptyRes.Value.SkippedNoMatch, Is.False);
        emptyRes.Value.Prepared!.Dispose();
    }

    [Test]
    public void PrepareForSearchNeverSkipsNonUtf8AndFallsBackToCp932()
    {
        var reader = new FileReader(_access);
        var needle = "Target"u8.ToArray();

        // Auto falls back to CP932 when invalid UTF-8 appears (even without "Target").
        var cp932Path = Put(Encoding.GetEncoding(932).GetBytes("日本語\r\n識別子なし"), "cp932.cs");
        var cp932Auto = reader.PrepareForSearch(cp932Path, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(cp932Auto.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(cp932Auto.Value.SkippedNoMatch, Is.False);
        using (var prepared = cp932Auto.Value.Prepared!)
            Assert.That(prepared.Encoding.CodePage, Is.EqualTo(932));

        // Explicit non-UTF-8 choices never skip even if ASCII "Target" bytes are absent.
        foreach (var (choice, encoding, name) in new (EncodingChoice, Encoding, string)[]
        {
            (EncodingChoice.Cp932, Encoding.GetEncoding(932), "exp-cp932.txt"),
            (EncodingChoice.Utf16Le, new UnicodeEncoding(false, true), "exp-u16le.txt"),
            (EncodingChoice.Utf16Be, new UnicodeEncoding(true, true), "exp-u16be.txt"),
            (EncodingChoice.Utf32Le, new UTF32Encoding(false, true), "exp-u32le.txt"),
            (EncodingChoice.Utf32Be, new UTF32Encoding(true, true), "exp-u32be.txt"),
        })
        {
            var bytes = encoding.GetPreamble().Concat(encoding.GetBytes("NoMatchText")).ToArray();
            var res = reader.PrepareForSearch(Put(bytes, name), choice, needle, CancellationToken.None);
            Assert.That(res.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(res.Value.SkippedNoMatch, Is.False);
            res.Value.Prepared!.Dispose();
        }
    }

    [Test]
    public void PrepareForSearchEnforcesInvalidBytesAfterMatchStampChangeLimitsBinaryAndCancellation()
    {
        var reader = new FileReader(_access);
        var needle = "Target"u8.ToArray();

        // Invalid UTF-8 bytes appearing AFTER an earlier byte match must still fail/fallback.
        var badAfterMatch = Encoding.UTF8.GetBytes("Target\r\n").Concat(new byte[] { 0x82, 0xa0 }).ToArray(); // valid Shift_JIS "あ", invalid UTF-8
        var badPath = Put(badAfterMatch, "bad-after-match.cs");
        Assert.That(reader.PrepareForSearch(badPath, EncodingChoice.Utf8, needle, CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.DecodeFailed));
        var fallback = reader.PrepareForSearch(badPath, EncodingChoice.Auto, needle, CancellationToken.None);
        Assert.That(fallback.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(fallback.Value.SkippedNoMatch, Is.False);
        using (var prepared = fallback.Value.Prepared!)
            Assert.That(prepared.Encoding.CodePage, Is.EqualTo(932));

        // Binary rejected.
        var binaryPath = Put(new byte[] { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 }, "img.png");
        Assert.That(reader.PrepareForSearch(binaryPath, EncodingChoice.Auto, needle, CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.Binary));

        // Stamp change detected even when file does NOT match needle.
        var missPath = Put(Encoding.UTF8.GetBytes("no match here"), "changing.cs");
        var calls = 0;
        var changingReader = new FileReader(new OneByteSource(p =>
        {
            var real = _access.GetStamp(p);
            return ++calls >= 2 ? real with { LengthBytes = real.LengthBytes + 1 } : real;
        }));
        Assert.That(changingReader.PrepareForSearch(missPath, EncodingChoice.Auto, needle, CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.ChangedDuringRead));

        // MaximumBytes limit enforced.
        var limitPath = Put(Encoding.UTF8.GetBytes(new string('a', 100)), "over-limit.cs");
        Assert.That(reader.PrepareForSearch(limitPath, EncodingChoice.Auto, needle, CancellationToken.None, maximumBytes: 50).Error!.Code,
            Is.EqualTo(ErrorCode.UnsupportedSize));

        // Cancellation disposes stream without leaking handles.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => reader.PrepareForSearch(missPath, EncodingChoice.Auto, needle, cancelled.Token));
        File.Delete(missPath.FullPath);
    }

    [Test]
    public void DirectoryAndMissingFileAreTypedFailures()
    {
        Assert.That(_access.OpenRead(SourcePath.Create(_root, _root), CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.NotRegularFile));
        Assert.That(_access.OpenRead(SourcePath.Create("missing", _root), CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.NotFound));
    }

    [Test]
    public void FileLinkCanBeOpenedExplicitly()
    {
        var target = Put(Encoding.UTF8.GetBytes("target"));
        var link = Path.Combine(_root, "link.txt");
        File.CreateSymbolicLink(link, target.FullPath);
        var opened = _access.OpenRead(SourcePath.Create(link, _root), CancellationToken.None);
        Assert.That(opened.Status, Is.EqualTo(OperationStatus.Success));
        opened.Value.Dispose();
    }

    [Test]
    public void BrokenFileLinkIsReportedAndTargetChangesAffectStamp()
    {
        var link = Path.Combine(_root, "missing-link.txt");
        File.CreateSymbolicLink(link, Path.Combine(_root, "not-found.txt"));
        Assert.That(_access.OpenRead(SourcePath.Create(link, _root), CancellationToken.None).Error!.Code,
            Is.EqualTo(ErrorCode.BrokenLink));

        var target = Put(Encoding.UTF8.GetBytes("target"));
        var validLink = Path.Combine(_root, "valid-link.txt");
        File.CreateSymbolicLink(validLink, target.FullPath);
        var linkedPath = SourcePath.Create(validLink, _root);
        var before = _access.GetStamp(linkedPath);
        Assert.That(before.LengthBytes, Is.EqualTo(6));
        File.WriteAllText(target.FullPath, "longer target");
        Assert.That(_access.GetStamp(linkedPath), Is.Not.EqualTo(before));
    }

    [Test]
    public async Task MacFifoIsRejectedWithoutWaitingForAWriter()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("Darwinの特殊ファイル検証。Windowsは別のファイル種別試験で確認する。");
        var fifo = Path.Combine(_root, "fifo");
        using var command = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo")
        {
            UseShellExecute = false,
            ArgumentList = { fifo }
        })!;
        await command.WaitForExitAsync();
        Assert.That(command.ExitCode, Is.Zero);
        var result = await Task.Run(() => _access.OpenRead(SourcePath.Create(fifo, _root), CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.NotRegularFile));
    }

    [TestCase((int)EncodingChoice.Utf8)]
    [TestCase((int)EncodingChoice.Cp932)]
    [TestCase((int)EncodingChoice.Utf16Le)]
    [TestCase((int)EncodingChoice.Utf16Be)]
    [TestCase((int)EncodingChoice.Utf32Le)]
    [TestCase((int)EncodingChoice.Utf32Be)]
    public void PrepareFromBytesDecodesAllSupportedEncodingsAndRejectsInvalidOrBinary(int choiceValue)
    {
        var choice = (EncodingChoice)choiceValue;
        const string text = "// 日本語\r\nclass Rev { }\n";
        Encoding encoding = choice switch
        {
            EncodingChoice.Cp932 => Encoding.GetEncoding(932),
            EncodingChoice.Utf16Le => new UnicodeEncoding(false, true),
            EncodingChoice.Utf16Be => new UnicodeEncoding(true, true),
            EncodingChoice.Utf32Le => new UTF32Encoding(false, true),
            EncodingChoice.Utf32Be => new UTF32Encoding(true, true),
            _ => new UTF8Encoding(true)
        };
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        var virtualPath = SourcePath.Create(Path.Combine(_root, "rev.cs"), _root);
        var reader = new FileReader(_access);

        var prepared = reader.PrepareFromBytes(virtualPath, bytes, EncodingChoice.Auto, CancellationToken.None);
        Assert.That(prepared.Status, Is.EqualTo(OperationStatus.Success));
        using (var p = prepared.Value)
        {
            var sb = new StringBuilder();
            var consumed = reader.ReadChunks(p, chunk => sb.Append(chunk.Span), CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(p.VerifyStampOnRead, Is.False);
                Assert.That(consumed.Status, Is.EqualTo(OperationStatus.Success));
                Assert.That(sb.ToString(), Is.EqualTo(text));
                Assert.That(p.Encoding.CodePage, Is.EqualTo(encoding.CodePage));
            });
        }

        // Non-BOM CP932 auto-detection works via MemoryStream too.
        var rawCp932 = Encoding.GetEncoding(932).GetBytes("シフトJIS本文");
        using var autoCp932 = reader.PrepareFromBytes(virtualPath, rawCp932, EncodingChoice.Auto, CancellationToken.None).Value;
        Assert.That(autoCp932.Encoding.CodePage, Is.EqualTo(932));

        // Rejects binary (PNG, PE, NUL), size limit, and BOM mismatch without touching disk.
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 };
        var pe = new byte[128];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3c, 4), 64);
        "PE\0\0"u8.CopyTo(pe.AsSpan(64));

        var utf8BomBytes = new UTF8Encoding(true).GetPreamble().Concat("hello"u8.ToArray()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(reader.PrepareFromBytes(virtualPath, png, EncodingChoice.Auto, CancellationToken.None).Error!.Code,
                Is.EqualTo(ErrorCode.Binary));
            Assert.That(reader.PrepareFromBytes(virtualPath, pe, EncodingChoice.Auto, CancellationToken.None).Error!.Code,
                Is.EqualTo(ErrorCode.Binary));
            Assert.That(reader.PrepareFromBytes(virtualPath, utf8BomBytes, EncodingChoice.Cp932, CancellationToken.None).Error!.Code,
                Is.EqualTo(ErrorCode.DecodeFailed));
            Assert.That(reader.PrepareFromBytes(virtualPath, new byte[65], EncodingChoice.Auto, CancellationToken.None, maximumBytes: 64).Error!.Code,
                Is.EqualTo(ErrorCode.UnsupportedSize));
        });
    }

    [Test]
    public void DetectDiffBodyEncodingDetectsUtf8AndCp932AndRejectsUtf16Utf32OrNul()
    {
        var cp932 = Encoding.GetEncoding(932);
        var cp932Bytes = cp932.GetBytes("日本語Diffテスト\n");
        var utf8BomBytes = new UTF8Encoding(true).GetPreamble().Concat("hello 日本語\n"u8.ToArray()).ToArray();
        var utf16LeBytes = new UnicodeEncoding(false, true).GetPreamble().Concat(Encoding.Unicode.GetBytes("abc\n")).ToArray();
        var utf16BeBytes = new UnicodeEncoding(true, true).GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("abc\n")).ToArray();
        var utf32LeBytes = new UTF32Encoding(false, true).GetPreamble().Concat(Encoding.UTF32.GetBytes("abc\n")).ToArray();
        var utf32BeBytes = new UTF32Encoding(true, true).GetPreamble().Concat(new UTF32Encoding(true, false).GetBytes("abc\n")).ToArray();
        var nulBytes = "abc\0def\n"u8.ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(FileReader.DetectDiffBodyEncoding([])?.CodePage, Is.EqualTo(65001));
            Assert.That(FileReader.DetectDiffBodyEncoding("plain ascii\n"u8)?.CodePage, Is.EqualTo(65001));
            Assert.That(FileReader.DetectDiffBodyEncoding("UTF-8 日本語\n"u8)?.CodePage, Is.EqualTo(65001));
            Assert.That(FileReader.DetectDiffBodyEncoding(utf8BomBytes)?.CodePage, Is.EqualTo(65001));
            Assert.That(FileReader.DetectDiffBodyEncoding(cp932Bytes)?.CodePage, Is.EqualTo(932));
            Assert.That(FileReader.DetectDiffBodyEncoding(utf16LeBytes), Is.Null);
            Assert.That(FileReader.DetectDiffBodyEncoding(utf16BeBytes), Is.Null);
            Assert.That(FileReader.DetectDiffBodyEncoding(utf32LeBytes), Is.Null);
            Assert.That(FileReader.DetectDiffBodyEncoding(utf32BeBytes), Is.Null);
            Assert.That(FileReader.DetectDiffBodyEncoding(nulBytes), Is.Null);
        });
    }
}
