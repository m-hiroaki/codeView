using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CodeView.Presentation;

internal enum FileManagerRevealResult
{
    Success,
    NotFound,
    Failed
}

/// <summary>Reveals an existing file in Windows Explorer or macOS Finder without shell parsing or executing the target.</summary>
internal static class FileManagerLauncher
{
    private const uint CoInitApartmentThreaded = 0x2;
    private const uint CoInitDisableOle1Dde = 0x4;
    private static readonly TimeSpan MacLaunchTimeout = TimeSpan.FromSeconds(5);

    internal static bool FileOrLinkExists(string? fullPath) =>
        !string.IsNullOrWhiteSpace(fullPath)
        && !fullPath.Contains('\0')
        && Path.IsPathFullyQualified(fullPath)
        && File.Exists(fullPath);

    internal static ProcessStartInfo BuildMacOpenStartInfo(string fullPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/open",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-R");
        startInfo.ArgumentList.Add(fullPath);
        return startInfo;
    }

    internal static Task<FileManagerRevealResult> RevealAsync(string? fullPath, CancellationToken cancellationToken = default) =>
        RevealAsync(fullPath, LaunchForCurrentOsAsync, cancellationToken);

    internal static async Task<FileManagerRevealResult> RevealAsync(
        string? fullPath,
        Func<string, CancellationToken, Task<bool>> osReveal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(osReveal);
        if (!FileOrLinkExists(fullPath))
            return FileManagerRevealResult.NotFound;

        try
        {
            return await osReveal(fullPath!, cancellationToken)
                ? FileManagerRevealResult.Success
                : FileManagerRevealResult.Failed;
        }
        catch (OperationCanceledException)
        {
            return FileManagerRevealResult.Failed;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException
            || (error is ExternalException && error is not SEHException))
        {
            return FileManagerRevealResult.Failed;
        }
    }

    private static Task<bool> LaunchForCurrentOsAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return RevealOnWindowsAsync(fullPath, cancellationToken);
        if (OperatingSystem.IsMacOS())
            return RevealOnMacAsync(fullPath, cancellationToken);
        return Task.FromResult(false);
    }

    private static async Task<bool> RevealOnMacAsync(string fullPath, CancellationToken cancellationToken)
    {
        using var process = Process.Start(BuildMacOpenStartInfo(fullPath));
        if (process is null)
            return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MacLaunchTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static Task<bool> RevealOnWindowsAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetResult(false);
                return;
            }

            var comInitialized = false;
            var pidl = nint.Zero;
            try
            {
                var init = CoInitializeEx(nint.Zero, CoInitApartmentThreaded | CoInitDisableOle1Dde);
                comInitialized = init >= 0;
                pidl = ILCreateFromPathW(fullPath);
                if (pidl == nint.Zero)
                {
                    completion.TrySetResult(false);
                    return;
                }

                var hr = SHOpenFolderAndSelectItems(pidl, 0, nint.Zero, 0);
                completion.TrySetResult(hr >= 0);
            }
            catch (Exception error) when (error is ExternalException && error is not SEHException)
            {
                completion.TrySetResult(false);
            }
            finally
            {
                if (pidl != nint.Zero) ILFree(pidl);
                if (comInitialized) CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "codeView-reveal-file"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILCreateFromPathW([MarshalAs(UnmanagedType.LPWStr)] string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(nint pidl);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint pidlFolder, uint cidl, nint apidl, uint dwFlags);
}
