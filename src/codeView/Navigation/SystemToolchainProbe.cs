using System.ComponentModel;
using System.Diagnostics;
using CodeView.Diagnostics;

namespace CodeView.Navigation;

internal sealed class SystemToolchainProbe(
    Func<string, bool>? directoryExists = null,
    Func<string, bool>? fileExists = null,
    Func<string, string?>? getEnvironmentVariable = null,
    Func<string, string, int, string?>? runProcess = null,
    Func<string, string?>? resolveLinkTarget = null,
    Func<string, IEnumerable<string>>? enumerateDirectories = null,
    bool? isMacOs = null,
    bool? isWindows = null)
{
    private const int ExternalProcessTimeoutMs = 2000;
    private readonly Func<string, bool> _dirExists = directoryExists ?? Directory.Exists;
    private readonly Func<string, bool> _fileExists = fileExists ?? File.Exists;
    private readonly Func<string, string?> _getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    private readonly Func<string, string, int, string?> _runProcess = runProcess ?? RunProcessCaptureStdout;
    private readonly Func<string, string?> _resolveLink = resolveLinkTarget ?? ResolveLinkTargetDefault;
    private readonly Func<string, IEnumerable<string>> _enumerateDirs = enumerateDirectories ?? EnumerateDirectoriesSafe;
    private readonly bool _isMacOs = isMacOs ?? OperatingSystem.IsMacOS();
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();

    private static ToolchainProbeResult? s_cached;
    private static readonly Lock s_cacheLock = new();

    internal static SystemToolchainProbe Default { get; } = new();

    internal ToolchainProbeResult Probe(bool forceRefresh = false, bool useProcessCache = true)
    {
        if (useProcessCache && !forceRefresh)
        {
            lock (s_cacheLock)
            {
                if (s_cached is { } cached) return cached;
            }
        }

        var result = _isMacOs ? ProbeMacOs()
            : _isWindows ? ProbeWindows()
            : new ToolchainProbeResult([], false, null);

        if (result.SystemIncludeFlags.Count == 0 && result.DiagnosticSummary is null)
            AppLog.Warn("Semantic.SyntheticDb", "system toolchain not detected");
        else
            AppLog.Info("Semantic.SyntheticDb", $"toolchain probed summary=\"{LogSanitizer.SanitizeSingleLine(result.DiagnosticSummary)}\" isMsvc={result.IsMsvcEnvironment} flags={result.SystemIncludeFlags.Count}");

        if (useProcessCache)
        {
            lock (s_cacheLock) { s_cached = result; }
        }
        return result;
    }

    private ToolchainProbeResult ProbeMacOs()
    {
        string[] knownSdks =
        [
            "/Library/Developer/CommandLineTools/SDKs/MacOSX.sdk",
            "/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk"
        ];

        foreach (var sdk in knownSdks)
        {
            if (_dirExists(sdk))
                return new(["-isysroot", sdk], false, $"macOS SDK: {sdk}");
        }

        if (_resolveLink("/var/db/xcode_select_link") is { Length: > 0 } selectedDir)
        {
            var candidates = new[]
            {
                Path.Combine(selectedDir, "SDKs", "MacOSX.sdk"),
                Path.Combine(selectedDir, "Platforms", "MacOSX.platform", "Developer", "SDKs", "MacOSX.sdk")
            };
            foreach (var candidate in candidates)
            {
                if (_dirExists(candidate))
                    return new(["-isysroot", candidate], false, $"macOS SDK (xcode-select): {candidate}");
            }
        }

        // Never invoke xcrun stub when neither Command Line Tools nor Xcode is installed.
        var hasRealToolchain = _fileExists("/Library/Developer/CommandLineTools/usr/bin/clang")
            || _fileExists("/Applications/Xcode.app/Contents/Developer/usr/bin/clang");
        if (hasRealToolchain)
        {
            var output = _runProcess("/usr/bin/xcrun", "--show-sdk-path", ExternalProcessTimeoutMs)?.Trim();
            if (!string.IsNullOrEmpty(output) && _dirExists(output))
                return new(["-isysroot", output], false, $"macOS SDK (xcrun): {output}");
        }

        return new([], false, null);
    }

    private ToolchainProbeResult ProbeWindows()
    {
        var flags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isMsvc = false;

        void AddSystemInclude(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0 || !seen.Add(trimmed) || !_dirExists(trimmed)) return;
            flags.Add("-isystem");
            flags.Add(trimmed);
        }

        // 1. INCLUDE environment variable
        var includeEnv = _getEnv("INCLUDE");
        if (!string.IsNullOrWhiteSpace(includeEnv))
        {
            foreach (var part in includeEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddSystemInclude(part);
                if (part.Contains("MSVC", StringComparison.OrdinalIgnoreCase)
                    || part.Contains("Windows Kits", StringComparison.OrdinalIgnoreCase))
                    isMsvc = true;
            }
        }

        // 2. vswhere.exe
        var pf86 = _getEnv("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
        var vswhere = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (_fileExists(vswhere))
        {
            var installPath = _runProcess(vswhere,
                "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath",
                ExternalProcessTimeoutMs)?.Trim();
            if (!string.IsNullOrEmpty(installPath))
            {
                var msvcRoot = Path.Combine(installPath, "VC", "Tools", "MSVC");
                var latestMsvc = LatestSubdirectory(msvcRoot);
                if (latestMsvc is not null)
                {
                    var msvcInclude = Path.Combine(latestMsvc, "include");
                    if (_dirExists(msvcInclude))
                    {
                        AddSystemInclude(msvcInclude);
                        isMsvc = true;
                    }
                }

                var kitsRoot = Path.Combine(pf86, "Windows Kits", "10", "Include");
                var latestKit = LatestSubdirectory(kitsRoot);
                if (latestKit is not null)
                {
                    AddSystemInclude(Path.Combine(latestKit, "ucrt"));
                    AddSystemInclude(Path.Combine(latestKit, "um"));
                    AddSystemInclude(Path.Combine(latestKit, "shared"));
                }
            }
        }

        // 3. MinGW / MSYS2 fallback paths
        if (flags.Count == 0)
        {
            string[] mingwPaths =
            [
                @"C:\msys64\ucrt64\include",
                @"C:\msys64\mingw64\include",
                @"C:\mingw64\include"
            ];
            foreach (var dir in mingwPaths)
                AddSystemInclude(dir);
        }

        return new(flags, isMsvc, flags.Count > 0 ? $"Windows includes: {flags.Count / 2}" : null);
    }

    private string? LatestSubdirectory(string parent)
    {
        if (!_dirExists(parent)) return null;
        return _enumerateDirs(parent)
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string path)
    {
        try { return Directory.EnumerateDirectories(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string? ResolveLinkTargetDefault(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.LinkTarget is not null
                ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? RunProcessCaptureStdout(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (!process.Start()) return null;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { }
                return null;
            }
            return process.ExitCode == 0 ? outputTask.GetAwaiter().GetResult() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
