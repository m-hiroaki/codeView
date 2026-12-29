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
        "-c", "core.askPass=",
        "-c", "core.sshCommand=ssh -o BatchMode=yes"
    ];

    internal static ProcessStartInfo BuildStartInfo(GitFetchProcessRequest request, string disabledHooksPath)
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

        foreach (var globalArg in FetchGlobalSafetyArguments)
            startInfo.ArgumentList.Add(globalArg);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"core.hooksPath={disabledHooksPath}");
        foreach (var arg in request.Arguments)
            startInfo.ArgumentList.Add(arg);

        foreach (var stripped in GitProcessRunner.StrippedEnvironmentVariables)
            startInfo.Environment.Remove(stripped);
        startInfo.Environment.Remove("GIT_OPTIONAL_LOCKS");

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

            var startInfo = BuildStartInfo(request, disabledHooksPath);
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
