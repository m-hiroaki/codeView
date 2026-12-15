using System.Diagnostics;
using System.Text;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Git;

internal sealed class GitBranchSwitchIntegrationTests
{
    private string _root = null!;
    private string _gitExe = null!;

    [SetUp]
    public async Task SetUp()
    {
        var resolved = new GitExecutableResolver().Resolve();
        if (resolved is null)
            Assert.Ignore("Git executable is unavailable in this test environment.");
        _gitExe = resolved!;
        _root = Path.Combine(Path.GetTempPath(), "codeview-gbs-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        var version = await new GitClient().ProbeGitVersionAsync(_gitExe, _root, CancellationToken.None);
        if (version is null || !version.Value.SupportsSwitch)
            Assert.Ignore($"Git 2.23+ is required for Phase 4 integration tests (found: {version?.RawText}).");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch (Exception) { }
            }
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception) { }
        }
    }

    [Test]
    public void RealRepoSwitchesBranchesPreservesHooksAndHandlesMissingTabSwitchBack() => SingleThreadTestContext.Run(async () =>
    {
        var repoDir = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        ConfigureIdentity(repoDir);

        File.WriteAllText(Path.Combine(repoDir, "common.cs"), "class Common { int v = 1; }\n");
        File.WriteAllText(Path.Combine(repoDir, "main_only.cs"), "class MainOnly {}\n");
        RunGit(repoDir, "add", ".");
        RunGit(repoDir, "commit", "-m", "main initial");

        RunGit(repoDir, "checkout", "-b", "feature/ui");
        File.WriteAllText(Path.Combine(repoDir, "common.cs"), "class Common { int v = 2; }\n");
        File.Delete(Path.Combine(repoDir, "main_only.cs"));
        File.WriteAllText(Path.Combine(repoDir, "feat_only.cs"), "class FeatOnly {}\n");
        RunGit(repoDir, "add", "-A");
        RunGit(repoDir, "commit", "-m", "feat update\nsecond line\u202E");

        RunGit(repoDir, "checkout", "main");

        // Plant executable post-checkout hook and verify it NEVER runs
        var hookMarker = Path.Combine(_root, "hook-executed.txt");
        var hookPath = Path.Combine(repoDir, ".git", "hooks", "post-checkout");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(hookPath, $"#!/bin/sh\necho ran > \"{hookMarker.Replace('\\', '/')}\"\nexit 1\n");
        }
        else
        {
            File.WriteAllText(hookPath, $"#!/bin/sh\necho ran > \"{hookMarker}\"\nexit 1\n");
            File.SetUnixFileMode(hookPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var vm = new MainWindowViewModel(
            ops,
            new SettingsStore(new(Path.Combine(_root, "p.json"), Path.Combine(_root, "u.json"))),
            () => Task.CompletedTask);

        try
        {
            await vm.InitializeAsync([repoDir, Path.Combine(repoDir, "main_only.cs")]);
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            var branches = await ops.FetchLocalBranchesAsync(ops.Workspace!, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(branches.FetchState, Is.EqualTo(GitFetchState.Complete));
                Assert.That(branches.Branches.Select(b => b.Name), Is.EquivalentTo(new[] { "main", "feature/ui" }));
                Assert.That(branches.Branches.First(b => b.Name == "main").IsCurrent, Is.True);
            });

            // Switch main -> feature/ui
            var toFeat = await vm.SwitchLocalBranchAsync("feature/ui");
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(toFeat.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
                Assert.That(File.Exists(hookMarker), Is.False, "post-checkout hook must NEVER execute");
                Assert.That(vm.GitBranchLabel, Is.EqualTo("⎇ feature/ui"));
                Assert.That(vm.IsActiveTabMissingOnBranch, Is.True);
                Assert.That(vm.CanSwitchBackToPreviousBranch, Is.True);
                Assert.That(vm.IsGitBranchNoticeVisible, Is.False);
                Assert.That(File.Exists(Path.Combine(repoDir, "feat_only.cs")), Is.True);
                Assert.That(File.Exists(Path.Combine(repoDir, "main_only.cs")), Is.False);
            });

            // Click "switch back to previous branch (main)" -> file recovers automatically
            await vm.SwitchBackFromMissingTabAsync();
            await vm.PendingWork.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(vm.GitBranchLabel, Is.EqualTo("⎇ main"));
                Assert.That(vm.IsActiveTabMissingOnBranch, Is.False);
                Assert.That(vm.HasDocument, Is.True);
                Assert.That(File.Exists(hookMarker), Is.False);
            });
        }
        finally
        {
            vm.Stop();
        }
    });

    [Test]
    public async Task RealRepoSafetyGuardsBlockDirtyFilterIgnoredCollisionLockAndWorktree()
    {
        var repoDir = Path.Combine(_root, "guarded");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init", "-b", "main");
        ConfigureIdentity(repoDir);

        Directory.CreateDirectory(Path.Combine(repoDir, "sub"));
        Directory.CreateDirectory(Path.Combine(repoDir, "other"));
        File.WriteAllText(Path.Combine(repoDir, ".gitignore"), "secret.env\ncache/\n");
        File.WriteAllText(Path.Combine(repoDir, "sub", "a.cs"), "a=1\n");
        File.WriteAllText(Path.Combine(repoDir, "other", "b.cs"), "b=1\n");
        RunGit(repoDir, "add", ".");
        RunGit(repoDir, "commit", "-m", "base");

        RunGit(repoDir, "checkout", "-b", "target");
        File.WriteAllText(Path.Combine(repoDir, "secret.env"), "TRACKED_ON_TARGET=1\n");
        File.WriteAllText(Path.Combine(repoDir, "cache"), "cache-as-file-on-target\n");
        RunGit(repoDir, "add", "-f", "secret.env", "cache");
        RunGit(repoDir, "commit", "-m", "target adds secret.env and file cache");

        RunGit(repoDir, "checkout", "main");

        using var ops = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        // Open only subfolder "sub"
        var ws = (await ops.OpenFolderAsync(SourcePath.Create(Path.Combine(repoDir, "sub"), repoDir), SettingsSnapshot.Default)).Value;
        await ops.RefreshWorkspaceGitAsync(ws);

        // 1. Ignored file collision ("secret.env") blocks safely
        var ignoredPath = Path.Combine(repoDir, "secret.env");
        await File.WriteAllTextAsync(ignoredPath, "LOCAL_SECRET=keep\n");
        var ignoredBlock = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.Multiple(() =>
        {
            Assert.That(ignoredBlock.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
            Assert.That(ignoredBlock.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision));
            Assert.That(File.ReadAllText(ignoredPath), Is.EqualTo("LOCAL_SECRET=keep\n"));
        });
        File.Delete(ignoredPath);

        // 2. Ignored directory ("cache/") vs incoming file ("cache") blocks safely
        var cacheDir = Path.Combine(repoDir, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "keep.bin"), "keep");
        var dirBlock = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.Multiple(() =>
        {
            Assert.That(dirBlock.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
            Assert.That(dirBlock.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision));
            Assert.That(Directory.Exists(cacheDir), Is.True);
        });
        Directory.Delete(cacheDir, recursive: true);

        // 3. Tracked dirty change outside opened subfolder ("other/b.cs") still blocks!
        await File.WriteAllTextAsync(Path.Combine(repoDir, "other", "b.cs"), "b=dirty\n");
        var dirtyBlock = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.That(dirtyBlock.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.DirtyWorkingTree));
        RunGit(repoDir, "checkout", "--", "other/b.cs");

        // 4. External smudge filter blocks cleanly
        RunGit(repoDir, "config", "filter.test.smudge", "cat");
        var filterBlock = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.That(filterBlock.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.ExternalFilterConfigured));
        RunGit(repoDir, "config", "--unset", "filter.test.smudge");

        // 5. Pre-existing .git/index.lock blocks AND is NEVER auto-deleted
        var indexLockPath = Path.Combine(repoDir, ".git", "index.lock");
        await File.WriteAllTextAsync(indexLockPath, "external-lock");
        var lockBlock = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.Multiple(() =>
        {
            Assert.That(lockBlock.Status, Is.EqualTo(GitBranchSwitchStatus.Blocked));
            Assert.That(lockBlock.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.IndexLocked));
            Assert.That(File.Exists(indexLockPath), Is.True, ".git/index.lock must NEVER be auto-deleted");
        });
        File.Delete(indexLockPath);

        // 6. Branch checked out in linked worktree fails cleanly without corrupting current branch
        var wtPath = Path.Combine(_root, "wt-target");
        RunGit(repoDir, "worktree", "add", wtPath, "target");
        var wtRes = await ops.SwitchLocalBranchAsync(ws, "target");
        Assert.Multiple(() =>
        {
            Assert.That(wtRes.Status, Is.EqualTo(GitBranchSwitchStatus.Failed));
            Assert.That(wtRes.Detail, Is.EqualTo("worktree-in-use"));
            Assert.That(ws.GitSnapshot?.Repository?.BranchName, Is.EqualTo("main"));
        });
        RunGit(repoDir, "worktree", "remove", wtPath);

        // 7. GitProcessRunner StdinBytes + real `git check-attr -z filter --stdin` roundtrip
        var infoDir = Path.Combine(repoDir, ".git", "info");
        Directory.CreateDirectory(infoDir);
        var infoAttrs = Path.Combine(infoDir, "attributes");
        await File.WriteAllTextAsync(infoAttrs, "other/*.cs filter=lfs\n");
        try
        {
            var runner = new GitProcessRunner();
            var attrRes = await runner.RunBytesAsync(
                new GitProcessRequest(
                    _gitExe,
                    repoDir,
                    ["check-attr", "-z", "filter", "--stdin"],
                    GitLimits.SwitchDiffTimeout,
                    GitLimits.MaxSwitchDiffStdoutBytes,
                    GitLimits.StderrMaxBytes,
                    StdinBytes: Encoding.UTF8.GetBytes("sub/a.cs\0other/b.cs\0")),
                CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(attrRes.ExitKind, Is.EqualTo(GitProcessExitKind.Exited));
                Assert.That(attrRes.ExitCode, Is.Zero);
                Assert.That(GitBranchSwitchGuard.TryFindActiveFilterAttribute(attrRes.StdoutBytes, 2, out var filterName), Is.True);
                Assert.That(filterName, Is.EqualTo("lfs"));
            });
        }
        finally
        {
            if (File.Exists(infoAttrs)) File.Delete(infoAttrs);
        }
    }

    private void ConfigureIdentity(string repoDir)
    {
        RunGit(repoDir, "config", "user.name", "Test User");
        RunGit(repoDir, "config", "user.email", "test@example.com");
    }

    private void RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitExe,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}\n{stdout}");
    }
}
