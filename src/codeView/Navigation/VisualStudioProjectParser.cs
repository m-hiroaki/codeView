using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;

namespace CodeView.Navigation;

internal sealed record VcxprojFileEntry(
    string FileCanonicalPath,
    string ProjectDirectory,
    string ProjectRelativePath,
    bool IsTestProject,
    IReadOnlyList<string> IncludeDirectories,
    IReadOnlyList<string> Defines,
    string? CStandard,
    string? CppStandard,
    IReadOnlyList<string> ForcedIncludes);

internal sealed record VisualStudioParseResult(
    IReadOnlyList<VcxprojFileEntry> Entries,
    IReadOnlyList<string> SourceFiles,
    IReadOnlyList<string> AllIncludeDirectories,
    int SkippedOutOfRootCount,
    int SkippedMissingFileCount,
    bool HasUnexpandedVariables);

internal static partial class VisualStudioProjectParser
{
    private const int MaxSolutions = 100;
    private const int MaxProjects = 500;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly HashSet<string> TestSegmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "unittest", "unittests", "gtest", "catch", "catch2"
    };

    [GeneratedRegex(@"^Project\(""[^""]*""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+\.vcxproj)""\s*,", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SolutionProjectRegex();

    [GeneratedRegex(@"\$\([^)]+\)", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildVarRegex();

    internal static VisualStudioParseResult? DiscoverAndParse(DirectoryReader directories, SourcePath rootPath,
        string canonicalRoot, ExclusionPolicy compositePolicy, CancellationToken ct)
    {
        var slnFiles = new List<string>();
        var vcxprojFiles = new List<string>();

        foreach (var item in directories.WalkFiles(rootPath, compositePolicy, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind != DirectoryWalkKind.File) continue;
            var ext = Path.GetExtension(item.Path.FullPath);
            if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
            {
                if (slnFiles.Count < MaxSolutions)
                    slnFiles.Add(LspFilePath.Resolve(item.Path.FullPath));
            }
            else if (ext.Equals(".vcxproj", StringComparison.OrdinalIgnoreCase))
            {
                if (vcxprojFiles.Count < MaxProjects)
                    vcxprojFiles.Add(LspFilePath.Resolve(item.Path.FullPath));
            }
        }

        if (slnFiles.Count == 0 && vcxprojFiles.Count == 0)
            return null;

        var projectTargets = ResolveProjectTargets(slnFiles, vcxprojFiles, canonicalRoot, out var usedSourceFiles, ct);
        if (projectTargets.Count == 0)
            return null;

        var candidatesByFile = new Dictionary<string, VcxprojFileEntry>(PathComparer);
        var allIncludes = new List<string>();
        var seenAllIncludes = new HashSet<string>(PathComparer);
        var skippedOutOfRoot = 0;
        var skippedMissing = 0;
        var hasUnexpanded = false;
        var parsedProjects = new List<string>();
        var parseFailureCount = 0;
        const int maxParseFailureLogs = 20;

        foreach (var (projPath, solutionDir) in projectTargets)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryParseProject(projPath, solutionDir, canonicalRoot, out var parsedEntries, out var projIncludes,
                    ref skippedOutOfRoot, ref skippedMissing, ref hasUnexpanded))
            {
                if (++parseFailureCount <= maxParseFailureLogs)
                    AppLog.Warn("Semantic.SyntheticDb", $"failed to parse vcxproj path=\"{LogSanitizer.SanitizeSingleLine(projPath)}\"");
                continue;
            }

            parsedProjects.Add(Path.GetRelativePath(canonicalRoot, projPath));
            foreach (var inc in projIncludes)
            {
                if (seenAllIncludes.Add(inc)) allIncludes.Add(inc);
            }

            foreach (var entry in parsedEntries)
            {
                if (!candidatesByFile.TryGetValue(entry.FileCanonicalPath, out var existing)
                    || IsBetterCandidate(entry, existing))
                {
                    candidatesByFile[entry.FileCanonicalPath] = entry;
                }
            }
        }

        if (candidatesByFile.Count == 0 && allIncludes.Count == 0)
            return null;

        var sourceFiles = usedSourceFiles.Concat(parsedProjects)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new VisualStudioParseResult(
            candidatesByFile.Values.OrderBy(static e => e.FileCanonicalPath, PathComparer).ToArray(),
            sourceFiles,
            allIncludes,
            skippedOutOfRoot,
            skippedMissing,
            hasUnexpanded);
    }

    private static List<(string ProjectPath, string SolutionDir)> ResolveProjectTargets(
        List<string> slnFiles, List<string> vcxprojFiles, string canonicalRoot,
        out List<string> usedSolutionRelativePaths, CancellationToken ct)
    {
        usedSolutionRelativePaths = [];
        var rootWithSep = EnsureTrailingSeparator(canonicalRoot);

        if (slnFiles.Count > 0)
        {
            var slnRefs = new List<(string SlnPath, string SlnRel, int Depth, List<string> Projects)>();
            foreach (var sln in slnFiles)
            {
                ct.ThrowIfCancellationRequested();
                var slnDir = Path.GetDirectoryName(sln);
                if (string.IsNullOrEmpty(slnDir)) continue;
                var refs = ParseSolutionProjects(sln, slnDir, canonicalRoot);
                if (refs.Count == 0) continue;
                var rel = Path.GetRelativePath(canonicalRoot, sln);
                var depth = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length - 1;
                slnRefs.Add((sln, rel, Math.Max(0, depth), refs));
            }

            if (slnRefs.Count > 0)
            {
                // Order solutions: shallower depth -> more referenced projects -> ordinal relative path
                slnRefs.Sort((a, b) =>
                {
                    var d = a.Depth.CompareTo(b.Depth);
                    if (d != 0) return d;
                    var c = b.Projects.Count.CompareTo(a.Projects.Count);
                    if (c != 0) return c;
                    return StringComparer.OrdinalIgnoreCase.Compare(a.SlnRel, b.SlnRel);
                });

                var byProject = new Dictionary<string, string>(PathComparer);
                var usedSlns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sln in slnRefs)
                {
                    var slnDir = EnsureTrailingSeparator(Path.GetDirectoryName(sln.SlnPath)!);
                    foreach (var proj in sln.Projects)
                    {
                        if (byProject.TryAdd(proj, slnDir))
                            usedSlns.Add(sln.SlnRel);
                    }
                }

                if (byProject.Count > 0)
                {
                    usedSolutionRelativePaths.AddRange(usedSlns);
                    return byProject
                        .OrderBy(static kv => kv.Key, PathComparer)
                        .Select(static kv => (kv.Key, kv.Value))
                        .ToList();
                }
            }
        }

        return vcxprojFiles
            .Distinct(PathComparer)
            .OrderBy(static p => p, PathComparer)
            .Select(p => (p, rootWithSep))
            .ToList();
    }

    private static List<string> ParseSolutionProjects(string slnPath, string slnDir, string canonicalRoot)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        try
        {
            foreach (var line in File.ReadLines(slnPath))
            {
                var match = SolutionProjectRegex().Match(line);
                if (!match.Success) continue;
                var rawRel = match.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                try
                {
                    var full = Path.GetFullPath(rawRel, slnDir);
                    if (!File.Exists(full)) continue;
                    var canonical = LspFilePath.Resolve(full);
                    if (!LspFilePath.IsWithin(canonicalRoot, canonical)) continue;
                    if (seen.Add(canonical)) results.Add(canonical);
                }
                catch (ArgumentException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Semantic.SyntheticDb", error, $"failed to read sln path=\"{LogSanitizer.SanitizeSingleLine(slnPath)}\"");
        }
        return results;
    }

    private static bool TryParseProject(string projPath, string solutionDir, string canonicalRoot,
        out List<VcxprojFileEntry> entries, out List<string> includeDirs,
        ref int skippedOutOfRoot, ref int skippedMissing, ref bool hasUnexpanded)
    {
        entries = [];
        includeDirs = [];
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var stream = new FileStream(projPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = XmlReader.Create(stream, settings);
            doc = XDocument.Load(reader);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            return false;
        }

        var root = doc.Root;
        if (root is null) return false;

        var projDir = Path.GetDirectoryName(projPath)!;
        var projDirWithSep = EnsureTrailingSeparator(projDir);
        var projRel = Path.GetRelativePath(canonicalRoot, projPath);
        var isTest = IsTestProjectPath(projRel);

        var (config, platform, defGroup) = SelectConfiguration(root);
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SolutionDir"] = solutionDir,
            ["ProjectDir"] = projDirWithSep,
            ["MSBuildProjectDirectory"] = projDir,
            ["Configuration"] = config,
            ["Platform"] = platform
        };

        var seenIncludes = new HashSet<string>(PathComparer);
        if (Directory.Exists(projDir) && seenIncludes.Add(projDir))
            includeDirs.Add(projDir);

        var defines = new List<string>();
        var seenDefines = new HashSet<string>(StringComparer.Ordinal);
        string? cStandard = null;
        string? cppStandard = null;
        var forcedIncludes = new List<string>();

        if (defGroup is not null)
        {
            var clCompile = defGroup.Elements().FirstOrDefault(e => e.Name.LocalName == "ClCompile");
            if (clCompile is not null)
            {
                var incRaw = clCompile.Elements().FirstOrDefault(e => e.Name.LocalName == "AdditionalIncludeDirectories")?.Value;
                if (!string.IsNullOrWhiteSpace(incRaw))
                {
                    foreach (var token in SplitSemicolon(incRaw))
                    {
                        var expanded = ExpandMsBuildVars(token, vars, ref hasUnexpanded);
                        if (expanded is null) continue;
                        var normalized = expanded.Trim().Trim('"')
                            .Replace('\\', Path.DirectorySeparatorChar)
                            .Replace('/', Path.DirectorySeparatorChar);
                        if (normalized.Length == 0) continue;
                        try
                        {
                            var full = Path.GetFullPath(normalized, projDir);
                            if (Directory.Exists(full))
                            {
                                var canonical = LspFilePath.Resolve(full);
                                if (seenIncludes.Add(canonical)) includeDirs.Add(canonical);
                            }
                        }
                        catch (ArgumentException) { }
                    }
                }

                var defRaw = clCompile.Elements().FirstOrDefault(e => e.Name.LocalName == "PreprocessorDefinitions")?.Value;
                if (!string.IsNullOrWhiteSpace(defRaw))
                {
                    foreach (var token in SplitSemicolon(defRaw))
                    {
                        var expanded = ExpandMsBuildVars(token, vars, ref hasUnexpanded);
                        if (!string.IsNullOrWhiteSpace(expanded) && seenDefines.Add(expanded))
                            defines.Add(expanded);
                    }
                }

                var cppStdRaw = clCompile.Elements().FirstOrDefault(e => e.Name.LocalName == "LanguageStandard")?.Value?.Trim();
                cppStandard = MapCppStandard(cppStdRaw);

                var cStdRaw = clCompile.Elements().FirstOrDefault(e => e.Name.LocalName == "LanguageStandard_C")?.Value?.Trim();
                cStandard = MapCStandard(cStdRaw);

                var forcedRaw = clCompile.Elements().FirstOrDefault(e => e.Name.LocalName == "ForcedIncludeFiles")?.Value;
                if (!string.IsNullOrWhiteSpace(forcedRaw))
                {
                    foreach (var token in SplitSemicolon(forcedRaw))
                    {
                        var expanded = ExpandMsBuildVars(token, vars, ref hasUnexpanded);
                        if (expanded is null) continue;
                        var normalized = expanded.Trim().Trim('"')
                            .Replace('\\', Path.DirectorySeparatorChar)
                            .Replace('/', Path.DirectorySeparatorChar);
                        try
                        {
                            var full = Path.GetFullPath(normalized, projDir);
                            if (File.Exists(full)) forcedIncludes.Add(LspFilePath.Resolve(full));
                        }
                        catch (ArgumentException) { }
                    }
                }
            }
        }

        var selectedConfigKey = $"{config}|{platform}";
        var seenFiles = new HashSet<string>(PathComparer);
        foreach (var itemGroup in root.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
        {
            foreach (var compile in itemGroup.Elements().Where(e => e.Name.LocalName == "ClCompile"))
            {
                var incAttr = compile.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(incAttr)) continue;
                if (IsExcludedFromBuild(compile, selectedConfigKey)) continue;

                var expanded = ExpandMsBuildVars(incAttr, vars, ref hasUnexpanded);
                if (expanded is null) continue;
                var normalized = expanded.Trim().Trim('"')
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                if (normalized.Length == 0) continue;

                string full;
                try { full = Path.GetFullPath(normalized, projDir); }
                catch (ArgumentException) { continue; }

                if (!File.Exists(full))
                {
                    skippedMissing++;
                    continue;
                }

                var canonical = LspFilePath.Resolve(full);
                if (!LspFilePath.IsWithin(canonicalRoot, canonical))
                {
                    skippedOutOfRoot++;
                    continue;
                }

                if (!seenFiles.Add(canonical)) continue;
                entries.Add(new VcxprojFileEntry(
                    canonical,
                    projDir,
                    projRel,
                    isTest,
                    includeDirs,
                    defines,
                    cStandard,
                    cppStandard,
                    forcedIncludes));
            }
        }

        return true;
    }

    private static (string Config, string Platform, XElement? DefGroup) SelectConfiguration(XElement root)
    {
        var groups = root.Elements().Where(e => e.Name.LocalName == "ItemDefinitionGroup").ToList();
        if (groups.Count == 0) return ("Debug", "x64", null);

        // 1. Debug|x64
        foreach (var group in groups)
        {
            var cond = group.Attribute("Condition")?.Value;
            if (cond is not null && cond.Contains("Debug|x64", StringComparison.OrdinalIgnoreCase))
                return ("Debug", "x64", group);
        }

        // 2. Any x64
        foreach (var group in groups)
        {
            var cond = group.Attribute("Condition")?.Value;
            if (cond is not null && TryExtractConfigPlatform(cond, out var c, out var p)
                && p.Equals("x64", StringComparison.OrdinalIgnoreCase))
                return (c, p, group);
        }

        // 3. First ItemDefinitionGroup
        var first = groups[0];
        var firstCond = first.Attribute("Condition")?.Value;
        if (firstCond is not null && TryExtractConfigPlatform(firstCond, out var fc, out var fp))
            return (fc, fp, first);
        return ("Debug", "x64", first);
    }

    private static bool TryExtractConfigPlatform(string condition, out string config, out string platform)
    {
        config = "Debug";
        platform = "x64";
        var pipe = condition.IndexOf('|');
        if (pipe <= 0) return false;
        var eq = condition.IndexOf("==", StringComparison.Ordinal);
        var searchStart = eq >= 0 ? eq + 2 : 0;
        var openQuote = condition.IndexOf('\'', searchStart);
        if (openQuote < 0) return false;
        var closeQuote = condition.IndexOf('\'', openQuote + 1);
        if (closeQuote <= openQuote) return false;
        var pair = condition[(openQuote + 1)..closeQuote];
        var sep = pair.IndexOf('|');
        if (sep <= 0 || sep >= pair.Length - 1) return false;
        config = pair[..sep].Trim();
        platform = pair[(sep + 1)..].Trim();
        return config.Length > 0 && platform.Length > 0;
    }

    private static bool IsExcludedFromBuild(XElement clCompile, string selectedConfigKey)
    {
        foreach (var elem in clCompile.Elements().Where(e => e.Name.LocalName == "ExcludedFromBuild"))
        {
            if (!elem.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) continue;
            var cond = elem.Attribute("Condition")?.Value;
            if (string.IsNullOrWhiteSpace(cond)
                || cond.Contains(selectedConfigKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsBetterCandidate(VcxprojFileEntry candidate, VcxprojFileEntry existing)
    {
        if (candidate.IsTestProject != existing.IsTestProject)
            return !candidate.IsTestProject;
        var candidateScore = candidate.Defines.Count + candidate.IncludeDirectories.Count;
        var existingScore = existing.Defines.Count + existing.IncludeDirectories.Count;
        if (candidateScore != existingScore)
            return candidateScore > existingScore;
        return StringComparer.OrdinalIgnoreCase.Compare(candidate.ProjectRelativePath, existing.ProjectRelativePath) < 0;
    }

    private static bool IsTestProjectPath(string relativePath)
    {
        var segments = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            var name = Path.GetFileNameWithoutExtension(seg);
            if (TestSegmentNames.Contains(name)) return true;
            foreach (var part in name.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (TestSegmentNames.Contains(part)) return true;
            }
        }
        return false;
    }

    private static string? ExpandMsBuildVars(string raw, Dictionary<string, string> vars, ref bool hasUnexpanded)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.StartsWith("%(", StringComparison.Ordinal)) return null;

        var expanded = MsBuildVarRegex().Replace(trimmed, match =>
        {
            var varName = match.Value[2..^1];
            return vars.TryGetValue(varName, out var replacement) ? replacement : match.Value;
        });

        if (expanded.Contains("$(", StringComparison.Ordinal) || expanded.Contains("%(", StringComparison.Ordinal))
        {
            hasUnexpanded = true;
            return null;
        }
        return expanded;
    }

    private static IEnumerable<string> SplitSemicolon(string raw) =>
        raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? MapCppStandard(string? value) => value?.ToLowerInvariant() switch
    {
        "stdcpp14" => "-std=c++14",
        "stdcpp17" => "-std=c++17",
        "stdcpp20" => "-std=c++20",
        "stdcpplatest" => "-std=c++23",
        _ => null
    };

    private static string? MapCStandard(string? value) => value?.ToLowerInvariant() switch
    {
        "stdc11" => "-std=c11",
        "stdc17" => "-std=c17",
        _ => null
    };

    private static string EnsureTrailingSeparator(string dir) =>
        dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
}
