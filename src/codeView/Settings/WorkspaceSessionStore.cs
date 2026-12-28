using System.Security.Cryptography;
using System.Text;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Navigation;

namespace CodeView.Settings;

internal sealed class WorkspaceSessionStore(string directory, TimeProvider? timeProvider = null)
{
    private const string LastSessionFileName = "last-session.json";
    private const string LockFileName = ".sessions.lock";
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);

    private readonly string _directory = SettingsStore.NormalizeSystemPath(Path.GetFullPath(directory));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal string DirectoryPath => _directory;

    public static string GetDefaultDirectory()
    {
        var baseDir = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "codeView")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codeView");
        return Path.Combine(baseDir, "sessions");
    }

    public static string ComputeWorkspaceId(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var normalized = SettingsStore.NormalizeSystemPath(TrimAllEndingDirectorySeparators(Path.GetFullPath(workspaceRoot)));
        var key = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    public async Task<LastSessionSummary?> LoadLastSessionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                EnsurePlainDirectoryIfExists();
                var lastPath = Path.Combine(_directory, LastSessionFileName);
                if (!SettingsStore.Exists(lastPath))
                    return null;

                var bytes = ReadPlainBytes(lastPath, WorkspaceSessionLimits.MaxLastSessionBytes, ct);
                if (bytes is null)
                    return null;

                var summary = WorkspaceSessionValidator.ValidateLastSession(bytes);
                if (summary is null)
                {
                    TryDeleteFile(lastPath);
                    return null;
                }

                if (!DirectoryExistsSafe(summary.WorkspaceRoot))
                {
                    AppLog.Info("Session", $"last session folder missing; cleaning up id={summary.WorkspaceId[..8]}");
                    TryDeleteFile(PathForId(summary.WorkspaceId));
                    UpdateLastSessionAfterRemoval(summary.WorkspaceId, ct);
                    return null;
                }

                var sessionPath = PathForId(summary.WorkspaceId);
                if (!SettingsStore.Exists(sessionPath))
                {
                    UpdateLastSessionAfterRemoval(summary.WorkspaceId, ct);
                    return null;
                }

                return summary;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn("Session", error, "failed to load last-session.json");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SessionLoadResult> LoadAsync(string workspaceRoot, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var workspaceId = ComputeWorkspaceId(workspaceRoot);
        var path = PathForId(workspaceId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                EnsurePlainDirectoryIfExists();
                if (!SettingsStore.Exists(path))
                    return new SessionLoadResult(SessionLoadStatus.NotFound, null, null, null);

                RejectNonPlainFile(path);
                using var stream = OpenPlainRead(path);
                if (stream.Length > WorkspaceSessionLimits.MaxSessionBytes)
                    return new(SessionLoadStatus.TooLarge, null, null, "Session file exceeds 256 KiB limit.");

                var buffer = new byte[stream.Length];
                ct.ThrowIfCancellationRequested();
                stream.ReadExactly(buffer);
                if (stream.ReadByte() != -1)
                    return new(SessionLoadStatus.IoError, null, null, "Session file changed during read.");

                return WorkspaceSessionValidator.ValidateSession(buffer, workspaceId);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException) { return new(SessionLoadStatus.NotFound, null, null, null); }
        catch (DirectoryNotFoundException) { return new(SessionLoadStatus.NotFound, null, null, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn("Session", error, "failed to load workspace session");
            return new(SessionLoadStatus.IoError, null, null, error.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> SaveAsync(
        WorkspaceSessionSnapshot snapshot,
        IReadOnlyList<string> openSources,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(openSources);

        var totalTabs = snapshot.LeftPane.Tabs.Count + snapshot.RightPane.Tabs.Count;
        if (totalTabs == 0)
        {
            await DeleteAsync(snapshot.WorkspaceRoot, ct).ConfigureAwait(false);
            return null;
        }

        var workspaceId = ComputeWorkspaceId(snapshot.WorkspaceRoot);
        var normalizedInput = snapshot with { WorkspaceId = workspaceId };
        if (!WorkspaceSessionValidator.SerializeSessionWithLimit(normalizedInput, out var json, out var contentHash, out var normalized))
        {
            AppLog.Warn("Session", "session payload could not fit within 256 KiB limit; skipping save");
            return null;
        }

        var sessionPath = PathForId(workspaceId);
        var lastPath = Path.Combine(_directory, LastSessionFileName);
        var lockPath = Path.Combine(_directory, LockFileName);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                RejectWorkspaceOrSourceCollision(snapshot.WorkspaceRoot, openSources, sessionPath, lastPath, lockPath);
                EnsurePlainDirectoryCreateIfMissing();

                await using var writeLock = await TryAcquireFileLockAsync(lockPath, ct).ConfigureAwait(false);
                if (writeLock is null)
                {
                    AppLog.Warn("Session", "could not acquire session lock within retry budget; skipping save");
                    return null;
                }

                WriteAtomic(sessionPath, ".session-", json, ct);

                var summary = new LastSessionSummary(
                    WorkspaceSessionLimits.SchemaVersion,
                    workspaceId,
                    normalized.WorkspaceRoot,
                    normalized.SavedAtUtc,
                    normalized.LeftPane.Tabs.Count + normalized.RightPane.Tabs.Count,
                    normalized.Layout.IsSplit);
                WriteAtomic(lastPath, ".last-", WorkspaceSessionValidator.SerializeLastSession(summary), ct);

                PruneSessions(protectedWorkspaceId: workspaceId, ct);
                CleanupStaleTempFiles();
                return contentHash;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn("Session", error, "failed to save workspace session");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string workspaceRoot, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var workspaceId = ComputeWorkspaceId(workspaceRoot);
        var sessionPath = PathForId(workspaceId);
        var lockPath = Path.Combine(_directory, LockFileName);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!SettingsStore.Exists(_directory))
                    return;
                SettingsStore.EnsurePlainDirectories(_directory);

                await using var writeLock = await TryAcquireFileLockAsync(lockPath, ct).ConfigureAwait(false);
                if (writeLock is null)
                    return;

                TryDeleteFile(sessionPath);
                UpdateLastSessionAfterRemoval(workspaceId, ct);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn("Session", error, "failed to delete workspace session");
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<SessionTabValidationResult> ValidateTabsForRestoreAsync(
        string workspaceRoot,
        WorkspaceSessionSnapshot snapshot,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(snapshot);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var resolvedRoot = SettingsStore.ResolveExistingLinks(TrimAllEndingDirectorySeparators(Path.GetFullPath(workspaceRoot)));
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var skipped = new List<SessionSkippedTab>();
            var totalAccepted = 0;

            var (leftTabs, leftActive) = ValidatePane(
                snapshot.LeftPane, resolvedRoot, pathComparer, skipped, ref totalAccepted, ct);
            var (rightTabs, rightActive) = ValidatePane(
                snapshot.RightPane, resolvedRoot, pathComparer, skipped, ref totalAccepted, ct);

            return new SessionTabValidationResult(leftTabs, leftActive, rightTabs, rightActive, skipped);
        }, ct);
    }

    private static (List<(SessionTabSnapshot Tab, SourcePath ResolvedPath)> Valid, int ActiveIndex) ValidatePane(
        SessionPaneSnapshot pane,
        string resolvedRoot,
        StringComparer pathComparer,
        List<SessionSkippedTab> skipped,
        ref int totalAccepted,
        CancellationToken ct)
    {
        var valid = new List<(SessionTabSnapshot Tab, SourcePath ResolvedPath)>(pane.Tabs.Count);
        var seen = new HashSet<string>(pathComparer);
        var newActiveIndex = 0;
        var activeAssigned = false;

        for (var i = 0; i < pane.Tabs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var tab = pane.Tabs[i];
            if (totalAccepted >= WorkspaceSessionLimits.MaxTabsPerWorkspace)
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.TabLimitExceeded));
                continue;
            }
            if (!WorkspaceSessionValidator.IsValidRelativePath(tab.RelativePath))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.InvalidPath));
                continue;
            }

            var candidate = Path.GetFullPath(Path.Combine(resolvedRoot, tab.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!LspFilePath.IsWithin(resolvedRoot, candidate))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.OutsideWorkspace));
                continue;
            }

            if (!SettingsStore.Exists(candidate))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.NotFound));
                continue;
            }

            string resolvedFile;
            try
            {
                resolvedFile = SettingsStore.ResolveExistingLinks(candidate);
            }
            catch (IOException)
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.BrokenLink));
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.NotFound));
                continue;
            }

            if (!LspFilePath.IsWithin(resolvedRoot, resolvedFile))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.OutsideWorkspace));
                continue;
            }

            if (!SettingsStore.Exists(resolvedFile))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.BrokenLink));
                continue;
            }

            try
            {
                var attrs = File.GetAttributes(resolvedFile);
                if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                {
                    skipped.Add(new(tab.RelativePath, SessionSkipReason.NotRegularFile));
                    continue;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.NotFound));
                continue;
            }

            if (!seen.Add(resolvedFile))
            {
                skipped.Add(new(tab.RelativePath, SessionSkipReason.DuplicateInPane));
                continue;
            }

            if (i == pane.ActiveTabIndex)
            {
                newActiveIndex = valid.Count;
                activeAssigned = true;
            }

            valid.Add((tab, SourcePath.Create(candidate, resolvedRoot)));
            totalAccepted++;
        }

        if (!activeAssigned)
            newActiveIndex = valid.Count == 0 ? 0 : Math.Clamp(pane.ActiveTabIndex, 0, valid.Count - 1);

        return (valid, newActiveIndex);
    }

    private void PruneSessions(string protectedWorkspaceId, CancellationToken ct)
    {
        var entries = new List<(string FilePath, string WorkspaceId, string? WorkspaceRoot, DateTimeOffset SavedAtUtc)>();
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (string.Equals(name, LastSessionFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var id = Path.GetFileNameWithoutExtension(name);
            if (!WorkspaceSessionValidator.IsValidWorkspaceId(id))
                continue;

            if (string.Equals(id, protectedWorkspaceId, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var bytes = ReadPlainBytes(file, WorkspaceSessionLimits.MaxSessionBytes, ct);
                if (bytes is null)
                {
                    TryDeleteFile(file);
                    continue;
                }
                var loaded = WorkspaceSessionValidator.ValidateSession(bytes, id);
                if (loaded.Status != SessionLoadStatus.Loaded || loaded.Snapshot is null)
                {
                    if (loaded.Status == SessionLoadStatus.Corrupt || loaded.Status == SessionLoadStatus.TooLarge)
                        TryDeleteFile(file);
                    continue;
                }

                if (!DirectoryExistsSafe(loaded.Snapshot.WorkspaceRoot))
                {
                    TryDeleteFile(file);
                    continue;
                }

                entries.Add((file, loaded.Snapshot.WorkspaceId, loaded.Snapshot.WorkspaceRoot, loaded.Snapshot.SavedAtUtc));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLog.Warn("Session", error, "failed to inspect session during prune");
            }
        }

        var maxOther = Math.Max(0, WorkspaceSessionLimits.MaxWorkspaces - 1);
        if (entries.Count <= maxOther)
            return;

        entries.Sort(static (a, b) => b.SavedAtUtc.CompareTo(a.SavedAtUtc));
        for (var i = maxOther; i < entries.Count; i++)
            TryDeleteFile(entries[i].FilePath);
    }

    private void UpdateLastSessionAfterRemoval(string removedWorkspaceId, CancellationToken ct)
    {
        var lastPath = Path.Combine(_directory, LastSessionFileName);
        if (!SettingsStore.Exists(lastPath))
            return;

        var lastBytes = ReadPlainBytes(lastPath, WorkspaceSessionLimits.MaxLastSessionBytes, ct);
        var currentLast = lastBytes is null ? null : WorkspaceSessionValidator.ValidateLastSession(lastBytes);
        if (currentLast is not null
            && !string.Equals(currentLast.WorkspaceId, removedWorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        LastSessionSummary? newest = null;
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (string.Equals(name, LastSessionFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var id = Path.GetFileNameWithoutExtension(name);
            if (!WorkspaceSessionValidator.IsValidWorkspaceId(id)
                || string.Equals(id, removedWorkspaceId, StringComparison.OrdinalIgnoreCase))
                continue;

            var bytes = ReadPlainBytes(file, WorkspaceSessionLimits.MaxSessionBytes, ct);
            if (bytes is null) continue;
            var loaded = WorkspaceSessionValidator.ValidateSession(bytes, id);
            if (loaded.Status != SessionLoadStatus.Loaded || loaded.Snapshot is not { } snap)
                continue;
            if (!DirectoryExistsSafe(snap.WorkspaceRoot))
            {
                TryDeleteFile(file);
                continue;
            }
            var tabCount = snap.LeftPane.Tabs.Count + snap.RightPane.Tabs.Count;
            if (tabCount == 0) continue;

            if (newest is null || snap.SavedAtUtc > newest.SavedAtUtc)
            {
                newest = new(
                    WorkspaceSessionLimits.SchemaVersion,
                    snap.WorkspaceId,
                    snap.WorkspaceRoot,
                    snap.SavedAtUtc,
                    tabCount,
                    snap.Layout.IsSplit);
            }
        }

        if (newest is null)
            TryDeleteFile(lastPath);
        else
            WriteAtomic(lastPath, ".last-", WorkspaceSessionValidator.SerializeLastSession(newest), ct);
    }

    private void CleanupStaleTempFiles()
    {
        var cutoff = _timeProvider.GetUtcNow() - StaleTempAge;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*.tmp"))
            {
                try
                {
                    if (new FileInfo(file).LastWriteTimeUtc < cutoff.UtcDateTime)
                        File.Delete(file);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void WriteAtomic(string destinationPath, string tempPrefix, byte[] json, CancellationToken ct)
    {
        SettingsStore.EnsurePlainDirectories(_directory);
        if (SettingsStore.Exists(destinationPath))
            RejectNonPlainFile(destinationPath);

        var tempPath = Path.Combine(_directory, tempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
                TryDeleteFile(tempPath);
        }
    }

    private async Task<FileStream?> TryAcquireFileLockAsync(string lockPath, CancellationToken ct)
    {
        for (var attempt = 0; attempt < WorkspaceSessionLimits.LockRetryCount; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                SettingsStore.EnsurePlainDirectories(_directory);
                if (SettingsStore.Exists(lockPath))
                    RejectNonPlainFile(lockPath);

                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    if (!SourceAccess.HasSingleLink(stream.SafeFileHandle))
                        throw new InvalidDataException("セッションロックファイルに複数のリンクがあります。");
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch (IOException) when (attempt + 1 < WorkspaceSessionLimits.LockRetryCount)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.LockRetryDelayMs), _timeProvider, ct)
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                return null;
            }
        }
        return null;
    }

    private void RejectWorkspaceOrSourceCollision(
        string workspaceRoot,
        IReadOnlyList<string> openSources,
        string sessionPath,
        string lastPath,
        string lockPath)
    {
        var resolvedDir = SettingsStore.ResolveExistingLinks(_directory);
        var resolvedRoot = SettingsStore.ResolveExistingLinks(TrimAllEndingDirectorySeparators(Path.GetFullPath(workspaceRoot)));
        if (LspFilePath.IsWithin(resolvedRoot, resolvedDir))
            throw new IOException("セッション保存先が作業フォルダ配下に含まれます。");

        var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var source in openSources)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            var resolvedSource = SettingsStore.ResolveExistingLinks(source);
            if (string.Equals(resolvedSource, sessionPath, comparer)
                || string.Equals(resolvedSource, lastPath, comparer)
                || string.Equals(resolvedSource, lockPath, comparer))
            {
                throw new IOException("セッション保存先が開いているソースファイルと衝突します。");
            }
        }
    }

    private void EnsurePlainDirectoryIfExists()
    {
        if (SettingsStore.Exists(_directory))
            SettingsStore.EnsurePlainDirectories(_directory);
    }

    private void EnsurePlainDirectoryCreateIfMissing()
    {
        SettingsStore.EnsurePlainDirectories(_directory);
        Directory.CreateDirectory(_directory);
        SettingsStore.EnsurePlainDirectories(_directory);
    }

    private static byte[]? ReadPlainBytes(string file, int maxBytes, CancellationToken ct)
    {
        try
        {
            RejectNonPlainFile(file);
            using var stream = OpenPlainRead(file);
            if (stream.Length > maxBytes)
                return null;
            var bytes = new byte[stream.Length];
            ct.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                return null;
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (InvalidDataException) { return null; }
    }

    private static FileStream OpenPlainRead(string file)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!SourceAccess.HasSingleLink(stream.SafeFileHandle))
                throw new InvalidDataException("セッションファイルに複数のリンクがあります。");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void RejectNonPlainFile(string file)
    {
        if (new FileInfo(file).LinkTarget is not null)
            throw new IOException("セッションファイルにリンクは使えません。");
        if (SettingsStore.Exists(file)
            && (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException("通常のセッションファイルではありません。");
        }
    }

    private static bool DirectoryExistsSafe(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.Directory) != 0 && (attrs & FileAttributes.Device) == 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string PathForId(string workspaceId) => Path.Combine(_directory, workspaceId.ToUpperInvariant() + ".json");

    private static string TrimAllEndingDirectorySeparators(string path)
    {
        var current = path;
        while (true)
        {
            var next = Path.TrimEndingDirectorySeparator(current);
            if (string.Equals(next, current, StringComparison.Ordinal)) return current;
            current = next;
        }
    }
}
