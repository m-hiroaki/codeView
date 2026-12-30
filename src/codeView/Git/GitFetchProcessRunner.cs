using System.Diagnostics;
using System.Text;

namespace CodeView.Git;

internal interface IGitFetchProcessRunner
{
    Task<GitFetchProcessResult> RunAsync(GitFetchProcessRequest request, CancellationToken ct);
}

internal sealed class GitFetchProcessRunner(
    bool? isWindows = null,
    string? windowsSentinelPath = null) : IGitFetchProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();
    private readonly string? _windowsSentinelPath = windowsSentinelPath;

    // Deliberately omits --no-optional-locks / GIT_OPTIONAL_LOCKS=0 (fetch updates refs/remotes/* and FETCH_HEAD)
    // and omits -c credential.helper= (validated OS keyring helpers remain allowed).
    // Git 2.23-2.29 harmlessly ignore unknown -c maintenance.auto=false / fetch.writeCommitGraph=false.
    internal static readonly string[] FetchGlobalSafetyArguments =
    [
        "--literal-pathspecs",
        "-c", "core.quotepath=false",
        "-c", "core.fsmonitor=false",
        "-c", "gc.auto=0",
        "-c", "maintenance.auto=false",
        "-c", "fetch.writeCommitGraph=false",
        "-c", "core.askPass="
    ];

    internal static IReadOnlyList<string> BuildTrustedDirectories(
        bool isWindows,
        string executablePath,
        string? trustedExecPath,
        Func<string, bool>? directoryExists = null)
    {
        var dirExists = directoryExists ?? Directory.Exists;
        var seen = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var result = new List<string>();

        void AddIfValid(string? dir, bool checkExists = true)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var trimmed = dir.Trim();
            if (!Path.IsPathRooted(trimmed))
                return;
            if (checkExists && !SafeDirectoryExists(dirExists, trimmed))
                return;
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        // 1. Validated git --exec-path (highest priority so git-core built-ins resolve cleanly).
        AddIfValid(trustedExecPath, checkExists: true);

        // 2. Parent directory of the resolved git executable.
        if (!string.IsNullOrWhiteSpace(executablePath) && Path.IsPathRooted(executablePath))
            AddIfValid(Path.GetDirectoryName(executablePath), checkExists: true);

        if (isWindows)
        {
            var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            AddIfValid(systemDir, checkExists: true);
            if (!string.IsNullOrWhiteSpace(systemDir))
                AddIfValid(Path.Combine(systemDir, "OpenSSH"), checkExists: true);

            // Derive Git-for-Windows companion directories from the resolved git.exe root.
            if (TryFindWindowsGitRoot(executablePath) is { } gitRoot)
            {
                AddIfValid(Path.Combine(gitRoot, "mingw64", "bin"), checkExists: true);
                AddIfValid(Path.Combine(gitRoot, "mingw64", "libexec", "git-core"), checkExists: true);
                AddIfValid(Path.Combine(gitRoot, "usr", "bin"), checkExists: true);
                AddIfValid(Path.Combine(gitRoot, "cmd"), checkExists: true);
            }
        }
        else
        {
            AddIfValid("/usr/bin", checkExists: true);
            AddIfValid("/bin", checkExists: true);
            AddIfValid("/usr/local/share/gcm-core", checkExists: true);
        }

        return result;
    }

    internal static string BuildTrustedPath(
        bool isWindows,
        string executablePath,
        string? trustedExecPath,
        Func<string, bool>? directoryExists = null)
    {
        var dirs = BuildTrustedDirectories(isWindows, executablePath, trustedExecPath, directoryExists);
        var separator = isWindows ? ";" : ":";
        return dirs.Count > 0
            ? string.Join(separator, dirs)
            : isWindows
                ? Environment.GetFolderPath(Environment.SpecialFolder.System)
                : "/usr/bin:/bin";
    }

    internal static string BuildTrustedSshCommand(
        bool isWindows,
        string executablePath,
        Func<string, bool>? fileExists = null)
    {
        var exists = fileExists ?? File.Exists;
        string sshPath;
        if (isWindows)
        {
            var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var systemOpenSsh = !string.IsNullOrWhiteSpace(systemDir)
                ? Path.Combine(systemDir, "OpenSSH", "ssh.exe")
                : null;
            var gitBundledSsh = TryFindWindowsGitRoot(executablePath) is { } gitRoot
                ? Path.Combine(gitRoot, "usr", "bin", "ssh.exe")
                : null;

            if (systemOpenSsh is not null && SafeFileExists(exists, systemOpenSsh))
                sshPath = systemOpenSsh;
            else if (gitBundledSsh is not null && SafeFileExists(exists, gitBundledSsh))
                sshPath = gitBundledSsh;
            else
                sshPath = "ssh.exe";
        }
        else
        {
            sshPath = "/usr/bin/ssh";
        }

        var nullConfig = isWindows ? "NUL" : "/dev/null";
        var quotedSsh = sshPath.Contains(' ') ? $"\"{sshPath}\"" : sshPath;
        return $"{quotedSsh} -F {nullConfig} -o BatchMode=yes -o ProxyCommand=none -o ProxyJump=none -o PermitLocalCommand=no";
    }

    private static string? TryFindWindowsGitRoot(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;
        var dir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(dir))
            return null;

        var leaf = Path.GetFileName(dir);
        if (leaf.Equals("cmd", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("bin", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                if (Path.GetFileName(parent).Equals("mingw64", StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(parent) ?? parent;
                return parent;
            }
        }

        return dir;
    }

    private static bool SafeFileExists(Func<string, bool> fileExists, string path)
    {
        try { return fileExists(path); }
        catch (Exception) { return false; }
    }

    private static bool SafeDirectoryExists(Func<string, bool> dirExists, string path)
    {
        try { return dirExists(path); }
        catch (Exception) { return false; }
    }

    internal static ProcessStartInfo BuildStartInfo(
        GitFetchProcessRequest request,
        string disabledHooksPath,
        bool? isWindows = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(disabledHooksPath);

        var windows = isWindows ?? OperatingSystem.IsWindows();
        var trustedSshCommand = BuildTrustedSshCommand(windows, request.ExecutablePath, fileExists);
        var trustedPath = BuildTrustedPath(windows, request.ExecutablePath, request.TrustedExecPath, directoryExists);

        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };

        foreach (var globalArg in FetchGlobalSafetyArguments)
            startInfo.ArgumentList.Add(globalArg);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"core.sshCommand={trustedSshCommand}");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"core.hooksPath={disabledHooksPath}");
        foreach (var arg in request.Arguments)
            startInfo.ArgumentList.Add(arg);

        foreach (var stripped in GitProcessRunner.StrippedEnvironmentVariables)
            startInfo.Environment.Remove(stripped);
        startInfo.Environment.Remove("GIT_OPTIONAL_LOCKS");
        startInfo.Environment.Remove("GIT_EXEC_PATH");

        if (!string.IsNullOrWhiteSpace(request.TrustedExecPath) && Path.IsPathRooted(request.TrustedExecPath))
            startInfo.Environment["GIT_EXEC_PATH"] = request.TrustedExecPath;

        startInfo.Environment["PATH"] = trustedPath;
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = "https:http:ssh:file";
        startInfo.Environment["LC_ALL"] = "C";

        return startInfo;
    }

    public async Task<GitFetchProcessResult> RunAsync(GitFetchProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ct.IsCancellationRequested)
            return new GitFetchProcessResult(GitFetchProcessExitKind.Cancelled, -1, "", "");

        FileStream? lockHandle = null;
        try
        {
            if (!GitWriteProcessRunner.TryAcquireDisabledHooksHandle(_isWindows, _windowsSentinelPath, out var disabledHooksPath, out lockHandle))
                return new GitFetchProcessResult(GitFetchProcessExitKind.HooksPathPreparationFailed, -1, "", "");

            var startInfo = BuildStartInfo(request, disabledHooksPath, _isWindows);
            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    return new GitFetchProcessResult(GitFetchProcessExitKind.LaunchFailed, -1, "", "");
            }
            catch (Exception)
            {
                return new GitFetchProcessResult(GitFetchProcessExitKind.LaunchFailed, -1, "", "");
            }

            using var timeoutCts = new CancellationTokenSource(request.Timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var stdoutTruncated = 0;
            var stderrTruncated = 0;

            // Drain both streams to EOF even after the retention cap so progress output never blocks or fails exit-0 fetches.
            var stdoutTask = DrainToEofBoundedAsync(
                process.StandardOutput.BaseStream,
                request.MaxStdoutBytes,
                () => Interlocked.Exchange(ref stdoutTruncated, 1),
                linkedCts.Token);
            var stderrTask = DrainToEofBoundedAsync(
                process.StandardError.BaseStream,
                request.MaxStderrBytes,
                () => Interlocked.Exchange(ref stderrTruncated, 1),
                linkedCts.Token);

            var cancelled = false;
            var timedOut = false;

            try
            {
                await Task.WhenAll(process.WaitForExitAsync(linkedCts.Token), stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = ct.IsCancellationRequested;
                timedOut = !cancelled && timeoutCts.IsCancellationRequested;
            }
            finally
            {
                if (!cancelled && ct.IsCancellationRequested)
                    cancelled = true;
                else if (!cancelled && !timedOut && timeoutCts.IsCancellationRequested)
                    timedOut = true;

                await ObserveAndEnsureExitAsync(process, stdoutTask, stderrTask, cancelled || timedOut).ConfigureAwait(false);
            }

            var stdoutBytes = GetCompletedBytes(stdoutTask);
            var stderrBytes = GetCompletedBytes(stderrTask);
            var stdout = stdoutBytes.Length == 0 ? "" : Utf8.GetString(stdoutBytes);
            var stderr = stderrBytes.Length == 0 ? "" : Utf8.GetString(stderrBytes);
            var outTruncated = Volatile.Read(ref stdoutTruncated) != 0;
            var errTruncated = Volatile.Read(ref stderrTruncated) != 0;

            if (cancelled)
                return new GitFetchProcessResult(GitFetchProcessExitKind.Cancelled, -1, stdout, stderr, outTruncated, errTruncated);
            if (timedOut)
                return new GitFetchProcessResult(GitFetchProcessExitKind.TimedOut, -1, stdout, stderr, outTruncated, errTruncated);

            return new GitFetchProcessResult(GitFetchProcessExitKind.Exited, SafeExitCode(process), stdout, stderr, outTruncated, errTruncated);
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    private static async Task<byte[]> DrainToEofBoundedAsync(
        Stream stream,
        int maxBytes,
        Action onLimitExceeded,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var memory = new MemoryStream(Math.Min(Math.Max(maxBytes, 0), 16 * 1024));
        var exceeded = false;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                var remaining = maxBytes - (int)memory.Length;
                if (remaining > 0)
                    memory.Write(buffer, 0, Math.Min(read, remaining));

                if (read > remaining && !exceeded)
                {
                    exceeded = true;
                    onLimitExceeded();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return memory.ToArray();
    }

    private static async Task ObserveAndEnsureExitAsync(
        Process process,
        Task<byte[]> stdoutTask,
        Task<byte[]> stderrTask,
        bool killRequired)
    {
        if (killRequired)
            GitProcessRunner.KillProcessTree(process);

        try
        {
            using var exitGrace = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await process.WaitForExitAsync(exitGrace.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            GitProcessRunner.KillProcessTree(process);
            try { process.WaitForExit(200); }
            catch (Exception) { }
        }

        try { await stdoutTask.ConfigureAwait(false); }
        catch (Exception) { }
        try { await stderrTask.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static byte[] GetCompletedBytes(Task<byte[]> task) =>
        task.IsCompletedSuccessfully ? task.Result : [];

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch (Exception) { return -1; }
    }
}
