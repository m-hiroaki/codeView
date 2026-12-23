using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CodeView.Presentation;

internal enum DefaultTextEditorOpenResult
{
    Success,
    NotFound,
    Failed
}

/// <summary>Opens an existing file in the OS default plain-text editor without executing the target or invoking a shell.</summary>
internal static class DefaultTextEditorLauncher
{
    private const uint CoInitApartmentThreaded = 0x2;
    private const uint CoInitDisableOle1Dde = 0x4;
    private const uint AssocFlagNone = 0x0;
    private const uint AssocStrProgId = 20;
    private const uint SeeMaskClassName = 0x00000001;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShowNormal = 1;
    internal const int MaxProgIdChars = 4096;
    private static readonly TimeSpan MacLaunchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WindowsLaunchTimeout = TimeSpan.FromSeconds(10);

    internal static int ShellExecuteInfoSize => Unsafe.SizeOf<ShellExecuteInfoW>();

    internal static bool ExistingFileExists(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)
            || fullPath.Contains('\0')
            || !Path.IsPathFullyQualified(fullPath))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
                return false;

            if (info.LinkTarget is not null)
            {
                if (info.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo resolved)
                    return false;
                return resolved.Exists
                    && (resolved.Attributes & (FileAttributes.Directory | FileAttributes.Device)) == 0;
            }

            return (info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    internal static string? NormalizeProgId(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty)
            return null;

        var nullIndex = raw.IndexOf('\0');
        var slice = nullIndex >= 0 ? raw[..nullIndex] : raw;
        var trimmed = slice.Trim();
        if (trimmed.IsEmpty || trimmed.Length > MaxProgIdChars)
            return null;

        return trimmed.ToString();
    }

    internal static ProcessStartInfo BuildMacOpenStartInfo(string fullPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/open",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(fullPath);
        return startInfo;
    }

    internal static Task<DefaultTextEditorOpenResult> OpenAsync(string? fullPath, CancellationToken cancellationToken = default) =>
        OpenAsync(fullPath, LaunchForCurrentOsAsync, cancellationToken);

    internal static async Task<DefaultTextEditorOpenResult> OpenAsync(
        string? fullPath,
        Func<string, CancellationToken, Task<bool>> osOpen,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(osOpen);
        if (!ExistingFileExists(fullPath))
            return DefaultTextEditorOpenResult.NotFound;

        try
        {
            return await osOpen(fullPath!, cancellationToken)
                ? DefaultTextEditorOpenResult.Success
                : DefaultTextEditorOpenResult.Failed;
        }
        catch (OperationCanceledException)
        {
            return DefaultTextEditorOpenResult.Failed;
        }
        catch (TimeoutException)
        {
            return DefaultTextEditorOpenResult.Failed;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException
            || (error is ExternalException && error is not SEHException))
        {
            return DefaultTextEditorOpenResult.Failed;
        }
    }

    private static Task<bool> LaunchForCurrentOsAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return OpenOnWindowsAsync(fullPath, cancellationToken);
        if (OperatingSystem.IsMacOS())
            return OpenOnMacAsync(fullPath, cancellationToken);
        return Task.FromResult(false);
    }

    private static async Task<bool> OpenOnMacAsync(string fullPath, CancellationToken cancellationToken)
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
    private static async Task<bool> OpenOnWindowsAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetResult(false);
                return;
            }

            var comInitialized = false;
            var verbPtr = nint.Zero;
            var filePtr = nint.Zero;
            var classPtr = nint.Zero;
            try
            {
                var init = CoInitializeEx(nint.Zero, CoInitApartmentThreaded | CoInitDisableOle1Dde);
                comInitialized = init >= 0;

                var progId = ResolveWindowsTextEditorProgId();
                if (progId is null)
                {
                    completion.TrySetResult(false);
                    return;
                }

                verbPtr = Marshal.StringToHGlobalUni("open");
                filePtr = Marshal.StringToHGlobalUni(fullPath);
                classPtr = Marshal.StringToHGlobalUni(progId);

                var info = new ShellExecuteInfoW
                {
                    cbSize = (uint)Unsafe.SizeOf<ShellExecuteInfoW>(),
                    fMask = SeeMaskClassName | SeeMaskFlagNoUi,
                    lpVerb = verbPtr,
                    lpFile = filePtr,
                    lpClass = classPtr,
                    nShow = SwShowNormal,
                };

                completion.TrySetResult(ShellExecuteExW(ref info));
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException
                or NotSupportedException or UnauthorizedAccessException
                || (error is ExternalException && error is not SEHException))
            {
                completion.TrySetResult(false);
            }
            finally
            {
                if (classPtr != nint.Zero) Marshal.FreeHGlobal(classPtr);
                if (filePtr != nint.Zero) Marshal.FreeHGlobal(filePtr);
                if (verbPtr != nint.Zero) Marshal.FreeHGlobal(verbPtr);
                if (comInitialized) CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "codeView-open-text-editor"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            return await completion.Task.WaitAsync(WindowsLaunchTimeout, cancellationToken);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ResolveWindowsTextEditorProgId()
    {
        uint length = 0;
        var hr = AssocQueryStringW(AssocFlagNone, AssocStrProgId, ".txt", "open", null, ref length);
        if (hr < 0 || length <= 1 || length > MaxProgIdChars + 1)
            return null;

        var buffer = new char[length];
        hr = AssocQueryStringW(AssocFlagNone, AssocStrProgId, ".txt", "open", buffer, ref length);
        if (hr < 0 || length == 0)
            return null;

        var actualLength = Math.Min((int)length, buffer.Length);
        return NormalizeProgId(buffer.AsSpan(0, actualLength));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfoW
    {
        public uint cbSize;
        public uint fMask;
        public nint hwnd;
        public nint lpVerb;
        public nint lpFile;
        public nint lpParameters;
        public nint lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public nint lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shlwapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(
        uint flags,
        uint str,
        string pszAssoc,
        string? pszExtra,
        [Out] char[]? pszOut,
        ref uint pcchOut);

    [DllImport("shell32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfoW pExecInfo);
}
