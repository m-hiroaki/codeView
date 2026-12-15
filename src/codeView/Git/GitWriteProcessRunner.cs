using System.Diagnostics;
using System.Text;

namespace CodeView.Git;

internal interface IGitWriteProcessRunner
{
    Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning);
}

internal sealed class GitWriteProcessRunner(
    TimeProvider? timeProvider = null,
    bool? isWindows = null,
    string? windowsSentinelPath = null) : IGitWriteProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();
    private readonly string? _windowsSentinelPath = windowsSentinelPath;

    // Deliberately omits --no-optional-locks (and GIT_OPTIONAL_LOCKS=0):
    // local branch switching mutates .git/HEAD and the index.
    internal static readonly string[] WriteGlobalSafetyArguments =
    [
        "--literal-pathspecs",
        "-c", "core.quotepath=false",
        "-c", "core.fsmonitor=false",
        "-c", "diff.external=",
        "-c", "diff.textconv=",
        "-c", "gc.auto=0",
        "-c", "credential.helper="
    ];

    internal static ProcessStartInfo BuildStartInfo(GitWriteProcessRequest request, string disabledHooksPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(disabledHooksPath);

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

        foreach (var globalArg in WriteGlobalSafetyArguments)
            startInfo.ArgumentList.Add(globalArg);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"core.hooksPath={disabledHooksPath}");
        foreach (var arg in request.Arguments)
            startInfo.ArgumentList.Add(arg);

        foreach (var stripped in GitProcessRunner.StrippedEnvironmentVariables)
            startInfo.Environment.Remove(stripped);
        startInfo.Environment.Remove("GIT_OPTIONAL_LOCKS");

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["LC_ALL"] = "C";

        return startInfo;
    }

    internal static string ResolveDefaultWindowsSentinelPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "codeView", "git-no-hooks");
    }

    internal static bool TryAcquireDisabledHooksHandle(
        bool isWindows,
        string? windowsSentinelPath,
        out string disabledHooksPath,
        out FileStream? lockHandle)
    {
        lockHandle = null;
        if (!isWindows)
        {
            disabledHooksPath = "/dev/null";
            try
            {
                var info = new FileInfo(disabledHooksPath);
                if (info.LinkTarget is not null || Directory.Exists(disabledHooksPath))
                {
                    disabledHooksPath = "";
                    return false;
                }
                return info.Exists;
            }
            catch (Exception)
            {
                disabledHooksPath = "";
                return false;
            }
        }

        disabledHooksPath = "";
        var sentinelPath = string.IsNullOrWhiteSpace(windowsSentinelPath)
            ? ResolveDefaultWindowsSentinelPath()
            : Path.GetFullPath(windowsSentinelPath);

        try
        {
            var parent = Path.GetDirectoryName(sentinelPath);
            if (string.IsNullOrWhiteSpace(parent))
                return false;

            Directory.CreateDirectory(parent);
            var parentInfo = new DirectoryInfo(parent);
            if (!parentInfo.Exists || (parentInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            if (Directory.Exists(sentinelPath))
                return false;

            var existingInfo = new FileInfo(sentinelPath);
            if (existingInfo.Exists && (existingInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            // Open without FileShare.Write and without FileShare.Delete so no external process
            // can delete, rename, replace, or write into the sentinel file or replace its parent.
            // Because the target is a regular 0-byte file, creating "<hooksPath>/post-checkout"
            // fails at the OS filesystem level (ENOTDIR / ERROR_PATH_NOT_FOUND).
            var stream = new FileStream(
                sentinelPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read);

            var afterOpenParentInfo = new DirectoryInfo(parent);
            if (!afterOpenParentInfo.Exists || (afterOpenParentInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                stream.Dispose();
                return false;
            }

            var afterOpenInfo = new FileInfo(sentinelPath);
            if ((afterOpenInfo.Attributes & FileAttributes.ReparsePoint) != 0
                || Directory.Exists(sentinelPath))
            {
                stream.Dispose();
                return false;
            }

            if (stream.Length != 0)
                stream.SetLength(0);

            disabledHooksPath = sentinelPath;
            lockHandle = stream;
            return true;
        }
        catch (Exception)
        {
            lockHandle?.Dispose();
            lockHandle = null;
            disabledHooksPath = "";
            return false;
        }
    }

    public async Task<GitWriteProcessResult> RunAsync(GitWriteProcessRequest request, Action? onSlowRunning)
    {
        ArgumentNullException.ThrowIfNull(request);

        FileStream? lockHandle = null;
        try
        {
            if (!TryAcquireDisabledHooksHandle(_isWindows, _windowsSentinelPath, out var disabledHooksPath, out lockHandle))
                return new GitWriteProcessResult(GitWriteProcessExitKind.HooksPathPreparationFailed, -1, "", "", SlowNotificationTriggered: false);

            var startInfo = BuildStartInfo(request, disabledHooksPath);
            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    return new GitWriteProcessResult(GitWriteProcessExitKind.LaunchFailed, -1, "", "", SlowNotificationTriggered: false);
            }
            catch (Exception)
            {
                return new GitWriteProcessResult(GitWriteProcessExitKind.LaunchFailed, -1, "", "", SlowNotificationTriggered: false);
            }

            // Once started, NEVER kill or cancel this write process.
            var slowTriggered = 0;
            using var slowTimer = request.SlowNotificationThreshold > TimeSpan.Zero
                ? _timeProvider.CreateTimer(_ =>
                {
                    if (Interlocked.Exchange(ref slowTriggered, 1) == 0)
                    {
                        try { onSlowRunning?.Invoke(); }
                        catch (Exception) { }
                    }
                }, state: null, dueTime: request.SlowNotificationThreshold, period: Timeout.InfiniteTimeSpan)
                : null;

            var stdoutTask = DrainToEofBoundedAsync(process.StandardOutput.BaseStream, request.MaxStdoutBytes);
            var stderrTask = DrainToEofBoundedAsync(process.StandardError.BaseStream, request.MaxStderrBytes);

            await Task.WhenAll(process.WaitForExitAsync(), stdoutTask, stderrTask).ConfigureAwait(false);

            var stdout = stdoutTask.Result.Length == 0 ? "" : Utf8.GetString(stdoutTask.Result);
            var stderr = stderrTask.Result.Length == 0 ? "" : Utf8.GetString(stderrTask.Result);
            var exitCode = SafeExitCode(process);

            return new GitWriteProcessResult(
                GitWriteProcessExitKind.Exited,
                exitCode,
                stdout,
                stderr,
                SlowNotificationTriggered: Volatile.Read(ref slowTriggered) != 0);
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    private static async Task<byte[]> DrainToEofBoundedAsync(Stream stream, int maxBytes)
    {
        var buffer = new byte[16 * 1024];
        using var memory = new MemoryStream(Math.Min(Math.Max(maxBytes, 0), 16 * 1024));
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                    break;

                var remaining = maxBytes - (int)memory.Length;
                if (remaining > 0)
                    memory.Write(buffer, 0, Math.Min(read, remaining));
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return memory.ToArray();
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch (Exception) { return -1; }
    }
}
