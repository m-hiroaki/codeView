using CodeView.Contracts;

namespace CodeView.Git;

internal sealed class GitClient
{
    private readonly GitExecutableResolver _resolver;
    private readonly IGitProcessRunner _runner;
    private readonly IGitWriteProcessRunner _writeRunner;
    private readonly IGitFetchProcessRunner _fetchRunner;
    private readonly GitBranchSwitchGuard _switchGuard;
    private readonly GitRemoteFetchGuard _fetchGuard;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string, bool> _isPathInsideRepo;
    private readonly Func<string, bool> _hasGitMarker;
    private volatile bool _unsupportedGitVersion;
    private (string Executable, GitVersionInfo Version)? _cachedGitVersion;

    public GitClient(
        GitExecutableResolver? resolver = null,
        IGitProcessRunner? runner = null,
        TimeProvider? timeProvider = null,
        Func<string, string, bool>? isPathInsideRepo = null,
        Func<string, bool>? hasGitMarker = null,
        IGitWriteProcessRunner? writeRunner = null,
        GitBranchSwitchGuard? switchGuard = null,
        IGitFetchProcessRunner? fetchRunner = null,
        GitRemoteFetchGuard? fetchGuard = null)
    {
        _resolver = resolver ?? new GitExecutableResolver();
        _runner = runner ?? new GitProcessRunner();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _writeRunner = writeRunner ?? new GitWriteProcessRunner(_timeProvider);
        _fetchRunner = fetchRunner ?? new GitFetchProcessRunner();
        _switchGuard = switchGuard ?? new GitBranchSwitchGuard(_runner);
        _fetchGuard = fetchGuard ?? new GitRemoteFetchGuard(_runner);
        _isPathInsideRepo = isPathInsideRepo ?? DefaultIsPathInsideRepo;
        _hasGitMarker = hasGitMarker ?? (runner is null ? HasGitMarkerInAncestors : static _ => true);
    }

    public async Task<GitWorkspaceSnapshot> FetchWorkspaceSnapshotAsync(
        long workspaceEpoch,
        SourcePath workspacePath,
        CancellationToken ct,
        long contentEpoch = 0)
    {
        ArgumentNullException.ThrowIfNull(workspacePath);
        ct.ThrowIfCancellationRequested();

        if (!_hasGitMarker(workspacePath.FullPath))
            return GitWorkspaceSnapshot.NotAvailable(workspaceEpoch, contentEpoch);

        var executable = _resolver.Resolve();
        if (executable is null)
            return GitWorkspaceSnapshot.NotAvailable(workspaceEpoch, contentEpoch);

        if (_unsupportedGitVersion)
            return GitWorkspaceSnapshot.Failed(workspaceEpoch, contentEpoch: contentEpoch);

        var (repoState, repo) = await ProbeRepositoryAsync(executable, workspacePath.FullPath, ct).ConfigureAwait(false);
        if (repoState != GitFetchState.Complete || repo is null)
        {
            return repoState == GitFetchState.NotAvailable
                ? GitWorkspaceSnapshot.NotAvailable(workspaceEpoch, contentEpoch)
                : GitWorkspaceSnapshot.Failed(workspaceEpoch, repo, contentEpoch);
        }

        var statusResult = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["status", "--porcelain=v1", "-z", "-unormal"],
                GitLimits.StatusTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (statusResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(statusResult))
        {
            _unsupportedGitVersion = true;
            return GitWorkspaceSnapshot.Failed(workspaceEpoch, repo, contentEpoch);
        }

        if (statusResult.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed
            || IsDubiousOwnership(statusResult.Stderr)
            || (statusResult.ExitKind == GitProcessExitKind.Exited && statusResult.ExitCode != 0))
        {
            return GitWorkspaceSnapshot.Failed(workspaceEpoch, repo, contentEpoch);
        }

        var parsed = GitStatusParser.Parse(
            statusResult.Stdout,
            repo.RepoRootPath,
            workspacePath.FullPath,
            outputTruncated: statusResult.ExitKind == GitProcessExitKind.Truncated);

        var fetchState = parsed.IsTruncated ? GitFetchState.Partial : GitFetchState.Complete;
        return new GitWorkspaceSnapshot(
            workspaceEpoch,
            fetchState,
            repo,
            _timeProvider.GetUtcNow(),
            parsed.FilesByWorkspaceRelativePath,
            parsed.NormalizedFallbackFiles,
            parsed.DirtyFolderRelativePaths,
            parsed.NormalizedFallbackDirtyFolders,
            parsed.ParsedEntryCount,
            parsed.WorkspaceSubfolderPrefix,
            contentEpoch);
    }

    public async Task<GitFileDiff> FetchFileDiffAsync(
        GitWorkspaceSnapshot snapshot,
        long tabId,
        SourcePath filePath,
        SourceStamp stamp,
        long documentVersion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(filePath);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return new(tabId, documentVersion, stamp, GitFetchState.NotAvailable, [], IsSkipped: true);

        if (!repo.HasHeadCommit)
            return new(tabId, documentVersion, stamp, GitFetchState.Complete, [], IsSkipped: false);

        if (ShouldSkipFile(snapshot, repo, filePath, stamp, out var repoRelativeSlash))
            return new(tabId, documentVersion, stamp, GitFetchState.Complete, [], IsSkipped: true);

        var executable = _resolver.Resolve();
        if (executable is null)
            return new(tabId, documentVersion, stamp, GitFetchState.NotAvailable, [], IsSkipped: true);
        if (_unsupportedGitVersion)
            return new(tabId, documentVersion, stamp, GitFetchState.Failed, [], IsSkipped: false);

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "-U0", "HEAD", "--", repoRelativeSlash],
                GitLimits.DiffTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result))
        {
            _unsupportedGitVersion = true;
            return new(tabId, documentVersion, stamp, GitFetchState.Failed, [], IsSkipped: false);
        }

        if (result.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed
            || IsDubiousOwnership(result.Stderr))
        {
            return new(tabId, documentVersion, stamp, GitFetchState.Failed, [], IsSkipped: false);
        }

        var parsed = GitDiffHunkParser.Parse(
            result.Stdout,
            result.Stderr,
            result.ExitCode,
            result.ExitKind == GitProcessExitKind.Truncated);

        if (parsed.IsHeadMissing)
            return new(tabId, documentVersion, stamp, GitFetchState.Complete, [], IsSkipped: false);
        if (parsed.IsBinary)
            return new(tabId, documentVersion, stamp, GitFetchState.Complete, [], IsSkipped: true);

        var fetchState = parsed.IsTruncated ? GitFetchState.Partial
            : result.ExitCode is 0 or 1 ? GitFetchState.Complete
            : GitFetchState.Failed;

        return new(tabId, documentVersion, stamp, fetchState, parsed.Hunks, IsSkipped: false);
    }

    public async Task<GitBlameLine?> FetchLineBlameAsync(
        GitWorkspaceSnapshot snapshot,
        SourcePath filePath,
        SourceStamp stamp,
        int lineNumber,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(filePath);
        ct.ThrowIfCancellationRequested();

        if (lineNumber < 1 || snapshot.Repository is not { } repo || !repo.HasHeadCommit)
            return null;

        if (ShouldSkipFile(snapshot, repo, filePath, stamp, out var repoRelativeSlash))
            return null;

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return null;

        var range = FormattableString.Invariant($"{lineNumber},{lineNumber}");
        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["blame", "--porcelain", "-L", range, "--", repoRelativeSlash],
                GitLimits.BlameTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result))
        {
            _unsupportedGitVersion = true;
            return null;
        }

        if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0 || IsDubiousOwnership(result.Stderr))
            return null;

        return GitBlameParser.ParseSingleLine(result.Stdout);
    }

    public bool TryResolveTrackedRepoRelativePath(
        GitWorkspaceSnapshot snapshot,
        SourcePath filePath,
        out string repoRelativeSlash)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(filePath);

        repoRelativeSlash = "";
        if (snapshot.Repository is not { } repo)
            return false;

        var ignoreCase = OperatingSystem.IsWindows();
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, filePath.FullPath, ignoreCase, out var relative)
            || !GitPathHelper.TryValidateRepoRelativePath(relative, out var validated))
        {
            return false;
        }

        if (!_isPathInsideRepo(repo.RepoRootPath, filePath.FullPath))
            return false;

        if (IsUntrackedInWorkspace(snapshot, validated, ignoreCase))
            return false;

        repoRelativeSlash = validated;
        return true;
    }

    public async Task<GitCommitPage> FetchCommitHistoryAsync(
        GitWorkspaceSnapshot snapshot,
        GitHistoryScope scope,
        string? repoRelativePath,
        int skip,
        int pageSize,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitCommitPage.Empty(GitFetchState.NotAvailable);

        if (!repo.HasHeadCommit)
            return GitCommitPage.Empty(GitFetchState.Complete);

        if (skip >= GitLimits.MaxHistoryCommitsInMemory)
            return GitCommitPage.Empty(GitFetchState.Complete, reachedMemoryLimit: true);

        string? validFileRelative = null;
        if (scope == GitHistoryScope.CurrentFile)
        {
            if (!GitPathHelper.TryValidateRepoRelativePath(repoRelativePath, out var validated))
                return GitCommitPage.Empty(GitFetchState.Complete);

            if (IsUntrackedInWorkspace(snapshot, validated, OperatingSystem.IsWindows()))
                return GitCommitPage.Empty(GitFetchState.Complete);

            validFileRelative = validated;
        }

        var executable = _resolver.Resolve();
        if (executable is null)
            return GitCommitPage.Empty(GitFetchState.NotAvailable);
        if (_unsupportedGitVersion)
            return GitCommitPage.Failed();

        var remaining = GitLimits.MaxHistoryCommitsInMemory - skip;
        var fetchCount = Math.Min(pageSize, remaining) + 1;

        List<string> args;
        if (scope == GitHistoryScope.CurrentFile)
        {
            args =
            [
                "log",
                "--no-color",
                "--follow",
                "--name-status",
                "-z",
                FormattableString.Invariant($"--max-count={fetchCount}"),
                FormattableString.Invariant($"--skip={skip}"),
                "--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e",
                "--",
                validFileRelative!
            ];
        }
        else
        {
            args =
            [
                "log",
                "--no-color",
                FormattableString.Invariant($"--max-count={fetchCount}"),
                FormattableString.Invariant($"--skip={skip}"),
                "--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e"
            ];

            var subfolder = snapshot.WorkspaceSubfolderPrefix.TrimEnd('/');
            if (subfolder.Length > 0 && GitPathHelper.TryValidateRepoRelativePath(subfolder, out var validSubfolder))
            {
                args.Add("--");
                args.Add(validSubfolder);
            }
        }

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                args,
                GitLimits.LogTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result))
        {
            _unsupportedGitVersion = true;
            return GitCommitPage.Failed();
        }

        if (result.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed
            || IsDubiousOwnership(result.Stderr)
            || (result.ExitKind == GitProcessExitKind.Exited && result.ExitCode != 0))
        {
            return GitCommitPage.Failed();
        }

        var parsed = GitLogParser.Parse(
            result.Stdout,
            isFileScope: scope == GitHistoryScope.CurrentFile,
            validFileRelative,
            pageSize,
            alreadyLoadedCount: skip,
            outputTruncated: result.ExitKind == GitProcessExitKind.Truncated);

        return new(parsed.FetchState, parsed.Commits, parsed.HasMore, parsed.ReachedMemoryLimit);
    }

    public async Task<GitCommitDetail> FetchCommitDetailAsync(
        GitWorkspaceSnapshot snapshot,
        string commitHash,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitCommitDetail.Empty(commitHash ?? "", GitFetchState.NotAvailable);

        if (!GitPathHelper.TryNormalizeCommitHash(commitHash, out var normalizedHash))
            return GitCommitDetail.Empty(commitHash ?? "", GitFetchState.Failed);

        var executable = _resolver.Resolve();
        if (executable is null)
            return GitCommitDetail.Empty(normalizedHash, GitFetchState.NotAvailable);
        if (_unsupportedGitVersion)
            return GitCommitDetail.Empty(normalizedHash, GitFetchState.Failed);

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["show", "--raw", "--root", "-r", "-z", "-m", "--first-parent", "-M", "--format=%B%x1e", normalizedHash],
                GitLimits.CommitFilesTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result))
        {
            _unsupportedGitVersion = true;
            return GitCommitDetail.Empty(normalizedHash, GitFetchState.Failed);
        }

        if (result.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed
            || IsDubiousOwnership(result.Stderr)
            || (result.ExitKind == GitProcessExitKind.Exited && result.ExitCode != 0))
        {
            return GitCommitDetail.Empty(normalizedHash, GitFetchState.Failed);
        }

        return GitCommitFilesParser.Parse(
            normalizedHash,
            result.Stdout,
            outputTruncated: result.ExitKind == GitProcessExitKind.Truncated);
    }

    public async Task<GitRevisionContentResult> FetchRevisionContentAsync(
        GitWorkspaceSnapshot snapshot,
        string commitHash,
        string repoRelativePath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return new(GitRevisionContentKind.NotFound, null);

        if (!GitPathHelper.TryNormalizeCommitHash(commitHash, out var normalizedHash)
            || !GitPathHelper.TryValidateRepoRelativePath(repoRelativePath, out var validRelative))
        {
            return new(GitRevisionContentKind.Failed, null);
        }

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return new(GitRevisionContentKind.Failed, null);

        var result = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["show", $"{normalizedHash}:{validRelative}"],
                GitLimits.ShowTimeout,
                GitLimits.MaxRevisionFileBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result.ExitKind, result.ExitCode, result.Stderr))
        {
            _unsupportedGitVersion = true;
            return new(GitRevisionContentKind.Failed, null);
        }

        if (result.ExitKind == GitProcessExitKind.Truncated)
            return new(GitRevisionContentKind.TooLarge, null);

        if (result.ExitKind == GitProcessExitKind.TimedOut)
            return new(GitRevisionContentKind.TimedOut, null);

        if (result.ExitKind == GitProcessExitKind.LaunchFailed || IsDubiousOwnership(result.Stderr))
            return new(GitRevisionContentKind.Failed, null);

        if (result.ExitKind == GitProcessExitKind.Exited && result.ExitCode != 0)
            return new(GitRevisionContentKind.NotFound, null);

        return new(GitRevisionContentKind.Success, result.StdoutBytes);
    }

    public async Task<GitUnifiedDiffDocument> FetchUnifiedDiffAsync(
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        GitDiffContextMode contextMode,
        Func<byte[], System.Text.Encoding?> detectBodyEncoding,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(diffRef);
        ArgumentNullException.ThrowIfNull(detectBodyEncoding);
        if (!Enum.IsDefined(contextMode))
            throw new ArgumentOutOfRangeException(nameof(contextMode));
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitUnifiedDiffDocument.Status(GitFetchState.NotAvailable, GitDiffContentKind.NotFound);

        if (!GitPathHelper.TryValidateRepoRelativePath(diffRef.RepoRelativePath, out var validRelative))
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);

        string? validOldRelative = null;
        if (!string.IsNullOrEmpty(diffRef.OriginalRepoRelativePath))
        {
            if (!GitPathHelper.TryValidateRepoRelativePath(diffRef.OriginalRepoRelativePath, out var validatedOld))
                return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);
            if (!string.Equals(validatedOld, validRelative, StringComparison.Ordinal))
                validOldRelative = validatedOld;
        }

        string? normalizedTargetHash = null;
        if (diffRef.TargetKind == GitDiffTargetKind.CommitVsParent)
        {
            if (!GitPathHelper.TryNormalizeCommitHash(diffRef.TargetHash, out normalizedTargetHash))
                return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);
        }
        else if (!string.Equals(diffRef.BaseHash, "HEAD", StringComparison.Ordinal))
        {
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);
        }

        var executable = _resolver.Resolve();
        if (executable is null)
            return GitUnifiedDiffDocument.Status(GitFetchState.NotAvailable, GitDiffContentKind.NotFound);
        if (_unsupportedGitVersion)
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);

        var contextArg = contextMode == GitDiffContextMode.Full ? "-U999999" : "-U3";

        List<string> args;
        if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead)
        {
            if (!repo.HasHeadCommit)
            {
                args = ["diff", "--cached", "--no-color", "--no-ext-diff", "--no-textconv", contextArg, "--", validRelative];
            }
            else
            {
                args = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", contextArg, "-M", "HEAD", "--"];
                if (validOldRelative is not null)
                    args.Add(validOldRelative);
                args.Add(validRelative);
            }
        }
        else if (diffRef.IsRootCommit)
        {
            args = ["show", "--no-color", "--no-ext-diff", "--no-textconv", "--root", "--format=", contextArg, normalizedTargetHash!, "--", validRelative];
        }
        else
        {
            args = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", contextArg, "-M", $"{normalizedTargetHash!}^1", normalizedTargetHash!, "--"];
            if (validOldRelative is not null)
                args.Add(validOldRelative);
            args.Add(validRelative);
        }

        var result = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                args,
                GitLimits.DiffViewerTimeout,
                GitLimits.MaxDiffViewerBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (diffRef.TargetKind == GitDiffTargetKind.CommitVsParent
            && !diffRef.IsRootCommit
            && result.ExitKind == GitProcessExitKind.Exited
            && result.ExitCode == 128
            && IsMissingFirstParentRevision(result.Stderr, normalizedTargetHash!))
        {
            var fallbackArgs = new string[]
            {
                "show", "--no-color", "--no-ext-diff", "--no-textconv", "--root", "--format=",
                contextArg, normalizedTargetHash!, "--", validRelative
            };
            result = await _runner.RunBytesAsync(
                new GitProcessRequest(
                    executable,
                    repo.RepoRootPath,
                    fallbackArgs,
                    GitLimits.DiffViewerTimeout,
                    GitLimits.MaxDiffViewerBytes,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (result.ExitKind == GitProcessExitKind.Cancelled)
                throw new OperationCanceledException(ct);
        }

        if (IsUnsupportedOption(result.ExitKind, result.ExitCode, result.Stderr))
        {
            _unsupportedGitVersion = true;
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);
        }

        if (result.ExitKind == GitProcessExitKind.TimedOut)
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.TimedOut);

        if (result.ExitKind == GitProcessExitKind.LaunchFailed || IsDubiousOwnership(result.Stderr))
            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed);

        if (result.ExitKind == GitProcessExitKind.Exited && result.ExitCode != 0)
        {
            if (IsPartialCloneMissingObject(result.Stderr))
                return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.PartialCloneMissingObject, result.Stderr.Trim());

            return GitUnifiedDiffDocument.Status(GitFetchState.Failed, GitDiffContentKind.Failed, result.Stderr.Trim());
        }

        return GitUnifiedDiffParser.Parse(
            result.StdoutBytes,
            diffRef,
            outputTruncated: result.ExitKind == GitProcessExitKind.Truncated,
            detectBodyEncoding,
            contextMode);
    }

    public async Task<long?> FetchBlobByteLengthAsync(
        GitWorkspaceSnapshot snapshot,
        GitDiffRef diffRef,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(diffRef);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return null;

        if (!GitPathHelper.TryValidateRepoRelativePath(diffRef.RepoRelativePath, out var validRelative))
            return null;

        string spec;
        if (diffRef.TargetKind == GitDiffTargetKind.WorkingTreeVsHead)
        {
            spec = $"HEAD:{validRelative}";
        }
        else if (GitPathHelper.TryNormalizeCommitHash(diffRef.TargetHash, out var normalizedHash))
        {
            spec = $"{normalizedHash}:{validRelative}";
        }
        else
        {
            return null;
        }

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return null;

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["cat-file", "-s", spec],
                GitLimits.BlobSizeProbeTimeout,
                64 * 1024,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(result))
        {
            _unsupportedGitVersion = true;
            return null;
        }

        if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0)
            return null;

        return long.TryParse(result.Stdout.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
    }

    private static bool IsMissingFirstParentRevision(string stderr, string commitHash)
    {
        if (string.IsNullOrEmpty(stderr))
            return false;

        return stderr.Contains($"{commitHash}^1", StringComparison.OrdinalIgnoreCase)
            && (stderr.Contains("bad revision", StringComparison.OrdinalIgnoreCase)
                || stderr.Contains("unknown revision", StringComparison.OrdinalIgnoreCase)
                || stderr.Contains("ambiguous argument", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPartialCloneMissingObject(string stderr)
    {
        if (string.IsNullOrEmpty(stderr))
            return false;

        return stderr.Contains("promisor", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("lazy fetch", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("unable to read", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("could not open", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("bad file", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("missing object", StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<(GitFetchState State, GitRepositoryInfo? Repo)> ProbeRepositoryQuickAsync(
        SourcePath workspacePath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspacePath);
        ct.ThrowIfCancellationRequested();

        if (!_hasGitMarker(workspacePath.FullPath))
            return (GitFetchState.NotAvailable, null);

        var executable = _resolver.Resolve();
        if (executable is null)
            return (GitFetchState.NotAvailable, null);

        if (_unsupportedGitVersion)
            return (GitFetchState.Failed, null);

        return await ProbeRepositoryAsync(executable, workspacePath.FullPath, ct).ConfigureAwait(false);
    }

    private async Task<(GitFetchState State, GitRepositoryInfo? Repo)> ProbeRepositoryAsync(
        string executable,
        string workspaceDirectory,
        CancellationToken ct)
    {
        var probe = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                workspaceDirectory,
                ["rev-parse", "--show-toplevel", "--is-inside-work-tree"],
                GitLimits.ProbeTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (probe.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsUnsupportedOption(probe))
        {
            _unsupportedGitVersion = true;
            return (GitFetchState.Failed, null);
        }

        if (IsDubiousOwnership(probe.Stderr) || probe.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed)
            return (GitFetchState.Failed, null);

        if (probe.ExitKind != GitProcessExitKind.Exited || probe.ExitCode != 0)
            return (GitFetchState.NotAvailable, null);

        var lines = probe.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2 || !string.Equals(lines[1].Trim(), "true", StringComparison.OrdinalIgnoreCase))
            return (GitFetchState.NotAvailable, null);

        var repoRoot = GitPathHelper.NormalizeDirectoryPath(lines[0].Trim());
        var isWorktree = IsWorktreeDirectory(repoRoot);

        var symRef = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repoRoot,
                ["symbolic-ref", "--short", "HEAD"],
                GitLimits.ProbeTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (symRef.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (IsUnsupportedOption(symRef))
        {
            _unsupportedGitVersion = true;
            return (GitFetchState.Failed, null);
        }
        if (symRef.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed || IsDubiousOwnership(symRef.Stderr))
            return (GitFetchState.Failed, null);

        if (symRef.ExitKind == GitProcessExitKind.Exited && symRef.ExitCode == 0)
        {
            var branchName = symRef.Stdout.Trim();
            var headCommit = await _runner.RunAsync(
                new GitProcessRequest(
                    executable,
                    repoRoot,
                    ["rev-parse", "--verify", "--quiet", "HEAD"],
                    GitLimits.ProbeTimeout,
                    GitLimits.StdoutMaxBytes,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (headCommit.ExitKind == GitProcessExitKind.Cancelled)
                throw new OperationCanceledException(ct);
            if (headCommit.ExitKind is GitProcessExitKind.TimedOut or GitProcessExitKind.LaunchFailed)
                return (GitFetchState.Failed, null);

            var hasHead = headCommit.ExitKind == GitProcessExitKind.Exited && headCommit.ExitCode == 0;
            var fullHash = hasHead ? headCommit.Stdout.Trim() : null;
            if (string.IsNullOrEmpty(fullHash))
                fullHash = null;
            var shortHash = fullHash is null ? null : fullHash.Length > 7 ? fullHash[..7] : fullHash;

            return (GitFetchState.Complete, new GitRepositoryInfo(
                repoRoot,
                string.IsNullOrEmpty(branchName) ? null : branchName,
                shortHash,
                IsDetachedHead: false,
                HasHeadCommit: hasHead,
                IsWorktree: isWorktree,
                HeadHash: fullHash));
        }

        if (symRef.Stderr.Contains("not a symbolic ref", StringComparison.OrdinalIgnoreCase))
        {
            var headCommit = await _runner.RunAsync(
                new GitProcessRequest(
                    executable,
                    repoRoot,
                    ["rev-parse", "HEAD"],
                    GitLimits.ProbeTimeout,
                    GitLimits.StdoutMaxBytes,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (headCommit.ExitKind == GitProcessExitKind.Cancelled)
                throw new OperationCanceledException(ct);
            if (headCommit.ExitKind != GitProcessExitKind.Exited || headCommit.ExitCode != 0)
                return (GitFetchState.Failed, null);

            var fullHash = headCommit.Stdout.Trim();
            if (string.IsNullOrEmpty(fullHash))
                fullHash = null;
            var shortHash = fullHash is null ? null : fullHash.Length > 7 ? fullHash[..7] : fullHash;
            return (GitFetchState.Complete, new GitRepositoryInfo(
                repoRoot,
                BranchName: null,
                shortHash,
                IsDetachedHead: true,
                HasHeadCommit: fullHash is not null,
                IsWorktree: isWorktree,
                HeadHash: fullHash));
        }

        return (GitFetchState.Failed, null);
    }

    private bool ShouldSkipFile(
        GitWorkspaceSnapshot snapshot,
        GitRepositoryInfo repo,
        SourcePath filePath,
        SourceStamp stamp,
        out string repoRelativeSlash)
    {
        repoRelativeSlash = "";
        if (stamp.LengthBytes > GitLimits.MaxDiffBlameFileBytes)
            return true;

        var ignoreCase = OperatingSystem.IsWindows();
        if (!GitPathHelper.TryGetRelativeSlashPath(repo.RepoRootPath, filePath.FullPath, ignoreCase, out repoRelativeSlash)
            || repoRelativeSlash.Length == 0)
        {
            return true;
        }

        if (!_isPathInsideRepo(repo.RepoRootPath, filePath.FullPath))
            return true;

        if (IsUntrackedInWorkspace(snapshot, repoRelativeSlash, ignoreCase))
            return true;

        return false;
    }

    private static bool IsUntrackedInWorkspace(GitWorkspaceSnapshot snapshot, string repoRelativeSlash, bool ignoreCase)
    {
        var prefix = snapshot.WorkspaceSubfolderPrefix;
        string workspaceRelative;
        if (string.IsNullOrEmpty(prefix))
        {
            workspaceRelative = repoRelativeSlash;
        }
        else
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (repoRelativeSlash.StartsWith(prefix, comparison))
            {
                workspaceRelative = repoRelativeSlash[prefix.Length..];
            }
            else if (!ignoreCase && OperatingSystem.IsMacOS())
            {
                var normalizedRepo = repoRelativeSlash.Normalize(System.Text.NormalizationForm.FormC);
                var normalizedPrefix = prefix.Normalize(System.Text.NormalizationForm.FormC);
                if (!normalizedRepo.StartsWith(normalizedPrefix, StringComparison.Ordinal))
                    return false;
                workspaceRelative = normalizedRepo[normalizedPrefix.Length..];
            }
            else
            {
                return false;
            }
        }

        if (string.IsNullOrEmpty(workspaceRelative))
            return false;

        var candidate = workspaceRelative;
        while (!string.IsNullOrEmpty(candidate))
        {
            if (snapshot.TryGetFileStatus(candidate, out var status)
                && status.WorkingTreeStatus == GitChangeKind.Untracked)
            {
                return true;
            }

            var slash = candidate.LastIndexOf('/');
            if (slash <= 0)
                break;
            candidate = candidate[..slash];
        }

        return false;
    }

    internal static bool HasGitMarkerInAncestors(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        string? current;
        try
        {
            current = GitPathHelper.NormalizeDirectoryPath(directoryPath);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                var candidate = Path.Combine(current, ".git");
                if (Directory.Exists(candidate) || File.Exists(candidate))
                    return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        return false;
    }

    private static bool DefaultIsPathInsideRepo(string repoRootPath, string filePath) =>
        GitPathHelper.IsTargetInsideRoot(repoRootPath, filePath, OperatingSystem.IsWindows());

    private static bool IsWorktreeDirectory(string repoRoot)
    {
        try { return File.Exists(Path.Combine(repoRoot, ".git")); }
        catch (Exception) { return false; }
    }

    private static bool IsDubiousOwnership(string stderr) =>
        !string.IsNullOrEmpty(stderr) && stderr.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnsupportedOption(GitProcessResult result) =>
        IsUnsupportedOption(result.ExitKind, result.ExitCode, result.Stderr);

    public async Task<GitVersionInfo?> ProbeGitVersionAsync(string executable, string workingDirectory, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ct.ThrowIfCancellationRequested();

        if (_cachedGitVersion is { } cached && string.Equals(cached.Executable, executable, StringComparison.Ordinal))
            return cached.Version;

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                workingDirectory,
                ["--version"],
                GitLimits.ProbeTimeout,
                16 * 1024,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0)
            return null;

        var parsed = GitBranchListParser.ParseVersion(result.Stdout);
        if (parsed is { } valid)
            _cachedGitVersion = (executable, valid);
        return parsed;
    }

    public async Task<GitBranchListResult> FetchLocalBranchesAsync(
        GitWorkspaceSnapshot snapshot,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitBranchListResult.Failed();

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return GitBranchListResult.Failed();

        var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (version is null)
            return GitBranchListResult.Failed();
        if (!version.Value.SupportsSwitch)
            return GitBranchListResult.UnsupportedVersion(version);

        var result = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                [
                    "for-each-ref",
                    $"--count={GitLimits.BranchListFetchCount}",
                    "--format=%(HEAD)%00%(refname:short)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00%(upstream)%00",
                    "--sort=-committerdate",
                    "refs/heads/"
                ],
                GitLimits.BranchListTimeout,
                GitLimits.MaxBranchListStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsDubiousOwnership(result.Stderr))
            return GitBranchListResult.Failed(version);

        return GitBranchListParser.Parse(result.StdoutBytes, result.ExitKind, result.ExitCode, version, includeUpstream: true);
    }

    public async Task<GitRemoteListResult> FetchRemotesAsync(
        GitWorkspaceSnapshot snapshot,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitRemoteListResult.Failed();

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return GitRemoteListResult.Failed();

        var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (version is null)
            return GitRemoteListResult.Failed();

        return await FetchRemotesCoreAsync(executable, repo, version, ct).ConfigureAwait(false);
    }

    private async Task<GitRemoteListResult> FetchRemotesCoreAsync(
        string executable,
        GitRepositoryInfo repo,
        GitVersionInfo? version,
        CancellationToken ct)
    {
        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["remote"],
                GitLimits.RemoteListTimeout,
                GitLimits.MaxRemoteListStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsDubiousOwnership(result.Stderr))
            return GitRemoteListResult.Failed(version);

        return GitBranchListParser.ParseRemotes(result.Stdout, result.ExitKind, result.ExitCode, version);
    }

    public async Task<GitRemoteBranchListResult> FetchRemoteBranchesAsync(
        GitWorkspaceSnapshot snapshot,
        string? remoteFilter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return GitRemoteBranchListResult.Failed();

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return GitRemoteBranchListResult.Failed();

        var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (version is null)
            return GitRemoteBranchListResult.Failed();
        if (!version.Value.SupportsSwitch)
            return GitRemoteBranchListResult.UnsupportedVersion(version);

        var remoteList = await FetchRemotesCoreAsync(executable, repo, version, ct).ConfigureAwait(false);
        if (remoteList.FetchState != GitFetchState.Complete)
            return GitRemoteBranchListResult.Failed(version);

        var lastFetchAtUtc = await ProbeFetchHeadTimestampAsync(executable, repo, ct).ConfigureAwait(false);
        if (remoteList.HasNamespaceOverlap || remoteList.Remotes.Count == 0)
            return GitBranchListParser.ParseRemoteBranches([], GitProcessExitKind.Exited, 0, remoteList, lastFetchAtUtc, version);

        var refPrefix = "refs/remotes/";
        if (!string.IsNullOrEmpty(remoteFilter))
        {
            if (!remoteList.Remotes.Contains(remoteFilter, StringComparer.Ordinal))
                return GitRemoteBranchListResult.Failed(version);
            refPrefix = $"refs/remotes/{remoteFilter}/";
        }

        var result = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                [
                    "for-each-ref",
                    $"--count={GitLimits.RemoteBranchFetchCount}",
                    "--format=%(refname)%00%(symref)%00%(objectname:short)%00%(committerdate:unix)%00%(contents:subject)%00",
                    "--sort=-committerdate",
                    refPrefix
                ],
                GitLimits.BranchListTimeout,
                GitLimits.MaxBranchListStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (IsDubiousOwnership(result.Stderr))
            return GitRemoteBranchListResult.Failed(version);

        return GitBranchListParser.ParseRemoteBranches(
            result.StdoutBytes,
            result.ExitKind,
            result.ExitCode,
            remoteList,
            lastFetchAtUtc,
            version);
    }

    public async Task<DateTimeOffset?> ProbeFetchHeadTimestampAsync(
        string executable,
        GitRepositoryInfo repo,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);

        try
        {
            var result = await _runner.RunAsync(
                new GitProcessRequest(
                    executable,
                    repo.RepoRootPath,
                    ["rev-parse", "--git-path", "FETCH_HEAD"],
                    GitLimits.ProbeTimeout,
                    16 * 1024,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0)
                return null;

            var rawPath = result.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(rawPath))
                return null;

            var fullPath = Path.GetFullPath(rawPath, repo.RepoRootPath);
            if (!File.Exists(fullPath))
                return null;

            return new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<string?> ProbeGitExecPathAsync(string executable, string workingDirectory, CancellationToken ct)
    {
        try
        {
            var result = await _runner.RunAsync(
                new GitProcessRequest(
                    executable,
                    workingDirectory,
                    ["--exec-path"],
                    GitLimits.ProbeTimeout,
                    GitLimits.MaxFetchGuardStdoutBytes,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (result.ExitKind == GitProcessExitKind.Cancelled)
                throw new OperationCanceledException(ct);

            if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0)
                return null;

            var path = result.Stdout.Trim();
            return path.Length > 0 && Path.IsPathRooted(path) && !path.Any(char.IsControl)
                ? path
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<GitRemoteFetchSummary> ExecuteRemoteFetchAsync(
        GitWorkspaceSnapshot snapshot,
        string? selectedRemoteFilter,
        Action<string, int, int>? onProgress,
        CancellationToken ct,
        CancellationToken resyncCt = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var items = new List<GitRemoteFetchItemResult>();
        var wasCancelled = false;

        try
        {
            if (snapshot.Repository is not { } repo)
            {
                items.Add(new GitRemoteFetchItemResult(selectedRemoteFilter ?? "", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.Failed));
                return new GitRemoteFetchSummary(items, GitRemoteBranchListResult.Failed(), WasCancelled: false);
            }

            var executable = _resolver.Resolve();
            if (executable is null || _unsupportedGitVersion)
            {
                items.Add(new GitRemoteFetchItemResult(selectedRemoteFilter ?? "", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.LaunchFailed));
                return new GitRemoteFetchSummary(items, GitRemoteBranchListResult.Failed(), WasCancelled: false);
            }

            var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
            if (version is null || !version.Value.SupportsSwitch)
            {
                items.Add(new GitRemoteFetchItemResult(selectedRemoteFilter ?? "", GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.Failed));
                var unsupported = version is { } v && !v.SupportsSwitch
                    ? GitRemoteBranchListResult.UnsupportedVersion(v)
                    : GitRemoteBranchListResult.Failed(version);
                return new GitRemoteFetchSummary(items, unsupported, WasCancelled: false);
            }

            var remoteList = await FetchRemotesCoreAsync(executable, repo, version, ct).ConfigureAwait(false);
            if (remoteList.FetchState != GitFetchState.Complete)
            {
                items.Add(new GitRemoteFetchItemResult(selectedRemoteFilter ?? "", GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.Failed));
                return new GitRemoteFetchSummary(items, GitRemoteBranchListResult.Failed(version), WasCancelled: false);
            }

            if (remoteList.HasNamespaceOverlap)
            {
                var overlap = remoteList.Overlaps[0];
                items.Add(new GitRemoteFetchItemResult(
                    selectedRemoteFilter ?? "",
                    GitRemoteFetchItemStatus.Blocked,
                    GitFetchErrorKind.NamespaceOverlap,
                    $"{overlap.ShorterRemote} / {overlap.LongerRemote}"));
                return new GitRemoteFetchSummary(
                    items,
                    GitBranchListParser.ParseRemoteBranches([], GitProcessExitKind.Exited, 0, remoteList, null, version),
                    WasCancelled: false);
            }

            IReadOnlyList<string> targets;
            var respectSkipFetchAll = string.IsNullOrEmpty(selectedRemoteFilter);
            if (!respectSkipFetchAll)
            {
                if (!remoteList.Remotes.Contains(selectedRemoteFilter!, StringComparer.Ordinal))
                {
                    items.Add(new GitRemoteFetchItemResult(selectedRemoteFilter!, GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.InvalidRemoteName, selectedRemoteFilter));
                    return new GitRemoteFetchSummary(items, await SafeResyncRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false), WasCancelled: false);
                }
                targets = [selectedRemoteFilter!];
            }
            else if (remoteList.IsTruncated)
            {
                items.Add(new GitRemoteFetchItemResult(
                    "",
                    GitRemoteFetchItemStatus.Blocked,
                    GitFetchErrorKind.TooManyRemotes,
                    GitLimits.MaxConfiguredRemotes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return new GitRemoteFetchSummary(items, await SafeResyncRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false), WasCancelled: false);
            }
            else
            {
                targets = remoteList.Remotes;
            }

            if (targets.Count == 0)
            {
                return new GitRemoteFetchSummary(items, await SafeResyncRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false), WasCancelled: false);
            }

            var trustedExecPath = await ProbeGitExecPathAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);

            // Global/local external command & credential.helper validation once per fetch session.
            var globalGuard = await _fetchGuard.EvaluateGlobalCredentialAndLocalConfigAsync(executable, repo, ct, trustedExecPath).ConfigureAwait(false);
            if (!globalGuard.IsAllowed)
            {
                foreach (var remote in targets)
                    items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Blocked, globalGuard.ErrorKind, globalGuard.Detail));
                return new GitRemoteFetchSummary(items, await SafeResyncRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false), WasCancelled: false);
            }

            var supportsAtomic = version.Value.SupportsAtomicFetch;
            for (var i = 0; i < targets.Count; i++)
            {
                var remote = targets[i];
                if (ct.IsCancellationRequested)
                {
                    wasCancelled = true;
                    items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled));
                    continue;
                }

                onProgress?.Invoke(remote, i + 1, targets.Count);

                GitFetchGuardOutcome remoteGuard;
                try
                {
                    remoteGuard = await _fetchGuard.EvaluateRemoteTargetAsync(executable, repo, remote, respectSkipFetchAll, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    wasCancelled = true;
                    items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled));
                    continue;
                }

                if (remoteGuard.ShouldSkipSkipFetchAll)
                {
                    items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.SkippedSkipFetchAll, GitFetchErrorKind.None));
                    continue;
                }

                if (!remoteGuard.IsAllowed)
                {
                    items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Blocked, remoteGuard.ErrorKind, remoteGuard.Detail));
                    continue;
                }

                List<string> args = ["fetch"];
                if (supportsAtomic)
                    args.Add("--atomic");
                args.Add("--prune");
                args.Add("--no-tags");
                args.Add("--no-recurse-submodules");
                args.Add("--upload-pack=git-upload-pack");
                args.Add("--");
                args.Add(remote);

                var fetchResult = await _fetchRunner.RunAsync(
                    new GitFetchProcessRequest(
                        executable,
                        repo.RepoRootPath,
                        args,
                        GitLimits.RemoteFetchTimeout,
                        GitLimits.MaxFetchStdoutBytes,
                        GitLimits.StderrMaxBytes,
                        trustedExecPath),
                    ct).ConfigureAwait(false);

                switch (fetchResult.ExitKind)
                {
                    case GitFetchProcessExitKind.Cancelled:
                        wasCancelled = true;
                        items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Cancelled, GitFetchErrorKind.Cancelled));
                        break;
                    case GitFetchProcessExitKind.TimedOut:
                        items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.TimedOut, remote));
                        break;
                    case GitFetchProcessExitKind.HooksPathPreparationFailed:
                        items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Blocked, GitFetchErrorKind.HooksPathPreparationFailed, remote));
                        break;
                    case GitFetchProcessExitKind.LaunchFailed:
                        items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Failed, GitFetchErrorKind.LaunchFailed, remote));
                        break;
                    case GitFetchProcessExitKind.Exited when fetchResult.ExitCode == 0:
                        // Output truncation is strictly decoupled from fetch exit status.
                        items.Add(new GitRemoteFetchItemResult(
                            remote,
                            GitRemoteFetchItemStatus.Succeeded,
                            GitFetchErrorKind.None,
                            fetchResult.StdoutTruncated || fetchResult.StderrTruncated ? "output-truncated" : null));
                        break;
                    default:
                        var errorKind = ClassifyFetchErrorKind(fetchResult.Stderr);
                        var detail = GitBranchListParser.SanitizeSubject(
                            string.IsNullOrWhiteSpace(fetchResult.Stderr) ? remote : fetchResult.Stderr,
                            160);
                        items.Add(new GitRemoteFetchItemResult(remote, GitRemoteFetchItemStatus.Failed, errorKind, detail));
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            wasCancelled = true;
        }

        // Always resync local refs/remotes and FETCH_HEAD after fetch exits (success, failure, cancel, or timeout).
        var refreshed = await SafeResyncRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false);
        return new GitRemoteFetchSummary(items, refreshed, wasCancelled);
    }

    private async Task<GitRemoteBranchListResult> SafeResyncRemoteBranchesAsync(
        GitWorkspaceSnapshot snapshot,
        string? selectedRemoteFilter,
        CancellationToken resyncCt)
    {
        if (resyncCt.IsCancellationRequested)
            return GitRemoteBranchListResult.Failed();

        try
        {
            return await FetchRemoteBranchesAsync(snapshot, selectedRemoteFilter, resyncCt).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return GitRemoteBranchListResult.Failed();
        }
    }

    public async Task<(GitBranchSwitchSafetyResult Safety, GitRepositoryInfo? LiveRepo)> CheckRemoteCheckoutSafetyAsync(
        GitWorkspaceSnapshot snapshot,
        GitRemoteCheckoutTarget target,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.NotGitRepository), null);

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);

        var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (version is null)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);
        if (!version.Value.SupportsSwitch)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UnsupportedGitVersion, version.Value.RawText), repo);

        var (probeState, liveRepo) = await ProbeRepositoryAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (probeState != GitFetchState.Complete || liveRepo is null)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);

        var safety = await _switchGuard.EvaluateRemoteCheckoutAsync(executable, liveRepo, target, ct).ConfigureAwait(false);
        return (safety, liveRepo);
    }

    public Task<GitWriteProcessResult> ExecuteCreateTrackingSwitchAsync(
        GitRepositoryInfo repo,
        GitRemoteCheckoutTarget target,
        Action? onSlowRunning)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(target);

        var executable = _resolver.Resolve();
        if (executable is null)
        {
            return Task.FromResult(new GitWriteProcessResult(
                GitWriteProcessExitKind.LaunchFailed,
                -1,
                "",
                "",
                SlowNotificationTriggered: false));
        }

        return _writeRunner.RunAsync(
            new GitWriteProcessRequest(
                executable,
                repo.RepoRootPath,
                ["switch", "--track", "--no-guess", "--no-recurse-submodules", "-c", target.TargetLocalBranchName, "--", target.FullRemoteRef],
                GitLimits.SwitchSlowNotificationThreshold,
                GitLimits.MaxSwitchStdoutBytes,
                GitLimits.StderrMaxBytes),
            onSlowRunning);
    }

    internal static GitFetchErrorKind ClassifyFetchErrorKind(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return GitFetchErrorKind.Failed;

        if (stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("could not read Password", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase))
        {
            return GitFetchErrorKind.AuthenticationOrSshFailed;
        }

        if (stderr.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Unable to access", StringComparison.OrdinalIgnoreCase))
        {
            return GitFetchErrorKind.NetworkUnreachable;
        }

        if (stderr.Contains("does not appear to be a git repository", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("No such remote", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Repository not found", StringComparison.OrdinalIgnoreCase))
        {
            return GitFetchErrorKind.RemoteNotFound;
        }

        return GitFetchErrorKind.Failed;
    }

    public async Task<(GitBranchSwitchSafetyResult Safety, GitRepositoryInfo? LiveRepo)> CheckBranchSwitchSafetyAsync(
        GitWorkspaceSnapshot snapshot,
        string targetBranch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        if (snapshot.Repository is not { } repo)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.NotGitRepository), null);

        var executable = _resolver.Resolve();
        if (executable is null || _unsupportedGitVersion)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);

        var version = await ProbeGitVersionAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (version is null)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);
        if (!version.Value.SupportsSwitch)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UnsupportedGitVersion, version.Value.RawText), repo);

        var (probeState, liveRepo) = await ProbeRepositoryAsync(executable, repo.RepoRootPath, ct).ConfigureAwait(false);
        if (probeState != GitFetchState.Complete || liveRepo is null)
            return (GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed), repo);

        var safety = await _switchGuard.EvaluateAsync(executable, liveRepo, targetBranch, ct).ConfigureAwait(false);
        return (safety, liveRepo);
    }

    public Task<GitWriteProcessResult> ExecuteSwitchAsync(
        GitRepositoryInfo repo,
        string targetBranch,
        Action? onSlowRunning)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBranch);

        var executable = _resolver.Resolve();
        if (executable is null)
        {
            return Task.FromResult(new GitWriteProcessResult(
                GitWriteProcessExitKind.LaunchFailed,
                -1,
                "",
                "",
                SlowNotificationTriggered: false));
        }

        return _writeRunner.RunAsync(
            new GitWriteProcessRequest(
                executable,
                repo.RepoRootPath,
                ["switch", "--no-guess", "--no-recurse-submodules", "--", targetBranch],
                GitLimits.SwitchSlowNotificationThreshold,
                GitLimits.MaxSwitchStdoutBytes,
                GitLimits.StderrMaxBytes),
            onSlowRunning);
    }

    public async Task<bool> CheckIndexLockExistsAsync(GitRepositoryInfo repo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var executable = _resolver.Resolve();
        if (executable is null)
            return false;

        return await _switchGuard.CheckIndexLockExistsAsync(executable, repo, ct).ConfigureAwait(false);
    }

    internal static string? ClassifySwitchErrorDetail(string? stderr, string targetBranch)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return null;

        if (stderr.Contains("already used by worktree", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("already checked out at", StringComparison.OrdinalIgnoreCase))
            return "worktree-in-use";

        if (stderr.Contains("index.lock", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Unable to create", StringComparison.OrdinalIgnoreCase))
            return "index-lock";

        if (stderr.Contains("would be overwritten", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("local changes to the following files", StringComparison.OrdinalIgnoreCase))
            return "external-change-conflict";

        if (stderr.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            return "local-branch-already-exists";

        return targetBranch;
    }

    private static bool IsUnsupportedOption(GitProcessExitKind exitKind, int exitCode, string stderr) =>
        exitKind == GitProcessExitKind.Exited
        && exitCode == 129
        && (stderr.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("usage:", StringComparison.OrdinalIgnoreCase));
}
