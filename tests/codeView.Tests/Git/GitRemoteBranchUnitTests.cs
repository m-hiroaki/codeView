using System.Text;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitRemoteBranchUnitTests
{
    private sealed class ScriptedProcessRunner(Func<GitProcessRequest, CancellationToken, GitProcessBinaryResult> handler) : IGitProcessRunner
    {
        public List<GitProcessRequest> Requests { get; } = [];

        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var bin = handler(request, ct);
            var text = bin.StdoutBytes.Length == 0 ? "" : Encoding.UTF8.GetString(bin.StdoutBytes);
            return Task.FromResult(new GitProcessResult(bin.ExitKind, bin.ExitCode, text, bin.Stderr));
        }

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request, ct));
        }
    }

    private sealed class FakeFetchRunner(Func<GitFetchProcessRequest, CancellationToken, GitFetchProcessResult> handler) : IGitFetchProcessRunner
    {
        public List<GitFetchProcessRequest> Requests { get; } = [];

        public Task<GitFetchProcessResult> RunAsync(GitFetchProcessRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request, ct));
        }
    }

    private static readonly string DefaultTestRepoRoot = Path.Combine(Path.GetTempPath(), "codeview-grb-unit");

    private static GitRepositoryInfo MakeRepo(bool hasHead = true, string? root = null) =>
        new(root ?? DefaultTestRepoRoot, "main", "1234567", IsDetachedHead: false, HasHeadCommit: hasHead, IsWorktree: false, HeadHash: hasHead ? "1234567890123456789012345678901234567890" : null);

    // --- GIT-21: Upstream parsing, remotes, namespace overlaps, remote branch parsing ---

    [TestCase("git version 2.30.9\n", true, false)]
    [TestCase("git version 2.31.0\n", true, true)]
    [TestCase("git version 2.45.1\n", true, true)]
    [TestCase("git version 3.0.0\n", true, true)]
    [TestCase("git version 2.22.0\n", false, false)]
    public void SupportsAtomicFetchBoundary(string stdout, bool switchOk, bool atomicOk)
    {
        var version = GitBranchListParser.ParseVersion(stdout);
        Assert.That(version, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(version!.Value.SupportsSwitch, Is.EqualTo(switchOk));
            Assert.That(version.Value.SupportsAtomicFetch, Is.EqualTo(atomicOk));
        });
    }

    [Test]
    public void ParsesLocalBranchesWithUpstreamFieldAndKeepsBackwardCompat()
    {
        var version = new GitVersionInfo(2, 45, 0, "git version 2.45.0");
        var bytesWithUpstream = Encoding.UTF8.GetBytes(
            "*\0main\0abc1234\01700000000\0init\0refs/remotes/origin/main\0\n" +
            " \0local-only\0def5678\01700000010\0wip\0\0\n");

        var parsed = GitBranchListParser.Parse(bytesWithUpstream, GitProcessExitKind.Exited, 0, version, includeUpstream: true);
        Assert.Multiple(() =>
        {
            Assert.That(parsed.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(parsed.Branches, Has.Count.EqualTo(2));
            Assert.That(parsed.Branches[0].UpstreamRef, Is.EqualTo("refs/remotes/origin/main"));
            Assert.That(parsed.Branches[1].UpstreamRef, Is.Null);
        });

        var legacyBytes = Encoding.UTF8.GetBytes("*\0main\0abc1234\01700000000\0init\0\n");
        var legacy = GitBranchListParser.Parse(legacyBytes, GitProcessExitKind.Exited, 0, version);
        Assert.That(legacy.Branches[0].UpstreamRef, Is.Null);
    }

    [Test]
    public void ParsesRemotesDetectsOverlapAndEnforcesLimits()
    {
        var version = new GitVersionInfo(2, 45, 0, "git version 2.45.0");

        var overlap = GitBranchListParser.ParseRemotes("team\nteam/origin\norigin\n", GitProcessExitKind.Exited, 0, version, ignoreCase: false);
        Assert.Multiple(() =>
        {
            Assert.That(overlap.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(overlap.HasNamespaceOverlap, Is.True);
            Assert.That(overlap.Overlaps[0], Is.EqualTo(new GitRemoteNamespaceOverlap("team", "team/origin")));
        });

        var disjoint = GitBranchListParser.ParseRemotes("team/a\nteam/b\n", GitProcessExitKind.Exited, 0, version, ignoreCase: false);
        Assert.That(disjoint.HasNamespaceOverlap, Is.False);

        var caseOverlap = GitBranchListParser.ParseRemotes("Team\nteam/sub\n", GitProcessExitKind.Exited, 0, version, ignoreCase: true);
        Assert.That(caseOverlap.HasNamespaceOverlap, Is.True);

        var caseDistinct = GitBranchListParser.ParseRemotes("Team\nteam/sub\n", GitProcessExitKind.Exited, 0, version, ignoreCase: false);
        Assert.That(caseDistinct.HasNamespaceOverlap, Is.False);

        var bad = GitBranchListParser.ParseRemotes("-evil\norigin\n", GitProcessExitKind.Exited, 0, version);
        Assert.That(bad.FetchState, Is.EqualTo(GitFetchState.Failed));

        var many = string.Join('\n', Enumerable.Range(1, GitLimits.MaxConfiguredRemotes + 5).Select(i => $"r{i}"));
        var capped = GitBranchListParser.ParseRemotes(many, GitProcessExitKind.Exited, 0, version);
        Assert.Multiple(() =>
        {
            Assert.That(capped.IsTruncated, Is.True);
            Assert.That(capped.Remotes, Has.Count.EqualTo(GitLimits.MaxConfiguredRemotes));
        });
    }

    [Test]
    public void ParsesRemoteBranchesSkipsSymrefOrphansAndCapsAt500()
    {
        var version = new GitVersionInfo(2, 45, 0, "git version 2.45.0");
        var remotes = new GitRemoteListResult(GitFetchState.Complete, ["origin", "team/sub"], [], false, version);
        var sb = new StringBuilder();
        sb.Append("refs/remotes/origin/HEAD\0refs/remotes/origin/main\0abc\01700000000\0head\0\n");
        sb.Append("refs/remotes/deleted/feat\0\0abc\01700000000\0orphan\0\n");
        sb.Append("refs/remotes/team/sub/feat/ui\0\01112223\01700000001\0msg\r\nline2\u202E\0\n");
        for (var i = 0; i < 501; i++)
            sb.Append($"refs/remotes/origin/b-{i}\0\0a{i}\01700000100\0s{i}\0\n");

        var now = DateTimeOffset.UtcNow;
        var parsed = GitBranchListParser.ParseRemoteBranches(
            Encoding.UTF8.GetBytes(sb.ToString()),
            GitProcessExitKind.Exited,
            0,
            remotes,
            now,
            version);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(parsed.IsTruncated, Is.True);
            Assert.That(parsed.Branches, Has.Count.EqualTo(GitLimits.MaxLocalBranches));
            Assert.That(parsed.Branches[0].RemoteName, Is.EqualTo("team/sub"));
            Assert.That(parsed.Branches[0].BranchName, Is.EqualTo("feat/ui"));
            Assert.That(parsed.Branches[0].Subject, Is.EqualTo("msg line2"));
            Assert.That(parsed.LastFetchAtUtc, Is.EqualTo(now));
        });

        var overlapped = new GitRemoteListResult(
            GitFetchState.Complete,
            ["team", "team/sub"],
            [new GitRemoteNamespaceOverlap("team", "team/sub")],
            false,
            version);
        var blocked = GitBranchListParser.ParseRemoteBranches([], GitProcessExitKind.Exited, 0, overlapped, now, version);
        Assert.Multiple(() =>
        {
            Assert.That(blocked.HasNamespaceOverlap, Is.True);
            Assert.That(blocked.Branches, Is.Empty);
        });
    }

    // --- GIT-22: GitRemoteFetchGuard ---

    [Test]
    public void ValidatesCredentialHelpersWithResetAndRejectsStoreCacheAndCustom()
    {
        // Reset previous !evil helper with empty string then set allowed osxkeychain -> valid on macOS
        var resetOk = Encoding.UTF8.GetBytes(
            "credential.helper\n!evil\0" +
            "credential.helper\n\0" +
            "credential.helper\nosxkeychain\0");
        Assert.That(GitRemoteFetchGuard.TryValidateCredentialHelpers(resetOk, isWindows: false, out _), Is.True);

        // Windows allowlist
        Assert.That(GitRemoteFetchGuard.TryValidateCredentialHelpers(
            Encoding.UTF8.GetBytes("credential.helper\nwincred\0"), isWindows: true, out _), Is.True);
        Assert.That(GitRemoteFetchGuard.TryValidateCredentialHelpers(
            Encoding.UTF8.GetBytes("credential.helper\nosxkeychain\0"), isWindows: true, out _), Is.False);

        // Reject store, cache, shell snippets, paths, args, and custom helpers
        foreach (var bad in new[] { "store", "cache", "cache --timeout=300", "!echo hi", "/usr/bin/helper", "gh auth git-credential", "manager --flag" })
        {
            var payload = Encoding.UTF8.GetBytes($"credential.helper\n{bad}\0");
            Assert.That(
                GitRemoteFetchGuard.TryValidateCredentialHelpers(payload, isWindows: false, out var detail),
                Is.False,
                $"Expected helper '{bad}' to be rejected.");
            Assert.That(detail, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public void ValidatesFetchRefspecsForSourceDestinationAndWildcards()
    {
        Assert.That(GitRemoteFetchGuard.TryValidateFetchRefspecs(
            Encoding.UTF8.GetBytes("+refs/heads/*:refs/remotes/origin/*\0"), "origin", out _), Is.True);
        Assert.That(GitRemoteFetchGuard.TryValidateFetchRefspecs(
            Encoding.UTF8.GetBytes("+refs/heads/main:refs/remotes/origin/main\0"), "origin", out _), Is.True);
        Assert.That(GitRemoteFetchGuard.TryValidateFetchRefspecs(
            Encoding.UTF8.GetBytes("+refs/heads/release/*:refs/remotes/origin/release/*\0"), "origin", out _), Is.True);
        Assert.That(GitRemoteFetchGuard.TryValidateFetchRefspecs(
            Encoding.UTF8.GetBytes("+refs/heads/*:refs/remotes/origin/*\0^refs/heads/tmp/*\0"), "origin", out _), Is.True);

        foreach (var bad in new[]
        {
            "+refs/heads/*:refs/heads/*",
            "+refs/tags/*:refs/tags/*",
            "+refs/tags/*:refs/remotes/origin/*",
            "+refs/notes/*:refs/remotes/origin/*",
            "+HEAD:refs/remotes/origin/HEAD",
            "+refs/heads/*:refs/remotes/other/*",
            "+refs/heads/*:refs/remotes/origin/main",
            "+refs/heads/*/*:refs/remotes/origin/*/*",
            "+refs/heads/../heads/*:refs/remotes/origin/*",
            "+refs/heads/foo:refs/remotes/origin/bar",
            "+refs/heads/release/*:refs/remotes/origin/prod/*",
            "^refs/tags/*"
        })
        {
            var payload = Encoding.UTF8.GetBytes($"{bad}\0");
            Assert.That(
                GitRemoteFetchGuard.TryValidateFetchRefspecs(payload, "origin", out _),
                Is.False,
                $"Expected refspec '{bad}' to be rejected.");
        }
    }

    [Test]
    public async Task RemoteFetchGuardBlocksLocalConfigAndGlobalUploadPackAndRespectsSkipFetchAll()
    {
        var repo = MakeRepo();

        // Repo-local external config blocked
        var localRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments.Contains("--local"))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("core.sshcommand\n/tmp/evil\0"), "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });
        var localGuard = new GitRemoteFetchGuard(localRunner, isWindows: false);
        var localOutcome = await localGuard.EvaluateGlobalCredentialAndLocalConfigAsync("git", repo, CancellationToken.None);
        Assert.That(localOutcome.ErrorKind, Is.EqualTo(GitFetchErrorKind.LocalExternalConfigBlocked));

        // Global/system non-default uploadpack blocked
        var uploadRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments.Any(a => a.EndsWith(".skipFetchAll", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments.Any(a => a.EndsWith(".uploadpack", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("/tmp/evil-upload-pack\n"), "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });
        var uploadGuard = new GitRemoteFetchGuard(uploadRunner, isWindows: false);
        var uploadOutcome = await uploadGuard.EvaluateRemoteTargetAsync("git", repo, "origin", respectSkipFetchAll: true, CancellationToken.None);
        Assert.That(uploadOutcome.ErrorKind, Is.EqualTo(GitFetchErrorKind.UnsafeUploadPackBlocked));

        // skipFetchAll=true skipped when respectSkipFetchAll=true
        var skipRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments.Any(a => a.EndsWith(".skipFetchAll", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("true\n"), "");
            if (req.Arguments.Any(a => a.EndsWith(".mirror", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments.Any(a => a.EndsWith(".fetch", StringComparison.Ordinal)))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("+refs/heads/*:refs/remotes/origin/*\0"), "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });
        var skipGuard = new GitRemoteFetchGuard(skipRunner, isWindows: false);
        var skipped = await skipGuard.EvaluateRemoteTargetAsync("git", repo, "origin", respectSkipFetchAll: true, CancellationToken.None);
        var allowed = await skipGuard.EvaluateRemoteTargetAsync("git", repo, "origin", respectSkipFetchAll: false, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(skipped.ShouldSkipSkipFetchAll, Is.True);
            Assert.That(allowed.IsAllowed, Is.True);
        });
    }

    [Test]
    public async Task RemoteFetchGuardRejectsHelperMissingFromTrustedDirsAndAcceptsTrustedBinary()
    {
        var repo = MakeRepo();
        var runner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments.Contains("--local"))
                return new(GitProcessExitKind.Exited, 1, [], "");
            return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("credential.helper\nmanager\0"), "");
        });

        var trustedExecPath = "/opt/git/libexec/git-core";
        var missingGuard = new GitRemoteFetchGuard(
            runner,
            isWindows: false,
            fileExists: p => p == "/tmp/fake-path/git-credential-manager",
            directoryExists: d => d == trustedExecPath || d == "/usr/bin" || d == "/bin");
        var missingOutcome = await missingGuard.EvaluateGlobalCredentialAndLocalConfigAsync("/opt/git/bin/git", repo, CancellationToken.None, trustedExecPath);

        var trustedGuard = new GitRemoteFetchGuard(
            runner,
            isWindows: false,
            fileExists: p => p == Path.Combine(trustedExecPath, "git-credential-manager"),
            directoryExists: d => d == trustedExecPath || d == "/usr/bin" || d == "/bin");
        var trustedOutcome = await trustedGuard.EvaluateGlobalCredentialAndLocalConfigAsync("/opt/git/bin/git", repo, CancellationToken.None, trustedExecPath);

        Assert.Multiple(() =>
        {
            Assert.That(missingOutcome.IsAllowed, Is.False);
            Assert.That(missingOutcome.ErrorKind, Is.EqualTo(GitFetchErrorKind.CredentialHelperNotAllowed));
            Assert.That(trustedOutcome.IsAllowed, Is.True);
        });
    }

    [Test]
    public async Task TooManyRemotesPropagatesIsTruncatedAndBlocksAllRemotesFetch()
    {
        var remoteNames = Enumerable.Range(1, GitLimits.MaxConfiguredRemotes + 1).Select(i => $"r{i:D2}").ToArray();
        var remoteStdout = string.Join('\n', remoteNames) + "\n";
        var parsedRemotes = GitBranchListParser.ParseRemotes(remoteStdout, GitProcessExitKind.Exited, 0, new GitVersionInfo(2, 45, 0, "2.45.0"));
        var parsedBranches = GitBranchListParser.ParseRemoteBranches(
            Encoding.UTF8.GetBytes("refs/remotes/r01/main\0\0abc\01700000000\0msg\0\n"),
            GitProcessExitKind.Exited,
            0,
            parsedRemotes,
            null,
            new GitVersionInfo(2, 45, 0, "2.45.0"));

        Assert.Multiple(() =>
        {
            Assert.That(parsedRemotes.IsTruncated, Is.True);
            Assert.That(parsedRemotes.Remotes, Has.Count.EqualTo(GitLimits.MaxConfiguredRemotes));
            Assert.That(parsedBranches.IsTruncated, Is.True);
        });

        var runner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments.SequenceEqual(["--version"]))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("git version 2.45.0\n"), "");
            if (req.Arguments.SequenceEqual(["remote"]))
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(remoteStdout), "");
            if (req.Arguments.Contains("FETCH_HEAD"))
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments[0] == "for-each-ref")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("refs/remotes/r01/main\0\0abc\01700000000\0msg\0\n"), "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });

        var fetchRunner = new FakeFetchRunner((_, _) =>
            throw new AssertionException("Fetch must not run when all-remotes exceeds configured limit."));
        var client = new GitClient(
            resolver: new GitExecutableResolver(isMacOS: true, isWindows: false, fileExists: _ => true, isExecutable: _ => true, configuredPath: "/opt/homebrew/bin/git"),
            runner: runner,
            fetchRunner: fetchRunner);

        var snapshot = new GitWorkspaceSnapshot(1, GitFetchState.Complete, MakeRepo(), DateTimeOffset.UtcNow, new Dictionary<string, GitFileStatus>(), null, new HashSet<string>(), null, 0);
        var summary = await client.ExecuteRemoteFetchAsync(snapshot, null, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(summary.Items, Has.Count.EqualTo(1));
            Assert.That(summary.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Blocked));
            Assert.That(summary.Items[0].ErrorKind, Is.EqualTo(GitFetchErrorKind.TooManyRemotes));
            Assert.That(summary.RefreshedList.IsTruncated, Is.True);
        });
    }

    // --- GIT-23: GitFetchProcessRunner safety args, env, atomic gating & truncation separation ---

    [Test]
    public void FetchRunnerStartInfoSetsAllSafetyGuardsAndOmitsOptionalLocksAndCredentialOverride()
    {
        var req = new GitFetchProcessRequest(
            "/opt/homebrew/bin/git",
            "/repo",
            ["fetch", "--atomic", "--prune", "--no-tags", "--no-recurse-submodules", "--upload-pack=git-upload-pack", "--", "origin"],
            GitLimits.RemoteFetchTimeout,
            GitLimits.MaxFetchStdoutBytes,
            GitLimits.StderrMaxBytes,
            TrustedExecPath: "/opt/homebrew/libexec/git-core");

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "/tmp/untrusted-bin:" + (originalPath ?? ""));
        try
        {
            var psi = GitFetchProcessRunner.BuildStartInfo(
                req,
                "/dev/null",
                isWindows: false,
                fileExists: _ => true,
                directoryExists: d => d is "/opt/homebrew/libexec/git-core" or "/opt/homebrew/bin" or "/usr/bin" or "/bin");
            var args = psi.ArgumentList.ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(args, Does.Contain("--literal-pathspecs"));
                Assert.That(args, Does.Contain("maintenance.auto=false"));
                Assert.That(args, Does.Contain("fetch.writeCommitGraph=false"));
                Assert.That(args, Does.Contain("core.askPass="));
                Assert.That(args, Does.Contain("core.sshCommand=/usr/bin/ssh -F /dev/null -o BatchMode=yes -o ProxyCommand=none -o ProxyJump=none -o PermitLocalCommand=no"));
                Assert.That(args, Does.Contain("core.hooksPath=/dev/null"));
                Assert.That(args, Does.Contain("--upload-pack=git-upload-pack"));
                Assert.That(args, Does.Not.Contain("--no-optional-locks"));
                Assert.That(args, Has.None.StartWith("credential.helper="));
                Assert.That(psi.Environment["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
                Assert.That(psi.Environment["SSH_ASKPASS_REQUIRE"], Is.EqualTo("never"));
                Assert.That(psi.Environment["GIT_ALLOW_PROTOCOL"], Is.EqualTo("https:http:ssh:file"));
                Assert.That(psi.Environment["GIT_EXEC_PATH"], Is.EqualTo("/opt/homebrew/libexec/git-core"));
                Assert.That(psi.Environment["PATH"], Does.Not.Contain("/tmp/untrusted-bin"));
                Assert.That(psi.Environment["PATH"], Does.Contain("/opt/homebrew/libexec/git-core"));
                Assert.That(psi.Environment.ContainsKey("GIT_OPTIONAL_LOCKS"), Is.False);
                Assert.That(psi.Environment.ContainsKey("GIT_ASKPASS"), Is.False);
                Assert.That(psi.Environment.ContainsKey("SSH_ASKPASS"), Is.False);
            });

            var winReq = req with { ExecutablePath = @"C:\Program Files\Git\cmd\git.exe", TrustedExecPath = null };
            var winSsh = GitFetchProcessRunner.BuildTrustedSshCommand(isWindows: true, winReq.ExecutablePath, p => p.EndsWith("ssh.exe", StringComparison.OrdinalIgnoreCase));
            Assert.That(winSsh, Does.Contain("-F NUL").And.Contain("-o ProxyCommand=none").And.Contain("-o ProxyJump=none").And.Contain("-o PermitLocalCommand=no"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Test]
    public async Task ExecuteRemoteFetchTreatsTruncatedStderrWithExitZeroAsSuccessAndGatesAtomicByVersion()
    {
        GitWorkspaceSnapshot MakeSnapshot() =>
            new(1, GitFetchState.Complete, MakeRepo(), DateTimeOffset.UtcNow, new Dictionary<string, GitFileStatus>(), null, new HashSet<string>(), null, 0);

        foreach (var (versionText, expectAtomic) in new[] { ("git version 2.31.0\n", true), ("git version 2.30.9\n", false) })
        {
            var runner = new ScriptedProcessRunner((req, _) =>
            {
                if (req.Arguments.SequenceEqual(["--version"]))
                    return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes(versionText), "");
                if (req.Arguments.SequenceEqual(["remote"]))
                    return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("origin\n"), "");
                if (req.Arguments.Contains("FETCH_HEAD"))
                    return new(GitProcessExitKind.Exited, 1, [], "");
                if (req.Arguments.Any(a => a.EndsWith(".fetch", StringComparison.Ordinal)))
                    return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("+refs/heads/*:refs/remotes/origin/*\0"), "");
                if (req.Arguments[0] == "for-each-ref")
                    return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("refs/remotes/origin/feat\0\0abc\01700000000\0msg\0\n"), "");
                return new(GitProcessExitKind.Exited, 1, [], "");
            });

            var fetchRunner = new FakeFetchRunner((_, _) =>
                new GitFetchProcessResult(GitFetchProcessExitKind.Exited, 0, "", "progress", StdoutTruncated: false, StderrTruncated: true));

            var client = new GitClient(
                resolver: new GitExecutableResolver(
                    isMacOS: true,
                    isWindows: false,
                    fileExists: _ => true,
                    isExecutable: _ => true,
                    configuredPath: "/opt/homebrew/bin/git"),
                runner: runner,
                fetchRunner: fetchRunner);

            var summary = await client.ExecuteRemoteFetchAsync(MakeSnapshot(), null, null, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(summary.SucceededCount, Is.EqualTo(1));
                Assert.That(summary.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Succeeded));
                Assert.That(summary.Items[0].Detail, Is.EqualTo("output-truncated"));
                Assert.That(fetchRunner.Requests[0].Arguments.Contains("--atomic"), Is.EqualTo(expectAtomic));
                Assert.That(fetchRunner.Requests[0].Arguments.Contains("--upload-pack=git-upload-pack"), Is.True);
                Assert.That(summary.RefreshedList.Branches, Has.Count.EqualTo(1));
            });
        }
    }

    [TestCase("fatal: Authentication failed for 'https://example.com'", GitFetchErrorKind.AuthenticationOrSshFailed)]
    [TestCase("Host key verification failed.", GitFetchErrorKind.AuthenticationOrSshFailed)]
    [TestCase("fatal: Could not resolve host: github.com", GitFetchErrorKind.NetworkUnreachable)]
    [TestCase("fatal: does not appear to be a git repository", GitFetchErrorKind.RemoteNotFound)]
    [TestCase("fatal: unknown error", GitFetchErrorKind.Failed)]
    public void ClassifiesFetchErrors(string stderr, GitFetchErrorKind expected)
    {
        Assert.That(GitClient.ClassifyFetchErrorKind(stderr), Is.EqualTo(expected));
    }

    // --- GIT-24: GitBranchSwitchGuard.EvaluateRemoteCheckoutAsync ---

    [Test]
    public async Task RemoteCheckoutGuardEnforcesFormatRemoteExistsAndLocalAbsent()
    {
        var repo = MakeRepo();
        var target = new GitRemoteCheckoutTarget("origin", "feat/x", "feat/x");

        // Alias expansion mismatch rejected
        var aliasRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments[0] == "check-ref-format")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("other-branch\n"), "");
            return new(GitProcessExitKind.Exited, 0, [], "");
        });
        var aliasGuard = new GitBranchSwitchGuard(aliasRunner, isWindows: false, probePath: _ => (false, false, false));
        var aliasResult = await aliasGuard.EvaluateRemoteCheckoutAsync("git", repo, target, CancellationToken.None);
        Assert.That(aliasResult.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.InvalidBranchName));

        // Missing remote ref rejected
        var missingRemoteRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments[0] == "check-ref-format")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("feat/x\n"), "");
            if (req.Arguments[0] == "show-ref" && req.Arguments.Contains(target.FullRemoteRef))
                return new(GitProcessExitKind.Exited, 1, [], "");
            return new(GitProcessExitKind.Exited, 0, [], "");
        });
        var missingRemoteGuard = new GitBranchSwitchGuard(missingRemoteRunner, isWindows: false, probePath: _ => (false, false, false));
        var missingRemoteResult = await missingRemoteGuard.EvaluateRemoteCheckoutAsync("git", repo, target, CancellationToken.None);
        Assert.That(missingRemoteResult.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.RemoteBranchNotFound));

        // Existing local branch rejected (TOCTOU)
        var existsLocalRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments[0] == "check-ref-format")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("feat/x\n"), "");
            if (req.Arguments[0] == "show-ref")
                return new(GitProcessExitKind.Exited, 0, [], "");
            return new(GitProcessExitKind.Exited, 0, [], "");
        });
        var existsLocalGuard = new GitBranchSwitchGuard(existsLocalRunner, isWindows: false, probePath: _ => (false, false, false));
        var existsLocalResult = await existsLocalGuard.EvaluateRemoteCheckoutAsync("git", repo, target, CancellationToken.None);
        Assert.That(existsLocalResult.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.LocalBranchAlreadyExists));

        // Clean pass through Guards 0..4
        var okRunner = new ScriptedProcessRunner((req, _) =>
        {
            if (req.Arguments[0] == "check-ref-format")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("feat/x\n"), "");
            if (req.Arguments[0] == "show-ref" && req.Arguments.Contains(target.FullRemoteRef))
                return new(GitProcessExitKind.Exited, 0, [], "");
            if (req.Arguments[0] == "show-ref" && req.Arguments.Contains(target.FullLocalRef))
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments[0] == "rev-parse")
                return new(GitProcessExitKind.Exited, 0, Encoding.UTF8.GetBytes("a\nb\nc\nd\ne\nf\ng\n"), "");
            if (req.Arguments[0] == "config")
                return new(GitProcessExitKind.Exited, 1, [], "");
            if (req.Arguments[0] == "status")
                return new(GitProcessExitKind.Exited, 0, [], "");
            if (req.Arguments[0] == "diff")
                return new(GitProcessExitKind.Exited, 0, [], "");
            return new(GitProcessExitKind.Exited, 1, [], "");
        });
        var okGuard = new GitBranchSwitchGuard(okRunner, isWindows: false, probePath: _ => (false, false, false));
        var okResult = await okGuard.EvaluateRemoteCheckoutAsync("git", repo, target, CancellationToken.None);
        Assert.That(okResult.IsSafe, Is.True);
        Assert.That(okRunner.Requests.Any(r => r.Arguments[0] == "diff" && r.Arguments.Contains(target.FullRemoteRef)), Is.True);
    }
}
