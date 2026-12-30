using System.Text;

namespace CodeView.Git;

internal sealed class GitBranchSwitchGuard(
    IGitProcessRunner runner,
    bool? isWindows = null,
    Func<string, (bool Exists, bool IsDirectory, bool IsSymlink)>? probePath = null)
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly (string GitPathArg, string OperationKey)[] InProgressOperationMarkers =
    [
        ("MERGE_HEAD", "merge"),
        ("rebase-merge", "rebase"),
        ("rebase-apply", "rebase-apply"),
        ("CHERRY_PICK_HEAD", "cherry-pick"),
        ("REVERT_HEAD", "revert"),
        ("BISECT_LOG", "bisect")
    ];

    private readonly IGitProcessRunner _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();
    private readonly Func<string, (bool Exists, bool IsDirectory, bool IsSymlink)> _probePath =
        probePath ?? GitPathHelper.ProbePathEntry;

    public async Task<GitBranchSwitchSafetyResult> EvaluateAsync(
        string executable,
        GitRepositoryInfo repo,
        string targetBranch,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);
        ct.ThrowIfCancellationRequested();

        // Guard 0: target branch & repo preconditions
        if (!IsValidBranchNameInput(targetBranch))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.InvalidTargetBranch, targetBranch);

        if (!repo.HasHeadCommit)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UnbornHead);

        var showRef = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["show-ref", "--verify", "--quiet", "--", $"refs/heads/{targetBranch}"],
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (showRef.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (showRef.ExitKind == GitProcessExitKind.Exited && showRef.ExitCode == 1)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.TargetBranchNotFound, targetBranch);
        if (showRef.ExitKind != GitProcessExitKind.Exited || showRef.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed, targetBranch);

        return await EvaluateGuards1To4Async(executable, repo, $"refs/heads/{targetBranch}", ct).ConfigureAwait(false);
    }

    public async Task<GitBranchSwitchSafetyResult> EvaluateRemoteCheckoutAsync(
        string executable,
        GitRepositoryInfo repo,
        GitRemoteCheckoutTarget target,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();

        // Guard 0: input validation, unborn HEAD, strict branch name format, remote ref exists, local ref absent (TOCTOU protection)
        if (!IsValidRemoteTargetComponent(target.RemoteName)
            || !IsValidRemoteTargetComponent(target.RemoteBranchName)
            || !IsValidRemoteTargetComponent(target.TargetLocalBranchName))
        {
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.InvalidBranchName, target.TargetLocalBranchName);
        }

        if (!repo.HasHeadCommit)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UnbornHead);

        var checkFormat = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["check-ref-format", "--branch", target.TargetLocalBranchName],
                GitLimits.SwitchGuardTimeout,
                16 * 1024,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (checkFormat.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (checkFormat.ExitKind != GitProcessExitKind.Exited
            || checkFormat.ExitCode != 0
            || !string.Equals(checkFormat.Stdout.Trim(), target.TargetLocalBranchName, StringComparison.Ordinal))
        {
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.InvalidBranchName, target.TargetLocalBranchName);
        }

        var remoteShowRef = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["show-ref", "--verify", "--quiet", "--", target.FullRemoteRef],
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (remoteShowRef.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (remoteShowRef.ExitKind == GitProcessExitKind.Exited && remoteShowRef.ExitCode == 1)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.RemoteBranchNotFound, $"{target.RemoteName}/{target.RemoteBranchName}");
        if (remoteShowRef.ExitKind != GitProcessExitKind.Exited || remoteShowRef.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed, target.FullRemoteRef);

        var localShowRef = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["show-ref", "--verify", "--quiet", "--", target.FullLocalRef],
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (localShowRef.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (localShowRef.ExitKind == GitProcessExitKind.Exited && localShowRef.ExitCode == 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.LocalBranchAlreadyExists, target.TargetLocalBranchName);
        if (!(localShowRef.ExitKind == GitProcessExitKind.Exited && localShowRef.ExitCode == 1))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed, target.FullLocalRef);

        return await EvaluateGuards1To4Async(executable, repo, target.FullRemoteRef, ct).ConfigureAwait(false);
    }

    private async Task<GitBranchSwitchSafetyResult> EvaluateGuards1To4Async(
        string executable,
        GitRepositoryInfo repo,
        string targetRef,
        CancellationToken ct)
    {
        // Guard 1: in-progress git operations & index.lock
        var gitPathArgs = new List<string> { "rev-parse" };
        foreach (var marker in InProgressOperationMarkers)
        {
            gitPathArgs.Add("--git-path");
            gitPathArgs.Add(marker.GitPathArg);
        }
        gitPathArgs.Add("--git-path");
        gitPathArgs.Add("index.lock");

        var revParsePaths = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                gitPathArgs,
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (revParsePaths.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (revParsePaths.ExitKind != GitProcessExitKind.Exited || revParsePaths.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        var expectedPathCount = InProgressOperationMarkers.Length + 1;
        var resolvedLines = revParsePaths.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (resolvedLines.Length != expectedPathCount)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        // Check index.lock first (last item)
        var lockRelOrAbs = resolvedLines[^1].Trim();
        var lockFullPath = Path.GetFullPath(lockRelOrAbs, repo.RepoRootPath);
        if (_probePath(lockFullPath).Exists)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.IndexLocked, lockRelOrAbs);

        for (var i = 0; i < InProgressOperationMarkers.Length; i++)
        {
            var markerPath = Path.GetFullPath(resolvedLines[i].Trim(), repo.RepoRootPath);
            if (_probePath(markerPath).Exists)
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.OperationInProgress, InProgressOperationMarkers[i].OperationKey);
        }

        // Guard 2: external smudge/process filter check
        var filterGuard = await EvaluateExternalFilterGuardAsync(executable, repo, targetRef, ct).ConfigureAwait(false);
        if (!filterGuard.IsSafe)
            return filterGuard;

        // Guard 3: repo-wide status check for any tracked changes or conflicts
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
        if (statusResult.ExitKind != GitProcessExitKind.Exited || statusResult.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (!TryInspectPorcelainStatusZ(statusResult.Stdout, _isWindows, out var firstDirtyPath))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (firstDirtyPath is not null)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.DirtyWorkingTree, firstDirtyPath);

        // Guard 4: untracked/ignored & file/dir/ancestor collisions against newly placed files on targetRef
        var diffAddedResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["diff", "--no-renames", "--name-only", "--diff-filter=A", "-z", "HEAD", targetRef, "--"],
                GitLimits.SwitchDiffTimeout,
                GitLimits.MaxSwitchDiffStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (diffAddedResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (diffAddedResult.ExitKind != GitProcessExitKind.Exited || diffAddedResult.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (!TryParseNulPaths(diffAddedResult.StdoutBytes, out var addedPaths))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        foreach (var relPath in addedPaths)
        {
            if (!GitPathHelper.TryValidateRepoRelativePath(relPath, out var validated, _isWindows))
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed, relPath);

            // Leaf collision (file, directory, or symlink including broken symlinks)
            var fullPath = GitPathHelper.CombineRepoRelativePath(repo.RepoRootPath, validated);
            var leafProbe = _probePath(fullPath);
            if (leafProbe.Exists || leafProbe.IsSymlink)
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision, validated);

            // Ancestor file/symlink <-> directory collision
            foreach (var ancestorPath in GitPathHelper.EnumerateAncestorPaths(repo.RepoRootPath, validated))
            {
                var ancestorProbe = _probePath(ancestorPath);
                if (ancestorProbe.IsSymlink || (ancestorProbe.Exists && !ancestorProbe.IsDirectory))
                    return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision, validated);
            }
        }

        return GitBranchSwitchSafetyResult.Safe;
    }

    public async Task<bool> CheckIndexLockExistsAsync(string executable, GitRepositoryInfo repo, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);

        var result = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["rev-parse", "--git-path", "index.lock"],
                GitLimits.ProbeTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (result.ExitKind != GitProcessExitKind.Exited || result.ExitCode != 0)
            return false;

        var line = result.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(line))
            return false;

        var full = Path.GetFullPath(line, repo.RepoRootPath);
        return _probePath(full).Exists;
    }

    private static bool IsValidBranchNameInput(string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return false;
        foreach (var ch in branchName)
        {
            if (char.IsControl(ch))
                return false;
        }
        return true;
    }

    private static bool IsValidRemoteTargetComponent(string? value)
    {
        if (!IsValidBranchNameInput(value))
            return false;
        return value![0] != '-' && !value.Contains("@{", StringComparison.Ordinal);
    }

    internal static bool TryInspectPorcelainStatusZ(string stdout, bool isWindows, out string? firstDirtyPath)
    {
        firstDirtyPath = null;
        if (string.IsNullOrEmpty(stdout))
            return true;

        var span = stdout.AsSpan();
        var index = 0;
        var parsedEntries = 0;

        while (index < span.Length)
        {
            var nextNull = span[index..].IndexOf('\0');
            if (nextNull < 0)
                return false;

            var record = span.Slice(index, nextNull);
            index += nextNull + 1;

            if (record.Length < 4 || record[2] != ' ')
                return false;

            var x = record[0];
            var y = record[1];
            if (!IsValidStatusChar(x) || !IsValidStatusChar(y) || (x == ' ' && y == ' '))
                return false;

            var isUntrackedOrIgnored = (x == '?' && y == '?') || (x == '!' && y == '!');
            var rawPath = record[3..].ToString();
            var pathForValidation = isUntrackedOrIgnored && rawPath.EndsWith('/')
                ? rawPath[..^1]
                : rawPath;

            if (!GitPathHelper.TryValidateRepoRelativePath(pathForValidation, out var validatedPath, isWindows))
                return false;

            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                if (index >= span.Length)
                    return false;

                var oldNull = span[index..].IndexOf('\0');
                if (oldNull < 0)
                    return false;

                var originalRaw = span.Slice(index, oldNull).ToString();
                index += oldNull + 1;

                if (!GitPathHelper.TryValidateRepoRelativePath(originalRaw, out _, isWindows))
                    return false;
            }

            parsedEntries++;
            if (parsedEntries > GitLimits.MaxStatusEntries)
                return false;

            if (!isUntrackedOrIgnored)
                firstDirtyPath ??= validatedPath;
        }

        return true;

        static bool IsValidStatusChar(char c) => c is ' ' or 'M' or 'T' or 'A' or 'D' or 'R' or 'C' or 'U' or '?' or '!';
    }

    private async Task<GitBranchSwitchSafetyResult> EvaluateExternalFilterGuardAsync(
        string executable,
        GitRepositoryInfo repo,
        string targetRef,
        CancellationToken ct)
    {
        var globalAndLocalResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--null", "--get-regexp", @"^filter\..*\.(smudge|process)$"],
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (globalAndLocalResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (globalAndLocalResult.ExitKind == GitProcessExitKind.Exited
            && globalAndLocalResult.ExitCode == 1
            && globalAndLocalResult.StdoutBytes.Length == 0)
        {
            return GitBranchSwitchSafetyResult.Safe;
        }

        if (globalAndLocalResult.ExitKind != GitProcessExitKind.Exited || globalAndLocalResult.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (!TryDetectConfiguredFilters(globalAndLocalResult.StdoutBytes, out var activeFilterKeys))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (activeFilterKeys.Count == 0)
            return GitBranchSwitchSafetyResult.Safe;

        // Repo-local filter configuration always blocks regardless of .gitattributes.
        var localFilterResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--local", "--null", "--get-regexp", @"^filter\..*\.(smudge|process)$"],
                GitLimits.SwitchGuardTimeout,
                GitLimits.StdoutMaxBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (localFilterResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (localFilterResult.ExitKind == GitProcessExitKind.Exited
            && localFilterResult.ExitCode == 1
            && localFilterResult.StdoutBytes.Length == 0)
        {
            // System/global filter only; allow switch only if no changed file uses any filter attribute
            // and .gitattributes itself is untouched by the switch.
        }
        else if (localFilterResult.ExitKind == GitProcessExitKind.Exited && localFilterResult.ExitCode == 0)
        {
            if (!TryDetectConfiguredFilters(localFilterResult.StdoutBytes, out var localFilterKeys))
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);
            if (localFilterKeys.Count > 0)
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.ExternalFilterConfigured, localFilterKeys[0]);
        }
        else
        {
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);
        }

        var allDiffResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["diff", "--no-renames", "--name-only", "-z", "HEAD", targetRef, "--"],
                GitLimits.SwitchDiffTimeout,
                GitLimits.MaxSwitchDiffStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (allDiffResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (allDiffResult.ExitKind != GitProcessExitKind.Exited || allDiffResult.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (allDiffResult.StdoutBytes.Length == 0)
            return GitBranchSwitchSafetyResult.Safe;

        if (!TryParseNulPaths(allDiffResult.StdoutBytes, out var changedPaths))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        foreach (var changedPath in changedPaths)
        {
            if (!GitPathHelper.TryValidateRepoRelativePath(changedPath, out var validChangedPath, _isWindows))
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed, changedPath);
            if (IsGitAttributesPath(validChangedPath, _isWindows))
                return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.ExternalFilterConfigured, activeFilterKeys[0]);
        }

        var checkAttrResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["check-attr", "-z", "filter", "--stdin"],
                GitLimits.SwitchDiffTimeout,
                GitLimits.MaxSwitchDiffStdoutBytes,
                GitLimits.StderrMaxBytes,
                StdinBytes: allDiffResult.StdoutBytes),
            ct).ConfigureAwait(false);

        if (checkAttrResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);
        if (checkAttrResult.ExitKind != GitProcessExitKind.Exited || checkAttrResult.ExitCode != 0)
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (!TryFindActiveFilterAttribute(checkAttrResult.StdoutBytes, changedPaths.Count, out var activeAttrValue))
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.SafetyCheckFailed);

        if (activeAttrValue is not null)
        {
            var detail = string.Equals(activeAttrValue, "set", StringComparison.Ordinal)
                ? activeFilterKeys[0]
                : $"filter.{activeAttrValue}";
            return GitBranchSwitchSafetyResult.Block(GitBranchSwitchBlockReason.ExternalFilterConfigured, detail);
        }

        return GitBranchSwitchSafetyResult.Safe;
    }

    internal static bool TryDetectConfiguredFilters(byte[] stdoutBytes, out List<string> activeFilterKeys)
    {
        activeFilterKeys = [];
        var orderedKeys = new List<string>();
        var latestValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var span = stdoutBytes.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            var nulIndex = span[pos..].IndexOf((byte)0);
            if (nulIndex < 0)
                return false;

            var record = span.Slice(pos, nulIndex);
            pos += nulIndex + 1;

            var newlineIndex = record.IndexOf((byte)'\n');
            if (newlineIndex < 0)
                return false;

            var key = Utf8.GetString(record[..newlineIndex]).Trim();
            var value = Utf8.GetString(record[(newlineIndex + 1)..]);
            if (!latestValues.ContainsKey(key))
                orderedKeys.Add(key);
            latestValues[key] = value;
        }

        foreach (var key in orderedKeys)
        {
            if (!string.IsNullOrWhiteSpace(latestValues[key]))
                activeFilterKeys.Add(key);
        }
        return true;
    }

    internal static bool TryFindActiveFilterAttribute(
        byte[] stdoutBytes,
        int expectedPathCount,
        out string? activeFilterValue)
    {
        activeFilterValue = null;
        if (expectedPathCount == 0)
            return stdoutBytes.Length == 0;

        var span = stdoutBytes.AsSpan();
        var pos = 0;
        var entryCount = 0;
        while (pos < span.Length)
        {
            if (!TryReadNulField(span, ref pos, out _)
                || !TryReadNulField(span, ref pos, out var attrBytes)
                || !TryReadNulField(span, ref pos, out var valueBytes))
            {
                return false;
            }

            var attr = Utf8.GetString(attrBytes);
            if (!string.Equals(attr, "filter", StringComparison.Ordinal))
                return false;

            entryCount++;
            var value = Utf8.GetString(valueBytes);
            if (!string.Equals(value, "unspecified", StringComparison.Ordinal)
                && !string.Equals(value, "unset", StringComparison.Ordinal))
            {
                activeFilterValue ??= value;
            }
        }

        return entryCount == expectedPathCount;
    }

    private static bool TryReadNulField(ReadOnlySpan<byte> span, ref int pos, out ReadOnlySpan<byte> field)
    {
        if (pos >= span.Length)
        {
            field = default;
            return false;
        }

        var nulIndex = span[pos..].IndexOf((byte)0);
        if (nulIndex < 0)
        {
            field = default;
            return false;
        }

        field = span.Slice(pos, nulIndex);
        pos += nulIndex + 1;
        return true;
    }

    private static bool IsGitAttributesPath(string repoRelativePath, bool isWindows)
    {
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(repoRelativePath, ".gitattributes", comparison)
            || repoRelativePath.EndsWith("/.gitattributes", comparison);
    }

    private static bool TryParseNulPaths(byte[] stdoutBytes, out List<string> paths)
    {
        paths = [];
        if (stdoutBytes.Length == 0)
            return true;

        var span = stdoutBytes.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            var nulIndex = span[pos..].IndexOf((byte)0);
            if (nulIndex < 0)
                return false;

            var item = Utf8.GetString(span.Slice(pos, nulIndex));
            pos += nulIndex + 1;
            paths.Add(item);
        }
        return true;
    }
}
