using System.Text;

namespace CodeView.Git;

internal sealed record GitFetchGuardOutcome(
    bool IsAllowed,
    bool ShouldSkipSkipFetchAll,
    GitFetchErrorKind ErrorKind,
    string? Detail = null)
{
    public static readonly GitFetchGuardOutcome Allowed = new(true, false, GitFetchErrorKind.None);
    public static readonly GitFetchGuardOutcome SkipFetchAll = new(false, true, GitFetchErrorKind.None);
    public static GitFetchGuardOutcome Block(GitFetchErrorKind kind, string? detail = null) =>
        new(false, false, kind, detail);
}

internal sealed class GitRemoteFetchGuard(
    IGitProcessRunner runner,
    bool? isWindows = null,
    Func<string, bool>? fileExists = null,
    Func<string, bool>? directoryExists = null)
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly HashSet<string> MacOsAllowedCredentialHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "osxkeychain",
        "manager",
        "manager-core"
    };
    private static readonly HashSet<string> WindowsAllowedCredentialHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "manager",
        "manager-core",
        "wincred"
    };

    private readonly IGitProcessRunner _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();
    private readonly Func<string, bool> _fileExists = fileExists ?? File.Exists;
    private readonly Func<string, bool> _directoryExists = directoryExists ?? Directory.Exists;

    public async Task<GitFetchGuardOutcome> EvaluateGlobalCredentialAndLocalConfigAsync(
        string executable,
        GitRepositoryInfo repo,
        CancellationToken ct,
        string? trustedExecPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);
        ct.ThrowIfCancellationRequested();

        // 1. Block any non-empty repo-local external execution settings unconditionally.
        var localExternal = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--local", "--null", "--get-regexp", @"^(credential(\..+)?\.helper|core\.sshcommand|core\.askpass|remote\..+\.uploadpack)$"],
                GitLimits.FetchGuardTimeout,
                GitLimits.MaxFetchGuardStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (localExternal.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (localExternal.ExitKind == GitProcessExitKind.Exited
            && localExternal.ExitCode == 1
            && localExternal.StdoutBytes.Length == 0)
        {
            // No repo-local external execution settings.
        }
        else if (localExternal.ExitKind == GitProcessExitKind.Exited && localExternal.ExitCode == 0)
        {
            if (!TryParseConfigKeyValueNull(localExternal.StdoutBytes, out var localEntries))
                return GitFetchGuardOutcome.Block(GitFetchErrorKind.LocalExternalConfigBlocked, "config-parse");

            foreach (var (key, value) in localEntries)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return GitFetchGuardOutcome.Block(GitFetchErrorKind.LocalExternalConfigBlocked, key);
            }
        }
        else
        {
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.LocalExternalConfigBlocked, "config-read");
        }

        // 2. Validate effective global/system credential.helper values against strict OS keyring allowlist.
        var helpers = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--null", "--get-regexp", @"^credential(\..+)?\.helper$"],
                GitLimits.FetchGuardTimeout,
                GitLimits.MaxFetchGuardStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (helpers.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (helpers.ExitKind == GitProcessExitKind.Exited
            && helpers.ExitCode == 1
            && helpers.StdoutBytes.Length == 0)
        {
            return GitFetchGuardOutcome.Allowed;
        }

        if (helpers.ExitKind != GitProcessExitKind.Exited || helpers.ExitCode != 0)
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.CredentialHelperNotAllowed, "config-read");

        if (!TryValidateCredentialHelpers(helpers.StdoutBytes, _isWindows, out var blockedHelper, out var allowedHelpers))
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.CredentialHelperNotAllowed, blockedHelper);

        foreach (var helperName in allowedHelpers)
        {
            if (!TryResolveTrustedCredentialHelper(helperName, _isWindows, executable, trustedExecPath, _fileExists, _directoryExists, out _))
                return GitFetchGuardOutcome.Block(GitFetchErrorKind.CredentialHelperNotAllowed, helperName);
        }

        return GitFetchGuardOutcome.Allowed;
    }

    public async Task<GitFetchGuardOutcome> EvaluateRemoteTargetAsync(
        string executable,
        GitRepositoryInfo repo,
        string remoteName,
        bool respectSkipFetchAll,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(repo);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(remoteName) || remoteName[0] == '-' || ContainsControl(remoteName))
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.InvalidRemoteName, remoteName);

        // 1. Respect remote.<name>.skipFetchAll when fetching "all remotes".
        if (respectSkipFetchAll)
        {
            var skipResult = await _runner.RunAsync(
                new GitProcessRequest(
                    executable,
                    repo.RepoRootPath,
                    ["config", "--bool", "--get", "--", $"remote.{remoteName}.skipFetchAll"],
                    GitLimits.FetchGuardTimeout,
                    GitLimits.MaxFetchGuardStdoutBytes,
                    GitLimits.StderrMaxBytes),
                ct).ConfigureAwait(false);

            if (skipResult.ExitKind == GitProcessExitKind.Cancelled)
                throw new OperationCanceledException(ct);

            if (skipResult.ExitKind == GitProcessExitKind.Exited && skipResult.ExitCode == 0)
            {
                if (string.Equals(skipResult.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                    return GitFetchGuardOutcome.SkipFetchAll;
            }
            else if (!(skipResult.ExitKind == GitProcessExitKind.Exited && skipResult.ExitCode == 1))
            {
                return GitFetchGuardOutcome.Block(GitFetchErrorKind.Failed, $"remote.{remoteName}.skipFetchAll");
            }
        }

        // 2. Check remote.<name>.uploadpack across ALL config scopes (global/system/local).
        var uploadPackResult = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--get", "--", $"remote.{remoteName}.uploadpack"],
                GitLimits.FetchGuardTimeout,
                GitLimits.MaxFetchGuardStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (uploadPackResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (uploadPackResult.ExitKind == GitProcessExitKind.Exited && uploadPackResult.ExitCode == 1 && string.IsNullOrEmpty(uploadPackResult.Stdout))
        {
            // Default git-upload-pack.
        }
        else if (uploadPackResult.ExitKind == GitProcessExitKind.Exited && uploadPackResult.ExitCode == 0)
        {
            var value = uploadPackResult.Stdout.Trim();
            if (!string.Equals(value, "git-upload-pack", StringComparison.Ordinal))
                return GitFetchGuardOutcome.Block(GitFetchErrorKind.UnsafeUploadPackBlocked, $"remote.{remoteName}.uploadpack");
        }
        else
        {
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.UnsafeUploadPackBlocked, $"remote.{remoteName}.uploadpack");
        }

        // 3. Reject mirror remotes.
        var mirrorResult = await _runner.RunAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--bool", "--get", "--", $"remote.{remoteName}.mirror"],
                GitLimits.FetchGuardTimeout,
                GitLimits.MaxFetchGuardStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (mirrorResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (mirrorResult.ExitKind == GitProcessExitKind.Exited && mirrorResult.ExitCode == 0)
        {
            if (string.Equals(mirrorResult.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                return GitFetchGuardOutcome.Block(GitFetchErrorKind.MirrorRemoteNotSupported, remoteName);
        }
        else if (!(mirrorResult.ExitKind == GitProcessExitKind.Exited && mirrorResult.ExitCode == 1))
        {
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.MirrorRemoteNotSupported, remoteName);
        }

        // 4. Validate every configured fetch refspec (both source and destination namespaces + wildcards).
        var refspecResult = await _runner.RunBytesAsync(
            new GitProcessRequest(
                executable,
                repo.RepoRootPath,
                ["config", "--null", "--get-all", "--", $"remote.{remoteName}.fetch"],
                GitLimits.FetchGuardTimeout,
                GitLimits.MaxFetchGuardStdoutBytes,
                GitLimits.StderrMaxBytes),
            ct).ConfigureAwait(false);

        if (refspecResult.ExitKind == GitProcessExitKind.Cancelled)
            throw new OperationCanceledException(ct);

        if (refspecResult.ExitKind != GitProcessExitKind.Exited || refspecResult.ExitCode != 0 || refspecResult.StdoutBytes.Length == 0)
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.NonStandardRefspec, remoteName);

        if (!TryValidateFetchRefspecs(refspecResult.StdoutBytes, remoteName, out var invalidSpec))
            return GitFetchGuardOutcome.Block(GitFetchErrorKind.NonStandardRefspec, invalidSpec ?? remoteName);

        return GitFetchGuardOutcome.Allowed;
    }

    internal static bool TryValidateCredentialHelpers(byte[] stdoutBytes, bool isWindows, out string? blockedDetail) =>
        TryValidateCredentialHelpers(stdoutBytes, isWindows, out blockedDetail, out _);

    internal static bool TryValidateCredentialHelpers(
        byte[] stdoutBytes,
        bool isWindows,
        out string? blockedDetail,
        out List<string> allowedHelpers)
    {
        blockedDetail = null;
        allowedHelpers = [];
        if (!TryParseConfigKeyValueNull(stdoutBytes, out var entries))
        {
            blockedDetail = "config-parse";
            return false;
        }

        var effectiveByKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, rawValue) in entries)
        {
            if (!effectiveByKey.TryGetValue(key, out var list))
            {
                list = [];
                effectiveByKey[key] = list;
            }

            // Git treats an empty value as resetting previous values for that key.
            if (rawValue.Length == 0)
                list.Clear();
            else
                list.Add(rawValue);
        }

        var allowlist = isWindows ? WindowsAllowedCredentialHelpers : MacOsAllowedCredentialHelpers;
        var seenHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, values) in effectiveByKey)
        {
            foreach (var rawValue in values)
            {
                var value = rawValue.Trim();
                if (value.Length == 0)
                    continue;

                if (value[0] == '!'
                    || ContainsControl(value)
                    || value.Any(char.IsWhiteSpace)
                    || value.Contains('/')
                    || value.Contains('\\')
                    || value.Contains(':'))
                {
                    blockedDetail = GitBranchListParser.SanitizeSubject(value, 80);
                    return false;
                }

                // Explicitly reject store (plaintext file write) and cache (lingering daemon),
                // and require exact bare match against OS keyring helper allowlist.
                if (!allowlist.Contains(value))
                {
                    blockedDetail = GitBranchListParser.SanitizeSubject(value, 80);
                    return false;
                }

                if (seenHelpers.Add(value))
                    allowedHelpers.Add(value);
            }
        }

        return true;
    }

    internal static bool TryResolveTrustedCredentialHelper(
        string helperName,
        bool isWindows,
        string executablePath,
        string? trustedExecPath,
        Func<string, bool>? fileExists,
        Func<string, bool>? directoryExists,
        out string? resolvedPath)
    {
        resolvedPath = null;
        if (string.IsNullOrWhiteSpace(helperName))
            return false;

        var allowlist = isWindows ? WindowsAllowedCredentialHelpers : MacOsAllowedCredentialHelpers;
        if (!allowlist.Contains(helperName))
            return false;

        var exists = fileExists ?? File.Exists;
        var fileName = isWindows ? $"git-credential-{helperName}.exe" : $"git-credential-{helperName}";
        var trustedDirs = GitFetchProcessRunner.BuildTrustedDirectories(isWindows, executablePath, trustedExecPath, directoryExists);

        foreach (var dir in trustedDirs)
        {
            var candidate = Path.Combine(dir, fileName);
            try
            {
                if (exists(candidate))
                {
                    resolvedPath = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    internal static bool TryValidateFetchRefspecs(byte[] stdoutBytes, string remoteName, out string? invalidSpec)
    {
        invalidSpec = null;
        if (string.IsNullOrEmpty(remoteName) || stdoutBytes.Length == 0)
            return false;

        var expectedDstPrefix = $"refs/remotes/{remoteName}/";
        var span = stdoutBytes.AsSpan();
        var pos = 0;
        var positiveCount = 0;

        while (pos < span.Length)
        {
            var nulIndex = span[pos..].IndexOf((byte)0);
            if (nulIndex < 0)
            {
                invalidSpec = "unterminated";
                return false;
            }

            var spec = Utf8.GetString(span.Slice(pos, nulIndex)).Trim();
            pos += nulIndex + 1;

            if (spec.Length == 0)
            {
                invalidSpec = "empty";
                return false;
            }

            if (spec[0] == '^')
            {
                var negBody = spec[1..];
                if (!IsValidRefspecPattern(negBody, "refs/heads/", out _) || negBody.Contains(':'))
                {
                    invalidSpec = spec;
                    return false;
                }
                continue;
            }

            var body = spec[0] == '+' ? spec[1..] : spec;
            var colonIndex = body.IndexOf(':');
            if (colonIndex <= 0 || colonIndex >= body.Length - 1 || body.IndexOf(':', colonIndex + 1) >= 0)
            {
                invalidSpec = spec;
                return false;
            }

            var src = body[..colonIndex];
            var dst = body[(colonIndex + 1)..];

            if (!IsValidRefspecPattern(src, "refs/heads/", out var srcWildcards)
                || !IsValidRefspecPattern(dst, expectedDstPrefix, out var dstWildcards)
                || srcWildcards != dstWildcards)
            {
                invalidSpec = spec;
                return false;
            }

            var srcSuffix = src["refs/heads/".Length..];
            var dstSuffix = dst[expectedDstPrefix.Length..];
            if (!string.Equals(srcSuffix, dstSuffix, StringComparison.Ordinal))
            {
                invalidSpec = spec;
                return false;
            }

            positiveCount++;
        }

        if (positiveCount == 0)
        {
            invalidSpec = "no-positive-refspec";
            return false;
        }

        return true;
    }

    private static bool IsValidRefspecPattern(string pattern, string requiredPrefix, out int wildcardCount)
    {
        wildcardCount = 0;
        if (!pattern.StartsWith(requiredPrefix, StringComparison.Ordinal))
            return false;

        if (pattern.Length <= requiredPrefix.Length)
            return false;

        if (pattern.Contains("..", StringComparison.Ordinal)
            || pattern.Contains("@{", StringComparison.Ordinal)
            || pattern.EndsWith('/')
            || pattern.Any(char.IsWhiteSpace)
            || ContainsControl(pattern))
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '*')
            {
                wildcardCount++;
                if (wildcardCount > 1)
                    return false;
                if (i < requiredPrefix.Length)
                    return false;
            }
        }

        return true;
    }

    internal static bool TryParseConfigKeyValueNull(byte[] stdoutBytes, out List<(string Key, string Value)> entries)
    {
        entries = [];
        var span = stdoutBytes.AsSpan();
        var pos = 0;

        while (pos < span.Length)
        {
            var nulIndex = span[pos..].IndexOf((byte)0);
            if (nulIndex < 0)
                return false;

            var record = span.Slice(pos, nulIndex);
            pos += nulIndex + 1;

            var nlIndex = record.IndexOf((byte)'\n');
            if (nlIndex < 0)
                return false;

            var key = Utf8.GetString(record[..nlIndex]).Trim();
            var value = Utf8.GetString(record[(nlIndex + 1)..]);
            if (key.Length == 0)
                return false;

            entries.Add((key, value));
        }

        return true;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }
}
