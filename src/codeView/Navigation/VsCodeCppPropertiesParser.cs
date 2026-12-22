using System.Text.Json;
using CodeView.Diagnostics;
using CodeView.Files;

namespace CodeView.Navigation;

internal sealed record VsCodeCppPropertiesResult(
    string SourceRelativePath,
    IReadOnlyList<string> IncludeDirectories,
    IReadOnlyList<string> Defines,
    string? CStandard,
    string? CppStandard,
    IReadOnlyList<string> ForcedIncludes,
    bool HasUnexpandedVariables);

internal static class VsCodeCppPropertiesParser
{
    private const int MaxGlobDepth = 4;
    private const int MaxGlobDirectories = 200;

    internal static VsCodeCppPropertiesResult? TryParse(string canonicalRoot, ExclusionPolicy compositePolicy,
        bool? isMacOs = null, bool? isWindows = null, CancellationToken ct = default)
    {
        var path = Path.Combine(canonicalRoot, ".vscode", "c_cpp_properties.json");
        if (!File.Exists(path)) return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("configurations", out var configs)
                || configs.ValueKind != JsonValueKind.Array
                || configs.GetArrayLength() == 0)
                return null;

            var mac = isMacOs ?? OperatingSystem.IsMacOS();
            var win = isWindows ?? OperatingSystem.IsWindows();
            var selected = SelectConfiguration(configs, mac, win);
            if (selected.ValueKind != JsonValueKind.Object) return null;

            var hasUnexpanded = false;
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var includes = new List<string>();
            var seenIncludes = new HashSet<string>(pathComparer);
            var defines = new List<string>();
            var seenDefines = new HashSet<string>(StringComparer.Ordinal);
            var forcedIncludes = new List<string>();

            if (selected.TryGetProperty("includePath", out var includePath) && includePath.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in includePath.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) continue;
                    var raw = item.GetString()!.Trim();
                    var expanded = ExpandVariables(raw, canonicalRoot, ref hasUnexpanded);
                    if (expanded is null) continue;

                    var isGlob = expanded.EndsWith("/**", StringComparison.Ordinal) || expanded.EndsWith(@"\**", StringComparison.Ordinal);
                    var basePath = isGlob ? expanded[..^3] : expanded;
                    if (basePath.Length == 0) basePath = canonicalRoot;
                    var full = TryResolveDirectory(basePath, canonicalRoot);
                    if (full is null) continue;

                    if (isGlob)
                        ExpandGlobDirectories(full, compositePolicy, seenIncludes, includes, ct);
                    else if (seenIncludes.Add(full))
                        includes.Add(full);
                }
            }

            if (selected.TryGetProperty("defines", out var definesProp) && definesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in definesProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var def = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(def) && seenDefines.Add(def))
                        defines.Add(def);
                }
            }

            string? cStandard = null;
            if (selected.TryGetProperty("cStandard", out var cStdProp) && cStdProp.ValueKind == JsonValueKind.String)
                cStandard = NormalizeStandard(cStdProp.GetString());

            string? cppStandard = null;
            if (selected.TryGetProperty("cppStandard", out var cppStdProp) && cppStdProp.ValueKind == JsonValueKind.String)
                cppStandard = NormalizeStandard(cppStdProp.GetString());

            if (selected.TryGetProperty("forcedInclude", out var forcedProp) && forcedProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in forcedProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) continue;
                    var expanded = ExpandVariables(item.GetString()!.Trim(), canonicalRoot, ref hasUnexpanded);
                    if (expanded is null) continue;
                    try
                    {
                        var full = Path.GetFullPath(expanded, canonicalRoot);
                        if (File.Exists(full)) forcedIncludes.Add(LspFilePath.Resolve(full));
                    }
                    catch (ArgumentException) { }
                }
            }

            if (includes.Count == 0 && defines.Count == 0 && cStandard is null && cppStandard is null && forcedIncludes.Count == 0)
                return null;

            return new VsCodeCppPropertiesResult(
                Path.GetRelativePath(canonicalRoot, path),
                includes,
                defines,
                cStandard,
                cppStandard,
                forcedIncludes,
                hasUnexpanded);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warn("Semantic.SyntheticDb", error, $"failed to parse c_cpp_properties.json path=\"{LogSanitizer.SanitizeSingleLine(path)}\"");
            return null;
        }
    }

    private static JsonElement SelectConfiguration(JsonElement configs, bool isMacOs, bool isWindows)
    {
        var preferredToken = isMacOs ? "Mac" : isWindows ? "Win32" : "Linux";
        JsonElement first = default;
        foreach (var item in configs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (first.ValueKind == JsonValueKind.Undefined) first = item;
            if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { } text && text.Contains(preferredToken, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return first;
    }

    private static string? ExpandVariables(string value, string canonicalRoot, ref bool hasUnexpanded)
    {
        var result = value
            .Replace("${workspaceFolder}", canonicalRoot, StringComparison.OrdinalIgnoreCase)
            .Replace("${workspaceRoot}", canonicalRoot, StringComparison.OrdinalIgnoreCase);
        if (result.Contains("${", StringComparison.Ordinal))
        {
            hasUnexpanded = true;
            return null;
        }
        return result;
    }

    private static string? NormalizeStandard(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Contains("${", StringComparison.Ordinal)) return null;
        return trimmed.StartsWith("-std=", StringComparison.Ordinal) ? trimmed : "-std=" + trimmed;
    }

    private static string? TryResolveDirectory(string path, string canonicalRoot)
    {
        try
        {
            var normalized = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(normalized, canonicalRoot);
            return Directory.Exists(full) ? LspFilePath.Resolve(full) : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static void ExpandGlobDirectories(string rootDir, ExclusionPolicy policy,
        HashSet<string> seen, List<string> target, CancellationToken ct)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));
        var added = 0;

        while (queue.Count > 0 && added < MaxGlobDirectories)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();
            if (seen.Add(dir))
            {
                target.Add(dir);
                added++;
                if (added >= MaxGlobDirectories) break;
            }
            if (depth >= MaxGlobDepth) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var child in children.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))
            {
                var info = new DirectoryInfo(child);
                if (info.LinkTarget is not null || policy.IsExcludedDirectory(info.Name)) continue;
                queue.Enqueue((LspFilePath.Resolve(child), depth + 1));
            }
        }
    }
}
