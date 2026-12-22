using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeView.Diagnostics;
using CodeView.Resources;

namespace CodeView.Navigation;

internal sealed class ClangdCompilationDatabase(string root, string? selected, string cacheRoot,
    string? syntheticDatabase = null, SyntheticDbMetadata? syntheticMetadata = null)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private HashSet<string> _sources = new(PathComparer);
    private (string? Path, long Length, DateTime Changed, ClangdDatabaseOrigin Origin)? _snapshot;
    private readonly string _canonicalRoot = LspFilePath.Resolve(root);
    private readonly string _cacheNamespace = Path.Combine(cacheRoot,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root + "\n" + selected))));
    public string CacheDirectory { get; private set; } = "";
    public ClangdDatabaseOrigin Origin { get; private set; } = ClangdDatabaseOrigin.None;
    public bool PromotedToOfficial { get; private set; }
    public string Description => Origin switch
    {
        ClangdDatabaseOrigin.Synthetic => FormatSyntheticDescription(syntheticMetadata),
        ClangdDatabaseOrigin.Official when _snapshot?.Path is { } path => Path.GetRelativePath(root, path),
        _ => UiStrings.CompilationDatabaseUnset
    };
    public bool IsComplete { get; private set; }
    internal bool HasCommands => _sources.Count != 0;
    public bool HasCommand(string path) => _sources.Contains(path);

    // clangd writes index files beside the database. Copy it out of the source folder, keeping the
    // original compile directories and source paths, so the cache can be reused across app launches.
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        var official = FindOfficialDatabase(root, selected);
        FileInfo? source;
        ClangdDatabaseOrigin origin;
        var promoted = false;
        if (official is not null)
        {
            source = official;
            origin = ClangdDatabaseOrigin.Official;
            promoted = !string.IsNullOrWhiteSpace(syntheticDatabase);
        }
        else if (!string.IsNullOrWhiteSpace(syntheticDatabase) && File.Exists(syntheticDatabase))
        {
            source = new FileInfo(syntheticDatabase);
            origin = ClangdDatabaseOrigin.Synthetic;
        }
        else
        {
            source = null;
            origin = ClangdDatabaseOrigin.None;
        }

        var snapshot = (source?.FullName, source?.Length ?? -1, source?.LastWriteTimeUtc ?? default, origin);
        if (_snapshot == snapshot)
        {
            Origin = origin;
            PromotedToOfficial = promoted;
            return false;
        }
        var watch = AppLog.IsEnabled(LogLevels.Info) ? Stopwatch.StartNew() : null;
        var sources = new HashSet<string>(PathComparer);
        var complete = source is not null;
        var skippedBadPath = 0;
        var skippedNoCmdOrMissing = 0;
        var skippedDuplicate = 0;
        Directory.CreateDirectory(_cacheNamespace);
        var temporary = Path.Combine(_cacheNamespace, Guid.NewGuid().ToString("N") + ".tmp");
        string generation;
        try
        {
            using (var stream = File.Create(temporary))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                if (source is not null)
                {
                    await using var input = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var commands = await JsonDocument.ParseAsync(input, cancellationToken: ct).ConfigureAwait(false);
                    if (commands.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        AppLog.Error("Semantic.Clangd", $"compilation db root is not array path=\"{LogSanitizer.SanitizeSingleLine(source.FullName)}\"");
                        throw new InvalidDataException("コンパイルデータベースの形式が不正です。");
                    }
                    foreach (var entry in commands.RootElement.EnumerateArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!TryReadPaths(entry, source.DirectoryName!, out var directory, out var file))
                        {
                            complete = false;
                            skippedBadPath++;
                            continue;
                        }
                        var hasArguments = entry.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Array
                            && arguments.GetArrayLength() > 0 && arguments.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);
                        var hasCommand = entry.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(command.GetString());
                        if (!(hasArguments || hasCommand) || !File.Exists(file) || !LspFilePath.IsWithin(_canonicalRoot, file))
                        {
                            complete = false;
                            skippedNoCmdOrMissing++;
                            continue;
                        }
                        if (!sources.Add(file))
                        {
                            complete = false;
                            skippedDuplicate++;
                        }
                        writer.WriteStartObject();
                        writer.WriteString("directory", directory);
                        writer.WriteString("file", file);
                        if (hasArguments)
                        {
                            writer.WritePropertyName("arguments");
                            arguments.WriteTo(writer);
                        }
                        else
                            writer.WriteString("command", command.GetString());
                        if (entry.TryGetProperty("output", out var target) && target.ValueKind == JsonValueKind.String)
                            writer.WriteString("output", target.GetString());
                        writer.WriteEndObject();
                    }
                }
                writer.WriteEndArray();
            }
            await using (var input = File.OpenRead(temporary))
                generation = Path.Combine(_cacheNamespace, Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false)));
            Directory.CreateDirectory(generation);
            var output = Path.Combine(generation, "compile_commands.json");
            if (!File.Exists(output)) File.Move(temporary, output, overwrite: true);
        }
        catch (JsonException error)
        {
            AppLog.Error("Semantic.Clangd", error, $"compilation db json parse failed path=\"{LogSanitizer.SanitizeSingleLine(source?.FullName)}\"");
            throw;
        }
        finally { File.Delete(temporary); }
        _sources = sources;
        var changed = _snapshot.HasValue && CacheDirectory != generation;
        CacheDirectory = generation;
        _snapshot = snapshot;
        Origin = origin;
        PromotedToOfficial = promoted;
        IsComplete = complete && sources.Count > 0;
        AppLog.Info("Semantic.Clangd", $"compilation db refreshed origin={origin} hasCommands={HasCommands} isComplete={IsComplete} promoted={promoted} changed={changed} entries={sources.Count} skippedBadPath={skippedBadPath} skippedNoCmdOrMissing={skippedNoCmdOrMissing} skippedDuplicate={skippedDuplicate} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
        return changed;
    }

    internal static FileInfo? FindDatabase(string root, string? selected) =>
        FindOfficialDatabase(root, selected);

    internal static FileInfo? FindOfficialDatabase(string root, string? selected)
    {
        if (selected is not null)
            return File.Exists(selected) ? new FileInfo(selected) : null;
        foreach (var parent in new[] { root, Path.Combine(root, "build") })
        {
            var candidate = Path.Combine(parent, "compile_commands.json");
            if (File.Exists(candidate)) return new FileInfo(candidate);
        }
        return null;
    }

    internal static FileInfo? FindEffectiveDatabase(string root, string? selected, string? syntheticDatabase)
    {
        if (FindOfficialDatabase(root, selected) is { } official)
            return official;
        return !string.IsNullOrWhiteSpace(syntheticDatabase) && File.Exists(syntheticDatabase)
            ? new FileInfo(syntheticDatabase)
            : null;
    }

    private static string FormatSyntheticDescription(SyntheticDbMetadata? metadata) =>
        metadata is null
            ? UiStrings.SyntheticClangdBadge
            : string.Format(CultureInfo.CurrentCulture, UiStrings.SyntheticClangdDescriptionFormat,
                SyntheticSourceKindFormatting.FormatDisplayName(metadata.SourceKind, metadata.PrimarySourceKind));

    private static bool TryReadPaths(JsonElement entry, string databaseDirectory, out string directory, out string file)
    {
        directory = file = "";
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("directory", out var directoryValue) || directoryValue.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("file", out var fileValue) || fileValue.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(directoryValue.GetString()) || string.IsNullOrWhiteSpace(fileValue.GetString()))
            return false;
        try
        {
            directory = LspFilePath.Resolve(Path.GetFullPath(directoryValue.GetString()!, databaseDirectory));
            file = LspFilePath.Resolve(Path.GetFullPath(fileValue.GetString()!, directory));
            return true;
        }
        catch (ArgumentException) { return false; }
    }
}
