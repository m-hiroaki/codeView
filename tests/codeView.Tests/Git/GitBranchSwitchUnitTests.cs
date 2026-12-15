using System.Text;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitBranchSwitchUnitTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "codeview-gbs-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch (Exception) { }
            }
            try { Directory.Delete(_tempDir, recursive: true); }
            catch (Exception) { }
        }
    }

    // --- GIT-17: Version probe parsing & Git 2.23+ gating ---

    [TestCase("git version 2.23.0\n", 2, 23, 0, true)]
    [TestCase("git version 2.45.2.windows.1\r\n", 2, 45, 2, true)]
    [TestCase("git version 2.54.0 (Apple Git-157)\n", 2, 54, 0, true)]
    [TestCase("git version 3.0.0\n", 3, 0, 0, true)]
    [TestCase("git version 2.22.9\n", 2, 22, 9, false)]
    [TestCase("git version 1.9.5\n", 1, 9, 5, false)]
    public void ParsesGitVersionStringsAndSupportsSwitchBoundary(
        string stdout, int expectedMajor, int expectedMinor, int expectedPatch, bool expectedSupported)
    {
        var parsed = GitBranchListParser.ParseVersion(stdout);
        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Value.Major, Is.EqualTo(expectedMajor));
            Assert.That(parsed.Value.Minor, Is.EqualTo(expectedMinor));
            Assert.That(parsed.Value.Patch, Is.EqualTo(expectedPatch));
            Assert.That(parsed.Value.SupportsSwitch, Is.EqualTo(expectedSupported));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not git output")]
    [TestCase("git version abc.def")]
    public void ReturnsNullForMalformedGitVersionOutput(string? stdout)
    {
        Assert.That(GitBranchListParser.ParseVersion(stdout), Is.Null);
    }

    [Test]
    public async Task GitBelow223DisablesBranchSwitchWithoutBreakingPhase1()
    {
        var runner = new FakeRunner(req =>
        {
            var cmd = req.Arguments[0];
            return cmd switch
            {
                "--version" => new GitProcessResult(GitProcessExitKind.Exited, 0, "git version 2.22.1\n", ""),
                "rev-parse" when req.Arguments.Contains("--is-inside-work-tree") =>
                    new GitProcessResult(GitProcessExitKind.Exited, 0, $"{_tempDir}\ntrue\n", ""),
                "symbolic-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, "main\n", ""),
                "rev-parse" => new GitProcessResult(GitProcessExitKind.Exited, 0, "abc1234\n", ""),
                _ => new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")
            };
        });

        var client = new GitClient(CreateStubResolver(), runner, isPathInsideRepo: (_, _) => true, hasGitMarker: _ => true);
        var snapshot = await client.FetchWorkspaceSnapshotAsync(1, CodeView.Contracts.SourcePath.Create(_tempDir, _tempDir), CancellationToken.None);
        var branchList = await client.FetchLocalBranchesAsync(snapshot, CancellationToken.None);
        var (safety, _) = await client.CheckBranchSwitchSafetyAsync(snapshot, "feat", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(branchList.IsVersionUnsupported, Is.True);
            Assert.That(branchList.FetchState, Is.EqualTo(GitFetchState.NotAvailable));
            Assert.That(safety.IsSafe, Is.False);
            Assert.That(safety.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UnsupportedGitVersion));
        });
    }

    // --- GIT-17: for-each-ref NUL parsing, 500/501 truncation, subject sanitization ---

    [Test]
    public void ParsesForEachRefNulDelimitedEntriesDetects501TruncationAndSanitizesSubject()
    {
        var version = new GitVersionInfo(2, 45, 0, "git version 2.45.0");
        var raw = new MemoryStream();
        void WriteRecord(string head, string name, string hash, long unix, string subject, string lineEnding = "\n")
        {
            var bytes = Encoding.UTF8.GetBytes($"{head}\0{name}\0{hash}\0{unix}\0{subject}\0{lineEnding}");
            raw.Write(bytes);
        }

        // Control chars + bidi isolate/override + long text > 200 chars in first record
        var nastySubject = "Fix\tbug\r\nin \u202Eparser\u202C   " + new string('あ', 210);
        WriteRecord("*", "main", "1111111", 1700000100, nastySubject, "\r\n");
        WriteRecord(" ", "feat/test", "2222222", 1700000000, "second commit", "\n");

        var normalResult = GitBranchListParser.Parse(raw.ToArray(), GitProcessExitKind.Exited, 0, version);
        Assert.Multiple(() =>
        {
            Assert.That(normalResult.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(normalResult.IsTruncated, Is.False);
            Assert.That(normalResult.Branches, Has.Count.EqualTo(2));
            Assert.That(normalResult.Branches[0].IsCurrent, Is.True);
            Assert.That(normalResult.Branches[0].Name, Is.EqualTo("main"));
            Assert.That(normalResult.Branches[0].Subject, Does.StartWith("Fix bug in parser "));
            Assert.That(normalResult.Branches[0].Subject.Length, Is.LessThanOrEqualTo(GitLimits.MaxBranchSubjectChars));
            Assert.That(normalResult.Branches[0].Subject.Any(c => char.IsControl(c) || c == '\u202E' || c == '\u202C'), Is.False);
            Assert.That(normalResult.Branches[1].IsCurrent, Is.False);
            Assert.That(normalResult.Branches[1].Name, Is.EqualTo("feat/test"));
        });

        // 501st entry triggers IsTruncated = true and retains exactly 500 entries
        raw.SetLength(0);
        for (var i = 0; i < 501; i++)
            WriteRecord(i == 0 ? "*" : " ", $"b-{i}", $"{i:x7}", 1700000000 - i, $"msg {i}");

        var capped = GitBranchListParser.Parse(raw.ToArray(), GitProcessExitKind.Exited, 0, version);
        Assert.Multiple(() =>
        {
            Assert.That(capped.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(capped.IsTruncated, Is.True);
            Assert.That(capped.Branches, Has.Count.EqualTo(500));
            Assert.That(capped.Branches[0].Name, Is.EqualTo("b-0"));
            Assert.That(capped.Branches[499].Name, Is.EqualTo("b-499"));
        });

        // Out-of-range unix committer date does NOT crash parser (falls back to null)
        raw.SetLength(0);
        WriteRecord("*", "main", "1111111", long.MaxValue, "extreme future");
        WriteRecord(" ", "old", "2222222", -999999999999L, "extreme past");
        var outOfRange = GitBranchListParser.Parse(raw.ToArray(), GitProcessExitKind.Exited, 0, version);
        Assert.Multiple(() =>
        {
            Assert.That(outOfRange.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(outOfRange.Branches, Has.Count.EqualTo(2));
            Assert.That(outOfRange.Branches[0].CommitterDateUtc, Is.Null);
            Assert.That(outOfRange.Branches[1].CommitterDateUtc, Is.Null);
        });

        // Malformed output fails closed
        var malformed = GitBranchListParser.Parse(Encoding.UTF8.GetBytes("*\0main\0hash\0"), GitProcessExitKind.Exited, 0, version);
        Assert.That(malformed.FetchState, Is.EqualTo(GitFetchState.Failed));
    }

    // --- GIT-17: GitWriteProcessRunner safety arguments, sentinel handle lock, and non-kill 30s behavior ---

    [Test]
    public void WriteRunnerOmitsNoOptionalLocksSetsHooksPathAndLocksWindowsSentinelFile()
    {
        var req = new GitWriteProcessRequest(
            "git",
            _tempDir,
            ["switch", "--no-guess", "--no-recurse-submodules", "--", "main"],
            TimeSpan.FromSeconds(30),
            1024 * 1024,
            64 * 1024);

        var startInfo = GitWriteProcessRunner.BuildStartInfo(req, @"C:\Users\test\AppData\Local\codeView\git-no-hooks");
        Assert.Multiple(() =>
        {
            Assert.That(startInfo.ArgumentList, Does.Not.Contain("--no-optional-locks"));
            Assert.That(startInfo.Environment.ContainsKey("GIT_OPTIONAL_LOCKS"), Is.False);
            Assert.That(startInfo.Environment["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
            Assert.That(startInfo.Environment["GIT_NO_LAZY_FETCH"], Is.EqualTo("1"));
            Assert.That(startInfo.ArgumentList, Does.Contain("--literal-pathspecs"));
            Assert.That(startInfo.ArgumentList, Does.Contain(@"core.hooksPath=C:\Users\test\AppData\Local\codeView\git-no-hooks"));
        });

        // Verify sentinel file locking behavior directly:
        // While FileStream holds (FileShare.Read only), creating "<sentinel>/post-checkout" MUST throw,
        // and re-opening for write/delete MUST throw IOException (sharing violation on Windows / regular file check).
        var sentinelPath = Path.Combine(_tempDir, "cache", "git-no-hooks");
        Assert.That(GitWriteProcessRunner.TryAcquireDisabledHooksHandle(
            isWindows: true,
            windowsSentinelPath: sentinelPath,
            out var acquiredPath,
            out var lockHandle), Is.True);
        using (lockHandle)
        {
            Assert.That(acquiredPath, Is.EqualTo(Path.GetFullPath(sentinelPath)));
            Assert.That(File.Exists(acquiredPath), Is.True);
            Assert.That(new FileInfo(acquiredPath).Length, Is.Zero);
            Assert.Catch<IOException>(() =>
                File.WriteAllText(Path.Combine(acquiredPath, "post-checkout"), "echo pwn"));
            if (OperatingSystem.IsWindows())
            {
                Assert.Catch<IOException>(() => File.Delete(acquiredPath));
                Assert.Catch<IOException>(() => File.Move(acquiredPath, acquiredPath + ".moved"));
            }
        }

        // If sentinel path is pre-occupied by a directory, fail closed!
        var dirSentinel = Path.Combine(_tempDir, "bad-dir-sentinel");
        Directory.CreateDirectory(dirSentinel);
        Assert.That(GitWriteProcessRunner.TryAcquireDisabledHooksHandle(
            isWindows: true,
            windowsSentinelPath: dirSentinel,
            out _,
            out _), Is.False);
    }

    [Test]
    public async Task WriteRunnerFiresSlowNotificationAfter30SecondsWithoutKillingProcess()
    {
        var fakeTime = new FakeTimeProvider();
        var runner = new GitWriteProcessRunner(
            fakeTime,
            isWindows: OperatingSystem.IsWindows(),
            windowsSentinelPath: OperatingSystem.IsWindows() ? Path.Combine(_tempDir, "slow-test-sentinel") : null);
        var slowNotified = 0;

        // Run a real benign child command that prints >1.2 MiB and waits briefly, or runs dotnet/shell-free sleep.
        string exe;
        string[] args;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(_tempDir, "fake-git.cmd");
            File.WriteAllText(exe, "@echo off\r\nping -n 2 127.0.0.1 >nul\r\nexit /b 0\r\n");
            args = ["switch", "--no-guess", "--no-recurse-submodules", "--", "main"];
        }
        else
        {
            exe = Path.Combine(_tempDir, "fake-git.sh");
            File.WriteAllText(exe, "#!/bin/sh\nsleep 0.25\nexit 0\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            args = ["switch", "--no-guess", "--no-recurse-submodules", "--", "main"];
        }

        var runTask = runner.RunAsync(
            new GitWriteProcessRequest(
                exe,
                _tempDir,
                args,
                GitLimits.SwitchSlowNotificationThreshold,
                MaxStdoutBytes: 1024,
                MaxStderrBytes: 1024),
            onSlowRunning: () => Interlocked.Increment(ref slowNotified));

        // Advance FakeTimeProvider by 30s while process is still alive
        fakeTime.Advance(GitLimits.SwitchSlowNotificationThreshold);
        var result = await runTask;

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitKind, Is.EqualTo(GitWriteProcessExitKind.Exited));
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.SlowNotificationTriggered, Is.True);
            Assert.That(Volatile.Read(ref slowNotified), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task WriteRunnerDrainsLargeStdoutBeyondCapWithoutKillingProcess()
    {
        if (OperatingSystem.IsWindows())
            return;

        var exe = Path.Combine(_tempDir, "burst-git.sh");
        // Produce ~4 KiB stdout (exceeds tiny MaxStdoutBytes=512) and still exit 0 completely
        File.WriteAllText(exe, "#!/bin/sh\nawk 'BEGIN{for(i=0;i<200;i++) print \"0123456789abcdef012345\"}'\nexit 0\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var runner = new GitWriteProcessRunner(isWindows: false);
        var result = await runner.RunAsync(
            new GitWriteProcessRequest(
                exe,
                _tempDir,
                ["switch", "--no-guess", "--no-recurse-submodules", "--", "main"],
                TimeSpan.FromSeconds(30),
                MaxStdoutBytes: 512,
                MaxStderrBytes: 512),
            onSlowRunning: null);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitKind, Is.EqualTo(GitWriteProcessExitKind.Exited));
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(Encoding.UTF8.GetByteCount(result.Stdout), Is.LessThanOrEqualTo(512));
        });
    }

    // --- GIT-18: Multi-layer Safety Guard (fail-closed, filters, POSIX '\', ancestors, file/dir collision) ---

    [Test]
    public async Task GuardEvaluatesFiltersOperationsDirtyTreeAndPosixBackslashPaths()
    {
        var repo = new GitRepositoryInfo(_tempDir, "main", "1234567", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);

        // 1. Clean repo with exitCode 1 on empty filter query passes cleanly
        var cleanGuard = new GitBranchSwitchGuard(CreateGuardRunner(), isWindows: false);
        var clean = await cleanGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.That(clean.IsSafe, Is.True);

        // 2. External smudge/process filter blocks
        var filterGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(filterResult: new(GitProcessExitKind.Exited, 0,
                Encoding.UTF8.GetBytes("filter.lfs.process\ngit-lfs filter-process\0"), "")),
            isWindows: false);
        var filterBlocked = await filterGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(filterBlocked.IsSafe, Is.False);
            Assert.That(filterBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.ExternalFilterConfigured));
            Assert.That(filterBlocked.Detail, Is.EqualTo("filter.lfs.process"));
        });

        // 2b. System/global filter ONLY (local empty) with clean .gitattributes + unspecified check-attr passes safely
        var globalOnlyCleanGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(
                filterResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("filter.lfs.smudge\ngit-lfs smudge -- %f\0filter.lfs.process\ngit-lfs filter-process\0"), ""),
                localFilterResult: new(GitProcessExitKind.Exited, 1, [], ""),
                diffAllBytes: Encoding.UTF8.GetBytes("src/Program.cs\0README.md\0"),
                checkAttrResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("src/Program.cs\0filter\0unspecified\0README.md\0filter\0unset\0"), "")),
            isWindows: false);
        Assert.That((await globalOnlyCleanGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).IsSafe, Is.True);

        // 2c. Global filter overridden locally to empty also passes cleanly
        var clearedFilterGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(filterResult: new(GitProcessExitKind.Exited, 0,
                Encoding.UTF8.GetBytes("filter.lfs.smudge\ngit-lfs smudge -- %f\0filter.lfs.smudge\n\0"), "")),
            isWindows: false);
        Assert.That((await clearedFilterGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).IsSafe, Is.True);

        // 2d. System/global filter blocks when check-attr reports an active filter on changed file
        var globalActiveAttrGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(
                filterResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("filter.lfs.process\ngit-lfs filter-process\0"), ""),
                localFilterResult: new(GitProcessExitKind.Exited, 1, [], ""),
                diffAllBytes: Encoding.UTF8.GetBytes("assets/logo.png\0"),
                checkAttrResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("assets/logo.png\0filter\0lfs\0"), "")),
            isWindows: false);
        var activeAttrBlocked = await globalActiveAttrGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(activeAttrBlocked.IsSafe, Is.False);
            Assert.That(activeAttrBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.ExternalFilterConfigured));
            Assert.That(activeAttrBlocked.Detail, Is.EqualTo("filter.lfs"));
        });

        // 2e. System/global filter blocks when .gitattributes (or nested sub/.gitattributes) changes across switch
        var gitAttributesChangedGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(
                filterResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("filter.lfs.process\ngit-lfs filter-process\0"), ""),
                localFilterResult: new(GitProcessExitKind.Exited, 1, [], ""),
                diffAllBytes: Encoding.UTF8.GetBytes("sub/.gitattributes\0")),
            isWindows: false);
        var attrFileBlocked = await gitAttributesChangedGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(attrFileBlocked.IsSafe, Is.False);
            Assert.That(attrFileBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.ExternalFilterConfigured));
        });

        // 2f. System/global filter fails closed on malformed or count-mismatched check-attr output
        var malformedCheckAttrGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(
                filterResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("filter.lfs.process\ngit-lfs filter-process\0"), ""),
                localFilterResult: new(GitProcessExitKind.Exited, 1, [], ""),
                diffAllBytes: Encoding.UTF8.GetBytes("a.cs\0b.cs\0"),
                checkAttrResult: new(GitProcessExitKind.Exited, 0,
                    Encoding.UTF8.GetBytes("a.cs\0filter\0unspecified\0"), "")),
            isWindows: false);
        Assert.That((await malformedCheckAttrGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).BlockReason,
            Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));

        // 3. In-progress operation & index.lock block
        var lockPath = Path.Combine(_tempDir, ".git", "index.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        await File.WriteAllTextAsync(lockPath, "");
        var lockBlocked = await cleanGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(lockBlocked.IsSafe, Is.False);
            Assert.That(lockBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.IndexLocked));
        });
        File.Delete(lockPath);

        var mergePath = Path.Combine(_tempDir, ".git", "MERGE_HEAD");
        await File.WriteAllTextAsync(mergePath, "abc");
        var mergeBlocked = await cleanGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(mergeBlocked.IsSafe, Is.False);
            Assert.That(mergeBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.OperationInProgress));
            Assert.That(mergeBlocked.Detail, Is.EqualTo("merge"));
        });
        File.Delete(mergePath);

        // 4. POSIX path containing '\' is accepted as valid path and checked cleanly against disk!
        var posixRunner = CreateGuardRunner(diffAddedBytes: Encoding.UTF8.GetBytes("src/my\\source.cs\0"));
        var posixGuardClean = new GitBranchSwitchGuard(posixRunner, isWindows: false);
        var posixSafe = await posixGuardClean.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.That(posixSafe.IsSafe, Is.True);

        // If src/my\source.cs exists locally on POSIX (untracked/ignored), it triggers UntrackedOrIgnoredCollision!
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.Combine(_tempDir, "src"));
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "src", @"my\source.cs"), "local ignored");
            var posixCollision = await posixGuardClean.EvaluateAsync("git", repo, "feat", CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(posixCollision.IsSafe, Is.False);
                Assert.That(posixCollision.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision));
                Assert.That(posixCollision.Detail, Is.EqualTo("src/my\\source.cs"));
            });
        }

        // On Windows mode, '\' in repo-relative path fails closed
        var winGuardRejectsBackslash = new GitBranchSwitchGuard(posixRunner, isWindows: true);
        var winBlocked = await winGuardRejectsBackslash.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(winBlocked.IsSafe, Is.False);
            Assert.That(winBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));
        });

        // 5. Ancestor collision ("config" file on disk colliding with incoming "config/app.json")
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "config"), "ignored file");
        var ancestorRunner = CreateGuardRunner(diffAddedBytes: Encoding.UTF8.GetBytes("config/app.json\0"));
        var ancestorGuard = new GitBranchSwitchGuard(ancestorRunner, isWindows: false);
        var ancestorBlocked = await ancestorGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(ancestorBlocked.IsSafe, Is.False);
            Assert.That(ancestorBlocked.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision));
            Assert.That(ancestorBlocked.Detail, Is.EqualTo("config/app.json"));
        });
    }

    [Test]
    public async Task GuardFailsClosedOnTimeoutsTruncationAndDirtyOtherSubfolder()
    {
        var repo = new GitRepositoryInfo(_tempDir, "main", "1234567", IsDetachedHead: false, HasHeadCommit: true, IsWorktree: false);

        // Diff truncated fails closed
        var truncatedDiffGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(diffExitKind: GitProcessExitKind.Truncated),
            isWindows: false);
        var truncatedRes = await truncatedDiffGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.That(truncatedRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));

        // Repo-wide dirty tracked change blocks even when only subfolder might be open in UI
        var dirtyGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: " M other-module/Secret.cs\0"),
            isWindows: false);
        var dirtyRes = await dirtyGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(dirtyRes.IsSafe, Is.False);
            Assert.That(dirtyRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.DirtyWorkingTree));
        });

        // Untracked dir and untracked file alone pass Guard 3 when clean on target diff
        var untrackedOnlyGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: "?? untracked.txt\0?? untracked-dir/\0"),
            isWindows: false);
        var untrackedOnlyRes = await untrackedOnlyGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.That(untrackedOnlyRes.IsSafe, Is.True);

        // Guard 3 strict -z checks fail closed on malformed status, missing NUL terminator, missing rename target, and POSIX backslash paths
        var posixDirtyBackslashGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: " M src/my\\file.cs\0"),
            isWindows: false);
        var posixDirtyRes = await posixDirtyBackslashGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(posixDirtyRes.IsSafe, Is.False);
            Assert.That(posixDirtyRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.DirtyWorkingTree));
            Assert.That(posixDirtyRes.Detail, Is.EqualTo("src/my\\file.cs"));
        });

        var missingNulStatusGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: " M src/no-nul.cs"),
            isWindows: false);
        Assert.That((await missingNulStatusGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).BlockReason,
            Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));

        var malformedRecordGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: "BAD_RECORD\0"),
            isWindows: false);
        Assert.That((await malformedRecordGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).BlockReason,
            Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));

        var truncatedRenameGuard = new GitBranchSwitchGuard(
            CreateGuardRunner(statusStdout: "R  newname.cs\0"),
            isWindows: false);
        Assert.That((await truncatedRenameGuard.EvaluateAsync("git", repo, "feat", CancellationToken.None)).BlockReason,
            Is.EqualTo(GitBranchSwitchBlockReason.SafetyCheckFailed));
    }

    private FakeRunner CreateGuardRunner(
        GitProcessBinaryResult? filterResult = null,
        GitProcessBinaryResult? localFilterResult = null,
        string statusStdout = "",
        byte[]? diffAddedBytes = null,
        byte[]? diffAllBytes = null,
        GitProcessExitKind diffExitKind = GitProcessExitKind.Exited,
        GitProcessBinaryResult? checkAttrResult = null) =>
        new(
            textHandler: req => req.Arguments[0] switch
            {
                "show-ref" => new GitProcessResult(GitProcessExitKind.Exited, 0, "", ""),
                "rev-parse" => new GitProcessResult(GitProcessExitKind.Exited, 0,
                    ".git/MERGE_HEAD\n.git/rebase-merge\n.git/rebase-apply\n.git/CHERRY_PICK_HEAD\n.git/REVERT_HEAD\n.git/BISECT_LOG\n.git/index.lock\n", ""),
                "status" => new GitProcessResult(GitProcessExitKind.Exited, 0, statusStdout, ""),
                _ => new GitProcessResult(GitProcessExitKind.Exited, 0, "", "")
            },
            bytesHandler: req => req.Arguments[0] switch
            {
                "config" when req.Arguments.Contains("--local") =>
                    localFilterResult ?? filterResult ?? new GitProcessBinaryResult(GitProcessExitKind.Exited, 1, [], ""),
                "config" => filterResult ?? new GitProcessBinaryResult(GitProcessExitKind.Exited, 1, [], ""),
                "diff" when req.Arguments.Contains("--diff-filter=A") =>
                    new GitProcessBinaryResult(diffExitKind, diffExitKind == GitProcessExitKind.Exited ? 0 : -1, diffAddedBytes ?? [], ""),
                "diff" =>
                    new GitProcessBinaryResult(diffExitKind, diffExitKind == GitProcessExitKind.Exited ? 0 : -1, diffAllBytes ?? diffAddedBytes ?? [], ""),
                "check-attr" => checkAttrResult ?? new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], ""),
                _ => new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], "")
            });

    private static GitExecutableResolver CreateStubResolver() => new(
        isMacOS: true,
        isWindows: false,
        fileExists: path => path == "/opt/homebrew/bin/git",
        isExecutable: _ => true,
        readLinkTarget: _ => null,
        getEnvironmentVariable: _ => null);

    private sealed class FakeRunner(
        Func<GitProcessRequest, GitProcessResult> textHandler,
        Func<GitProcessRequest, GitProcessBinaryResult>? bytesHandler = null) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) =>
            Task.FromResult(textHandler(request));

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct) =>
            Task.FromResult(bytesHandler is not null ? bytesHandler(request) : new GitProcessBinaryResult(GitProcessExitKind.Exited, 0, [], ""));
    }

    private sealed class FakeTimeProvider : TimeProvider
{
    private readonly List<TimerEntry> _timers = [];
    private DateTimeOffset _utcNow = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta)
    {
        _utcNow = _utcNow.Add(delta);
        TimerEntry[] snapshot;
        lock (_timers)
            snapshot = _timers.ToArray();

        foreach (var entry in snapshot)
        {
            if (!entry.Disposed && _utcNow >= entry.DueAt)
                entry.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var entry = new TimerEntry(this, callback, state, _utcNow + dueTime);
        lock (_timers)
            _timers.Add(entry);
        return entry;
    }

    private sealed class TimerEntry(FakeTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
    {
        private int _fired;
        public DateTimeOffset DueAt { get; private set; } = dueAt;
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueAt = owner._utcNow + dueTime;
            return true;
        }

        public void Fire()
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0 && !Disposed)
                callback(state);
        }

        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
}
