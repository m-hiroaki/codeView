using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeView.Navigation;

internal sealed class SyntheticDatabaseStore(string cacheRoot)
{
    internal const int CurrentSchemaVersion = 1;

    internal string GetWorkspaceDirectory(string canonicalRoot)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRoot)));
        return Path.Combine(cacheRoot, "synthetic", hash);
    }

    internal string GetDatabasePath(string canonicalRoot) =>
        Path.Combine(GetWorkspaceDirectory(canonicalRoot), "compile_commands.json");

    internal string GetMetadataPath(string canonicalRoot) =>
        Path.Combine(GetWorkspaceDirectory(canonicalRoot), "synthetic-meta.json");

    internal SyntheticDbMetadata? Load(string canonicalRoot)
    {
        var path = GetMetadataPath(canonicalRoot);
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!TryGetInt32(root, "schemaVersion", out var schemaVersion) || schemaVersion != CurrentSchemaVersion)
                return null;
            if (!TryGetString(root, "workspaceCanonicalRoot", out var savedRoot) || string.IsNullOrEmpty(savedRoot))
                return null;
            if (!TryGetBool(root, "enabled", out var enabled))
                return null;
            var sourceKind = TryGetString(root, "sourceKind", out var sk) && Enum.TryParse<SyntheticSourceKind>(sk, out var parsedSk)
                ? parsedSk : SyntheticSourceKind.None;
            var primarySourceKind = TryGetString(root, "primarySourceKind", out var psk) && Enum.TryParse<SyntheticSourceKind>(psk, out var parsedPsk)
                ? parsedPsk : SyntheticSourceKind.None;
            var sourceFiles = new List<string>();
            if (root.TryGetProperty("sourceFiles", out var sf) && sf.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sf.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                        sourceFiles.Add(s);
                }
            }
            var generatedAt = TryGetString(root, "generatedAtUtc", out var ts) && DateTimeOffset.TryParse(ts, out var parsedTs)
                ? parsedTs : DateTimeOffset.MinValue;
            TryGetInt32(root, "entryCount", out var entryCount);
            TryGetInt32(root, "skippedOutOfRootCount", out var skippedOutOfRoot);
            TryGetInt32(root, "skippedMissingFileCount", out var skippedMissing);
            TryGetInt32(root, "unresolvedIncludeCount", out var unresolvedIncludes);
            TryGetBool(root, "isHeaderOnly", out var isHeaderOnly);
            TryGetBool(root, "isStale", out var isStale);
            TryGetInt64(root, "generatedContentEpoch", out var contentEpoch);

            return new SyntheticDbMetadata(
                schemaVersion,
                savedRoot,
                enabled,
                sourceKind,
                primarySourceKind,
                sourceFiles,
                generatedAt,
                entryCount,
                skippedOutOfRoot,
                skippedMissing,
                unresolvedIncludes,
                isHeaderOnly,
                isStale,
                contentEpoch);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return null;
        }
    }

    internal bool Save(SyntheticDbMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var dir = GetWorkspaceDirectory(metadata.WorkspaceCanonicalRoot);
        var target = GetMetadataPath(metadata.WorkspaceCanonicalRoot);
        var tmp = Path.Combine(dir, "synthetic-meta.json.tmp." + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", metadata.SchemaVersion);
                writer.WriteString("workspaceCanonicalRoot", metadata.WorkspaceCanonicalRoot);
                writer.WriteBoolean("enabled", metadata.Enabled);
                writer.WriteString("sourceKind", metadata.SourceKind.ToString());
                writer.WriteString("primarySourceKind", metadata.PrimarySourceKind.ToString());
                writer.WritePropertyName("sourceFiles");
                writer.WriteStartArray();
                foreach (var file in metadata.SourceFiles)
                    writer.WriteStringValue(file);
                writer.WriteEndArray();
                writer.WriteString("generatedAtUtc", metadata.GeneratedAtUtc.ToString("O"));
                writer.WriteNumber("entryCount", metadata.EntryCount);
                writer.WriteNumber("skippedOutOfRootCount", metadata.SkippedOutOfRootCount);
                writer.WriteNumber("skippedMissingFileCount", metadata.SkippedMissingFileCount);
                writer.WriteNumber("unresolvedIncludeCount", metadata.UnresolvedIncludeCount);
                writer.WriteBoolean("isHeaderOnly", metadata.IsHeaderOnly);
                writer.WriteBoolean("isStale", metadata.IsStale);
                writer.WriteNumber("generatedContentEpoch", metadata.GeneratedContentEpoch);
                writer.WriteEndObject();
            }
            File.Move(tmp, target, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return false;
        }
    }

    internal bool ClearEnabled(string canonicalRoot)
    {
        var existing = Load(canonicalRoot);
        if (existing is null || !existing.Enabled) return true;
        return Save(existing with { Enabled = false });
    }

    internal SyntheticDbMetadata? MarkStale(string canonicalRoot)
    {
        var existing = Load(canonicalRoot);
        if (existing is null || !existing.Enabled) return existing;
        var updated = existing with { IsStale = true };
        Save(updated);
        return updated;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetInt32(JsonElement obj, string name, out int value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryGetInt64(JsonElement obj, string name, out long value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }
}
