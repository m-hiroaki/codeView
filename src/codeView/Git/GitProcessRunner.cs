using System.Diagnostics;
using System.Text;

namespace CodeView.Git;

internal interface IGitProcessRunner
{
    Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct);
    Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct);
}

internal sealed class GitProcessRunner : IGitProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    internal static readonly string[] GlobalSafetyArguments =
    [
        "--no-optional-locks",
        "--literal-pathspecs",
        "-c", "core.quotepath=false",
        "-c", "core.fsmonitor=false",
        "-c", "diff.external=",
        "-c", "diff.textconv=",
        "-c", "gc.auto=0",
        "-c", "credential.helper="
    ];

    internal static readonly string[] StrippedEnvironmentVariables =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_COMMON_DIR",
        "GIT_INDEX_FILE",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_CONFIG",
        "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG_COUNT",
        "GIT_EXTERNAL_DIFF",
        "GIT_ASKPASS",
        "SSH_ASKPASS",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "GIT_EDITOR",
        "GIT_SEQUENCE_EDITOR"
    ];

    internal static ProcessStartInfo BuildStartInfo(GitProcessRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = request.StdinBytes is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };

        foreach (var globalArg in GlobalSafetyArguments)
            startInfo.ArgumentList.Add(globalArg);
        foreach (var arg in request.Arguments)
            startInfo.ArgumentList.Add(arg);

        foreach (var stripped in StrippedEnvironmentVariables)
            startInfo.Environment.Remove(stripped);

        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["LC_ALL"] = "C";

        return startInfo;
    }

    public async Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct)
    {
        var result = await RunCoreAsync(request, ct).ConfigureAwait(false);
        var stdout = result.StdoutBytes.Length == 0 ? "" : Utf8.GetString(result.StdoutBytes);
        return new(result.ExitKind, result.ExitCode, stdout, result.Stderr);
    }

    public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct) =>
        RunCoreAsync(request, ct);

    private static async Task<GitProcessBinaryResult> RunCoreAsync(GitProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ct.IsCancellationRequested)
            return new(GitProcessExitKind.Cancelled, -1, [], "");

        var startInfo = BuildStartInfo(request);
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new(GitProcessExitKind.LaunchFailed, -1, [], "");
        }
        catch (Exception)
        {
            return new(GitProcessExitKind.LaunchFailed, -1, [], "");
        }

        using var timeoutCts = new CancellationTokenSource(request.Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var readStopCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);

        var stdoutTruncated = 0;
        var stderrTruncated = 0;

        var stdinTask = request.StdinBytes is { } stdinBytes
            ? WriteStdinAsync(process.StandardInput.BaseStream, stdinBytes, readStopCts.Token)
            : Task.CompletedTask;

        var stdoutTask = ReadBoundedAsync(
            process.StandardOutput.BaseStream,
            request.MaxStdoutBytes,
            stopOnLimit: true,
            () =>
            {
                Interlocked.Exchange(ref stdoutTruncated, 1);
                CancelAndKillTree(readStopCts, process);
            },
            readStopCts.Token);

        var stderrTask = ReadBoundedAsync(
            process.StandardError.BaseStream,
            request.MaxStderrBytes,
            stopOnLimit: false,
            () =>
            {
                Interlocked.Exchange(ref stderrTruncated, 1);
            },
            readStopCts.Token);

        var truncated = false;
        var timedOut = false;
        var cancelled = false;

        try
        {
            await Task.WhenAll(stdinTask, stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            truncated = Volatile.Read(ref stdoutTruncated) != 0;
            cancelled = ct.IsCancellationRequested;
            timedOut = !cancelled && timeoutCts.IsCancellationRequested && !truncated;
            await ObserveAndEnsureExitAsync(process, stdinTask, stdoutTask, stderrTask, cancelled || timedOut || truncated).ConfigureAwait(false);
        }

        truncated = truncated || Volatile.Read(ref stdoutTruncated) != 0;
        if (!cancelled && ct.IsCancellationRequested)
            cancelled = true;
        else if (!cancelled && !timedOut && timeoutCts.IsCancellationRequested && !truncated)
            timedOut = true;

        var stdoutBytes = GetCompletedBytes(stdoutTask);
        var stderrBytes = GetCompletedBytes(stderrTask);
        var stderr = stderrBytes.Length == 0 ? "" : Utf8.GetString(stderrBytes);

        if (cancelled)
            return new(GitProcessExitKind.Cancelled, -1, stdoutBytes, stderr);
        if (timedOut)
            return new(GitProcessExitKind.TimedOut, -1, stdoutBytes, stderr);
        if (truncated)
            return new(GitProcessExitKind.Truncated, SafeExitCode(process), stdoutBytes, stderr);

        return new(GitProcessExitKind.Exited, SafeExitCode(process), stdoutBytes, stderr);
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream stream,
        int maxBytes,
        bool stopOnLimit,
        Action onLimitExceeded,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var memory = new MemoryStream(Math.Min(maxBytes, 16 * 1024));
        var exceeded = false;
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (read == 0)
                break;

            var remaining = maxBytes - (int)memory.Length;
            if (remaining > 0)
                memory.Write(buffer, 0, Math.Min(read, remaining));

            if (read > remaining && !exceeded)
            {
                exceeded = true;
                onLimitExceeded();
                if (stopOnLimit)
                    break;
            }
        }
        return memory.ToArray();
    }

    private static async Task WriteStdinAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        try
        {
            if (bytes.Length > 0)
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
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
        finally
        {
            try { stream.Dispose(); }
            catch (Exception) { }
        }
    }

    private static async Task ObserveAndEnsureExitAsync(
        Process process,
        Task stdinTask,
        Task<byte[]> stdoutTask,
        Task<byte[]> stderrTask,
        bool killRequired)
    {
        if (killRequired)
            KillProcessTree(process);

        try
        {
            using var exitGrace = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await process.WaitForExitAsync(exitGrace.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            KillProcessTree(process);
            try { process.WaitForExit(200); }
            catch (Exception) { }
        }

        try { await stdinTask.ConfigureAwait(false); }
        catch (Exception) { }
        try { await stdoutTask.ConfigureAwait(false); }
        catch (Exception) { }
        try { await stderrTask.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static void CancelAndKillTree(CancellationTokenSource cts, Process process)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        KillProcessTree(process);
    }

    internal static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }

    private static byte[] GetCompletedBytes(Task<byte[]> task) =>
        task.IsCompletedSuccessfully ? task.Result : [];

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch (Exception) { return -1; }
    }
}
