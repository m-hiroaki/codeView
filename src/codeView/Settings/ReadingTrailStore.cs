using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Navigation;

namespace CodeView.Settings;

internal sealed record StoredTrail(TrailNode[] Nodes, string? Hash);

internal sealed class ReadingTrailStore(string directory)
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private const int Version = 1;
    private readonly string _directory = SettingsStore.NormalizeSystemPath(Path.GetFullPath(directory));

    internal Task<StoredTrail> LoadAsync(string root, CancellationToken ct) =>
        Task.Run(() => Read(PathFor(root), Identity(root), ct), ct);

    internal Task<string> SaveAsync(string root, IReadOnlyList<TrailNode> nodes, string? expectedHash,
        IReadOnlyList<string> openSources, CancellationToken ct) => Task.Run(() =>
    {
        var path = PathFor(root);
        var lockPath = Path.ChangeExtension(path, ".lock");
        if (LspFilePath.IsWithin(root, _directory)
            || openSources.Select(LspFilePath.Resolve).Any(source =>
                string.Equals(source, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, lockPath, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("経路の保存先が閲覧中のファイルまたは作業フォルダと重なっています。");
        CheckLocation();
        Directory.CreateDirectory(_directory);
        CheckLocation();
        RejectLink(lockPath);
        using var writeLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var identity = Identity(root);
        CheckHash();
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("version", Version);
            json.WriteString("root", identity);
            json.WriteStartArray("nodes");
            foreach (var (parent, kind, location) in nodes)
            {
                ct.ThrowIfCancellationRequested();
                json.WriteStartArray();
                json.WriteNumberValue(parent);
                json.WriteNumberValue((int)kind);
                json.WriteStringValue(location.Path);
                json.WriteNumberValue(location.Position.Line);
                json.WriteNumberValue(location.Position.Column);
                json.WriteNumberValue((int)location.Encoding);
                json.WriteNumberValue(location.Stamp.LengthBytes);
                json.WriteStringValue(location.Stamp.LastWriteUtc);
                if (location.Symbol is { } symbol) json.WriteStringValue(symbol);
                json.WriteEndArray();
                if (json.BytesCommitted + json.BytesPending > MaximumBytes) throw new IOException("経路の保存サイズの上限に達しました。");
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        var bytes = buffer.ToArray();
        _ = Parse(bytes, identity);
        var temporary = Path.Combine(_directory, $".trail-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            CheckHash();
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: expectedHash is not null);
        }
        finally { File.Delete(temporary); }
        return Hash(bytes);

        void CheckHash()
        {
            if (Read(path, identity, ct).Hash != expectedHash) throw new IOException("保存済みの経路が外部で変更されました。");
        }
    }, ct);

    private string PathFor(string root) => Path.Combine(_directory, Identity(root) + ".json");

    private static string Identity(string root) => Hash(Encoding.UTF8.GetBytes(
        OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private StoredTrail Read(string path, string identity, CancellationToken ct)
    {
        CheckLocation();
        RejectLink(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("経路ファイルが大きすぎます。");
            var bytes = new byte[stream.Length];
            ct.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new IOException("読込中に経路ファイルが変更されました。");
            return new(Parse(bytes, identity), Hash(bytes));
        }
        catch (FileNotFoundException) { return new([], null); }
        catch (DirectoryNotFoundException) { return new([], null); }
    }

    internal static TrailNode[] Parse(byte[] bytes, string identity)
    {
        try
        {
            using var data = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5 });
            var root = data.RootElement;
            if (root.GetProperty("version").GetInt32() != Version || root.GetProperty("root").GetString() != identity)
                throw new InvalidDataException("未対応の経路形式、または異なる作業フォルダの経路です。");
            var entries = root.GetProperty("nodes");
            if (entries.GetArrayLength() > ReadingTrail.NodeLimit) throw new InvalidDataException("経路の件数が上限を超えています。");
            var nodes = new TrailNode[entries.GetArrayLength()];
            for (var i = 0; i < nodes.Length; i++)
            {
                var row = entries[i];
                var count = row.GetArrayLength();
                if (count is not (8 or 9)) throw new FormatException();
                var parent = row[0].GetInt32();
                var kind = (TrailKind)row[1].GetInt32();
                var path = row[2].GetString();
                var line = row[3].GetInt32();
                var column = row[4].GetInt32();
                var encoding = (EncodingChoice)row[5].GetInt32();
                var length = row[6].GetInt64();
                var stamp = row[7].GetDateTime();
                string? symbol = null;
                if (count == 9)
                {
                    if (row[8].ValueKind != JsonValueKind.String) throw new FormatException();
                    symbol = row[8].GetString();
                }
                if (parent < -1 || parent >= i || !Enum.IsDefined(kind) || parent == -1 && kind != TrailKind.Entry
                    || !ReadingTrail.ValidRelativePath(path) || line < 1 || column < 1 || !Enum.IsDefined(encoding)
                    || length < 0 || stamp.Kind != DateTimeKind.Utc || !ReadingTrail.ValidSymbol(symbol))
                    throw new FormatException();
                nodes[i] = new(parent, kind, new(path!, new TextPosition(line, column), encoding, new SourceStamp(length, stamp), symbol));
            }
            return nodes;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("経路ファイルの内容が不正です。", error);
        }
    }

    private void CheckLocation()
    {
        if (!string.Equals(LspFilePath.Resolve(_directory), _directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("経路の保存先がリンクを含んでいます。");
    }

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new IOException("経路ファイルにリンクは使えません。");
        if (SettingsStore.Exists(path) && (File.GetAttributes(path)
                & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("通常の経路ファイルではありません。");
    }
}
