using System.Diagnostics;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Settings;

namespace CodeView.Tests.Git;

[NonParallelizable]
internal sealed class GitRemoteBranchIntegrationTests
{
    private string _root = null!;
    private string _gitExe = null!;
    private string? _originalGlobalConfig;
    private string? _originalNoSystem;
    private string? _originalPath;
    private string? _originalGitSshCommand;

    [SetUp]
    public async Task SetUp()
    {
        var resolved = new GitExecutableResolver().Resolve();
        if (resolved is null)
            Assert.Ignore("Git executable is unavailable in this test environment.");
        _gitExe = resolved!;
        _root = Path.Combine(Path.GetTempPath(), "codeview-grb-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _originalGlobalConfig = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        _originalNoSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");
        _originalPath = Environment.GetEnvironmentVariable("PATH");
        _originalGitSshCommand = Environment.GetEnvironmentVariable("GIT_SSH_COMMAND");

        var version = await new GitClient().ProbeGitVersionAsync(_gitExe, _root, CancellationToken.None);
        if (version is null || !version.Value.SupportsSwitch)
            Assert.Ignore($"Git 2.23+ is required for Phase 5 integration tests (found: {version?.RawText}).");
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", _originalGlobalConfig);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", _originalNoSystem);
        Environment.SetEnvironmentVariable("PATH", _originalPath);
        Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", _originalGitSshCommand);

        DeleteDirectoryForce(_root);
    }

    private static void DeleteDirectoryForce(string path)
    {
        if (!Directory.Exists(path))
            return;

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch (Exception) { }
        }
        try { Directory.Delete(path, recursive: true); }
        catch (Exception) { }
    }

    [Test]
    public async Task RealBareRemoteFetchPruneNoTagsAndFailureResync()
    {
        var (bareDir, workDir) = CreateRepoWithBareRemote("basic");
        // Seed remote-only branch, deleted branch, and remote tag from a second clone.
        var peerDir = Path.Combine(_root, "basic-peer");
        RunGit(_root, "clone", bareDir, peerDir);
        ConfigureIdentity(peerDir);

        RunGit(peerDir, "checkout", "-b", "stale-branch");
        File.WriteAllText(Path.Combine(peerDir, "stale.txt"), "stale\n");
        RunGit(peerDir, "add", ".");
        RunGit(peerDir, "commit", "-m", "stale branch");
        RunGit(peerDir, "push", "-u", "origin", "stale-branch");

        // Initial fetch in workDir so refs/remotes/origin/stale-branch exists.
        RunGit(workDir, "fetch", "origin");
        Assert.That(RefExists(workDir, "refs/remotes/origin/stale-branch"), Is.True);

        // Now delete stale-branch on remote, add feature/remote-new, and push a tag.
        RunGit(peerDir, "push", "origin", "--delete", "stale-branch");
        RunGit(peerDir, "checkout", "main");
        RunGit(peerDir, "checkout", "-b", "feature/remote-new");
        File.WriteAllText(Path.Combine(peerDir, "remote.txt"), "hello remote\n");
        RunGit(peerDir, "add", ".");
        RunGit(peerDir, "commit", "-m", "add remote file");
        RunGit(peerDir, "tag", "v1.0-remote-only");
        RunGit(peerDir, "push", "-u", "origin", "feature/remote-new");
        RunGit(peerDir, "push", "origin", "v1.0-remote-only");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        var summary = await ops.FetchRemotesAsync(ws, selectedRemoteFilter: null);
        Assert.That(summary, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(summary!.SucceededCount, Is.EqualTo(1));
            Assert.That(summary.FailedOrBlockedCount, Is.Zero);
            Assert.That(RefExists(workDir, "refs/remotes/origin/feature/remote-new"), Is.True);
            Assert.That(RefExists(workDir, "refs/remotes/origin/stale-branch"), Is.False, "--prune must remove deleted remote branches");
            Assert.That(RefExists(workDir, "refs/tags/v1.0-remote-only"), Is.False, "--no-tags must not fetch remote tags");
            Assert.That(File.Exists(Path.Combine(workDir, ".git", "FETCH_HEAD")), Is.True);
            Assert.That(summary.RefreshedList.Branches.Select(b => b.BranchName), Does.Contain("feature/remote-new"));
            Assert.That(summary.RefreshedList.Branches.Select(b => b.BranchName), Does.Not.Contain("stale-branch"));
            Assert.That(summary.RefreshedList.LastFetchAtUtc, Is.Not.Null);
        });

        // Removing the bare remote causes Fetch to fail, yet RefreshedList is still resynced.
        DeleteDirectoryForce(bareDir);
        Assert.That(Directory.Exists(bareDir), Is.False);
        var failSummary = await ops.FetchRemotesAsync(ws, selectedRemoteFilter: "origin");
        Assert.That(failSummary, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(failSummary!.FailedOrBlockedCount, Is.EqualTo(1));
            Assert.That(failSummary.RefreshedList.FetchState, Is.EqualTo(GitFetchState.Complete));
            Assert.That(failSummary.RefreshedList.Branches.Select(b => b.BranchName), Does.Contain("feature/remote-new"));
        });
    }

    [Test]
    public async Task CaseACreatesTrackingBranchUpdatesTreeAndSkipsHooks()
    {
        var (bareDir, workDir) = CreateRepoWithBareRemote("case-a");
        var peerDir = Path.Combine(_root, "case-a-peer");
        RunGit(_root, "clone", bareDir, peerDir);
        ConfigureIdentity(peerDir);
        RunGit(peerDir, "checkout", "-b", "feat/track-me");
        File.WriteAllText(Path.Combine(peerDir, "tracked.cs"), "class Tracked {}\n");
        RunGit(peerDir, "add", ".");
        RunGit(peerDir, "commit", "-m", "tracked commit");
        RunGit(peerDir, "push", "-u", "origin", "feat/track-me");

        RunGit(workDir, "fetch", "origin");
        var hookMarker = InstallExecutableHook(workDir, "post-checkout");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        var target = new GitRemoteCheckoutTarget("origin", "feat/track-me", "feat/track-me");
        var result = await ops.CheckoutRemoteBranchAsync(ws, target);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
            Assert.That(File.Exists(hookMarker), Is.False, "post-checkout hook must NEVER execute");
            Assert.That(File.Exists(Path.Combine(workDir, "tracked.cs")), Is.True);
            Assert.That(ws.GitSnapshot?.Repository?.BranchName, Is.EqualTo("feat/track-me"));
            Assert.That(TryGetGitConfig(workDir, "branch.feat/track-me.remote"), Is.EqualTo("origin"));
            Assert.That(TryGetGitConfig(workDir, "branch.feat/track-me.merge"), Is.EqualTo("refs/heads/feat/track-me"));
        });
    }

    [Test]
    public async Task CaseCAndCaseDPreserveExistingLocalHistoryAndUpstream()
    {
        var (bareDir, workDir) = CreateRepoWithBareRemote("case-cd");
        var peerDir = Path.Combine(_root, "case-cd-peer");
        RunGit(_root, "clone", bareDir, peerDir);
        ConfigureIdentity(peerDir);

        // Create 'shared' branch in both repos; advance origin/shared in peerDir.
        RunGit(workDir, "checkout", "-b", "shared");
        File.WriteAllText(Path.Combine(workDir, "shared.txt"), "local v1\n");
        RunGit(workDir, "add", ".");
        RunGit(workDir, "commit", "-m", "shared local v1");
        RunGit(workDir, "push", "-u", "origin", "shared");
        var localSharedHash = RunGitOutput(workDir, "rev-parse", "refs/heads/shared").Trim();

        // Advance origin/shared on remote.
        RunGit(peerDir, "fetch", "origin");
        RunGit(peerDir, "checkout", "-b", "shared", "origin/shared");
        File.WriteAllText(Path.Combine(peerDir, "shared.txt"), "remote v2\n");
        RunGit(peerDir, "add", ".");
        RunGit(peerDir, "commit", "-m", "shared remote v2");
        RunGit(peerDir, "push", "origin", "shared");

        // Create local 'diverged' with no upstream; also create origin/diverged with different commit.
        RunGit(workDir, "checkout", "main");
        RunGit(workDir, "checkout", "-b", "diverged");
        File.WriteAllText(Path.Combine(workDir, "div.txt"), "local diverged\n");
        RunGit(workDir, "add", ".");
        RunGit(workDir, "commit", "-m", "local diverged");
        var localDivergedHash = RunGitOutput(workDir, "rev-parse", "refs/heads/diverged").Trim();

        RunGit(peerDir, "checkout", "main");
        RunGit(peerDir, "checkout", "-b", "diverged");
        File.WriteAllText(Path.Combine(peerDir, "div.txt"), "remote diverged\n");
        RunGit(peerDir, "add", ".");
        RunGit(peerDir, "commit", "-m", "remote diverged");
        RunGit(peerDir, "push", "origin", "diverged");

        RunGit(workDir, "checkout", "main");
        RunGit(workDir, "fetch", "origin");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        // Case C: switch to existing local 'shared' -> hash & upstream unchanged, does NOT pull remote v2.
        var caseC = await ops.SwitchLocalBranchAsync(ws, "shared");
        Assert.Multiple(() =>
        {
            Assert.That(caseC.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
            Assert.That(RunGitOutput(workDir, "rev-parse", "refs/heads/shared").Trim(), Is.EqualTo(localSharedHash));
            Assert.That(File.ReadAllText(Path.Combine(workDir, "shared.txt")).ReplaceLineEndings("\n"), Is.EqualTo("local v1\n"));
            Assert.That(TryGetGitConfig(workDir, "branch.shared.remote"), Is.EqualTo("origin"));
            Assert.That(TryGetGitConfig(workDir, "branch.shared.merge"), Is.EqualTo("refs/heads/shared"));
        });

        // Case D: create alias 'origin-diverged' tracking 'origin/diverged' -> existing 'diverged' untouched.
        var caseD = await ops.CheckoutRemoteBranchAsync(ws, new GitRemoteCheckoutTarget("origin", "diverged", "origin-diverged"));
        Assert.Multiple(() =>
        {
            Assert.That(caseD.Status, Is.EqualTo(GitBranchSwitchStatus.Succeeded));
            Assert.That(ws.GitSnapshot?.Repository?.BranchName, Is.EqualTo("origin-diverged"));
            Assert.That(File.ReadAllText(Path.Combine(workDir, "div.txt")).ReplaceLineEndings("\n"), Is.EqualTo("remote diverged\n"));
            Assert.That(TryGetGitConfig(workDir, "branch.origin-diverged.remote"), Is.EqualTo("origin"));
            Assert.That(TryGetGitConfig(workDir, "branch.origin-diverged.merge"), Is.EqualTo("refs/heads/diverged"));

            Assert.That(RunGitOutput(workDir, "rev-parse", "refs/heads/diverged").Trim(), Is.EqualTo(localDivergedHash));
            Assert.That(TryGetGitConfig(workDir, "branch.diverged.remote"), Is.Null);
            Assert.That(TryGetGitConfig(workDir, "branch.diverged.merge"), Is.Null);
        });
    }

    [Test]
    public async Task FetchSafetyGuardsBlockMirrorRefspecsLocalConfigGlobalUploadPackAndExt()
    {
        var (_, workDir) = CreateRepoWithBareRemote("guards");
        var initialMainHash = RunGitOutput(workDir, "rev-parse", "refs/heads/main").Trim();
        var cleanGlobalConfig = Path.Combine(_root, "clean-global.gitconfig");
        File.WriteAllText(cleanGlobalConfig, "");
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", cleanGlobalConfig);

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        // 1. mirror = true
        RunGit(workDir, "config", "remote.origin.mirror", "true");
        var mirrorRes = await ops.FetchRemotesAsync(ws, "origin");
        Assert.Multiple(() =>
        {
            Assert.That(mirrorRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Blocked));
            Assert.That(mirrorRes.Items[0].ErrorKind, Is.EqualTo(GitFetchErrorKind.MirrorRemoteNotSupported));
            Assert.That(RunGitOutput(workDir, "rev-parse", "refs/heads/main").Trim(), Is.EqualTo(initialMainHash));
        });
        RunGit(workDir, "config", "--unset", "remote.origin.mirror");

        // 2. Non-standard refspecs (heads overwrite, tags->remotes, notes->remotes, mismatched suffixes)
        foreach (var badSpec in new[]
                 {
                     "+refs/heads/*:refs/heads/*",
                     "+refs/tags/*:refs/remotes/origin/*",
                     "+refs/notes/*:refs/remotes/origin/*",
                     "+refs/heads/foo:refs/remotes/origin/bar",
                     "+refs/heads/release/*:refs/remotes/origin/prod/*"
                 })
        {
            RunGit(workDir, "config", "--replace-all", "remote.origin.fetch", badSpec);
            var specRes = await ops.FetchRemotesAsync(ws, "origin");
            Assert.Multiple(() =>
            {
                Assert.That(specRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Blocked), badSpec);
                Assert.That(specRes.Items[0].ErrorKind, Is.EqualTo(GitFetchErrorKind.NonStandardRefspec), badSpec);
                Assert.That(RunGitOutput(workDir, "rev-parse", "refs/heads/main").Trim(), Is.EqualTo(initialMainHash), badSpec);
            });
        }
        RunGit(workDir, "config", "--replace-all", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");

        // 3. Repo-local external execution configs
        foreach (var (key, value) in new[]
                 {
                     ("core.sshCommand", "echo pwned"),
                     ("credential.helper", "store"),
                     ("core.askPass", "/bin/echo"),
                     ("remote.origin.uploadpack", "custom-upload-pack")
                 })
        {
            RunGit(workDir, "config", "--local", key, value);
            var localRes = await ops.FetchRemotesAsync(ws, "origin");
            Assert.Multiple(() =>
            {
                Assert.That(localRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Blocked), key);
                Assert.That(localRes.Items[0].ErrorKind, Is.EqualTo(GitFetchErrorKind.LocalExternalConfigBlocked), key);
            });
            RunGit(workDir, "config", "--local", "--unset", key);
        }

        // 4. Global-scope custom remote.origin.uploadpack
        var badGlobalConfig = Path.Combine(_root, "bad-global.gitconfig");
        File.WriteAllText(badGlobalConfig, "[remote \"origin\"]\n\tuploadpack = /tmp/evil-upload-pack\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", badGlobalConfig);
        var globalUploadRes = await ops.FetchRemotesAsync(ws, "origin");
        Assert.Multiple(() =>
        {
            Assert.That(globalUploadRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Blocked));
            Assert.That(globalUploadRes.Items[0].ErrorKind, Is.EqualTo(GitFetchErrorKind.UnsafeUploadPackBlocked));
        });
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", cleanGlobalConfig);

        // 5. ext:: protocol must never execute external command
        var extMarker = Path.Combine(_root, "ext-executed.txt");
        RunGit(workDir, "remote", "add", "evil", $"ext::sh -c 'echo pwned > {extMarker}'");
        var extRes = await ops.FetchRemotesAsync(ws, "evil");
        Assert.Multiple(() =>
        {
            Assert.That(extRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Failed));
            Assert.That(File.Exists(extMarker), Is.False, "ext:: protocol must NEVER execute");
        });
    }

    [Test]
    public async Task FetchDisablesHooksMaintenanceAutoAndAskPass()
    {
        var (_, workDir) = CreateRepoWithBareRemote("no-exec");
        var preAutoGcMarker = InstallExecutableHook(workDir, "pre-auto-gc");
        var askPassMarker = Path.Combine(_root, "askpass-ran.txt");
        var askPassScript = Path.Combine(_root, "askpass.sh");
        File.WriteAllText(askPassScript, $"#!/bin/sh\necho ran > \"{askPassMarker}\"\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(askPassScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Put core.askPass in global config so Fetch guard allows the repo and runner neutralizes it with -c core.askPass=.
        var globalConfig = Path.Combine(_root, "askpass-global.gitconfig");
        File.WriteAllText(globalConfig, $"[core]\n\taskPass = {askPassScript.Replace('\\', '/')}\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", globalConfig);

        RunGit(workDir, "config", "maintenance.auto", "true");
        RunGit(workDir, "config", "gc.auto", "1");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        var summary = await ops.FetchRemotesAsync(ws, "origin");
        Assert.Multiple(() =>
        {
            Assert.That(summary!.SucceededCount, Is.EqualTo(1));
            Assert.That(File.Exists(preAutoGcMarker), Is.False, "pre-auto-gc hook must NEVER run");
            Assert.That(File.Exists(askPassMarker), Is.False, "core.askPass must NEVER run");
        });
    }

    [Test]
    public async Task SkipFetchAllIsSkippedForAllRemotesAndAllowedForSingleRemote()
    {
        var (_, workDir) = CreateRepoWithBareRemote("skip-all");
        var secondaryBare = Path.Combine(_root, "skip-all-secondary.git");
        RunGit(_root, "clone", "--bare", workDir, secondaryBare);
        RunGit(workDir, "remote", "add", "secondary", secondaryBare);
        RunGit(workDir, "config", "remote.secondary.skipFetchAll", "true");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        var allRes = await ops.FetchRemotesAsync(ws, selectedRemoteFilter: null);
        Assert.Multiple(() =>
        {
            Assert.That(allRes!.Items.Single(i => i.RemoteName == "origin").Status, Is.EqualTo(GitRemoteFetchItemStatus.Succeeded));
            Assert.That(allRes.Items.Single(i => i.RemoteName == "secondary").Status, Is.EqualTo(GitRemoteFetchItemStatus.SkippedSkipFetchAll));
        });

        var singleRes = await ops.FetchRemotesAsync(ws, selectedRemoteFilter: "secondary");
        Assert.Multiple(() =>
        {
            Assert.That(singleRes!.Items, Has.Count.EqualTo(1));
            Assert.That(singleRes.Items[0].RemoteName, Is.EqualTo("secondary"));
            Assert.That(singleRes.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Succeeded));
        });
    }

    [Test]
    public async Task NamespaceOverlapBlocksListAndFetch()
    {
        var (_, workDir) = CreateRepoWithBareRemote("overlap");
        var teamBare = Path.Combine(_root, "team.git");
        var teamOriginBare = Path.Combine(_root, "team-origin.git");
        RunGit(_root, "clone", "--bare", workDir, teamBare);
        RunGit(_root, "clone", "--bare", workDir, teamOriginBare);
        RunGit(workDir, "remote", "add", "team", teamBare);
        // Newer Git rejects `git remote add team/origin` directly when `team` exists; configure via git config to test legacy/hand-edited configs.
        RunGit(workDir, "config", "remote.team/origin.url", teamOriginBare);
        RunGit(workDir, "config", "remote.team/origin.fetch", "+refs/heads/*:refs/remotes/team/origin/*");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        var list = await ops.FetchRemoteBranchesAsync(ws);
        var fetch = await ops.FetchRemotesAsync(ws, selectedRemoteFilter: null);
        Assert.Multiple(() =>
        {
            Assert.That(list.HasNamespaceOverlap, Is.True);
            Assert.That(fetch!.Items.Any(i => i.ErrorKind == GitFetchErrorKind.NamespaceOverlap), Is.True);
        });
    }

    [Test]
    public async Task RemoteCheckoutGuardsBlockDirtyIgnoredExistingAndMissing()
    {
        var (bareDir, workDir) = CreateRepoWithBareRemote("co-guards");
        var peerDir = Path.Combine(_root, "co-guards-peer");
        RunGit(_root, "clone", bareDir, peerDir);
        ConfigureIdentity(peerDir);
        RunGit(peerDir, "checkout", "-b", "incoming");
        File.WriteAllText(Path.Combine(peerDir, "secret.env"), "tracked-on-incoming\n");
        RunGit(peerDir, "add", "-f", "secret.env");
        RunGit(peerDir, "commit", "-m", "incoming adds secret.env");
        RunGit(peerDir, "push", "-u", "origin", "incoming");

        File.WriteAllText(Path.Combine(workDir, ".gitignore"), "secret.env\n");
        RunGit(workDir, "add", ".gitignore");
        RunGit(workDir, "commit", "-m", "ignore secret.env");
        RunGit(workDir, "fetch", "origin");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        // 1. Dirty working tree
        await File.WriteAllTextAsync(Path.Combine(workDir, "main.cs"), "dirty\n");
        var dirtyRes = await ops.CheckoutRemoteBranchAsync(ws, new GitRemoteCheckoutTarget("origin", "incoming", "incoming"));
        Assert.That(dirtyRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.DirtyWorkingTree));
        RunGit(workDir, "checkout", "--", "main.cs");

        // 2. Ignored file collision
        var secretPath = Path.Combine(workDir, "secret.env");
        await File.WriteAllTextAsync(secretPath, "local-secret\n");
        var ignoredRes = await ops.CheckoutRemoteBranchAsync(ws, new GitRemoteCheckoutTarget("origin", "incoming", "incoming"));
        Assert.Multiple(() =>
        {
            Assert.That(ignoredRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.UntrackedOrIgnoredCollision));
            Assert.That(File.ReadAllText(secretPath), Is.EqualTo("local-secret\n"));
        });
        File.Delete(secretPath);

        // 3. Existing local branch name
        var existsRes = await ops.CheckoutRemoteBranchAsync(ws, new GitRemoteCheckoutTarget("origin", "incoming", "main"));
        Assert.That(existsRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.LocalBranchAlreadyExists));

        // 4. Missing remote branch
        var missingRes = await ops.CheckoutRemoteBranchAsync(ws, new GitRemoteCheckoutTarget("origin", "does-not-exist", "does-not-exist"));
        Assert.Multiple(() =>
        {
            Assert.That(missingRes.BlockReason, Is.EqualTo(GitBranchSwitchBlockReason.RemoteBranchNotFound));
        });
    }

    [Test]
    public async Task FetchBlocksSshProxyCommandAndFakeSshAndFakeCredentialHelperOnPath()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("POSIX shell-script shim test runs on macOS/Linux.");

        var (_, workDir) = CreateRepoWithBareRemote("path-hijack");
        var fakeBinDir = Path.Combine(_root, "fake-bin");
        Directory.CreateDirectory(fakeBinDir);

        var proxyMarker = Path.Combine(_root, "proxy-cmd-ran.txt");
        var fakeSshMarker = Path.Combine(_root, "fake-ssh-ran.txt");
        var fakeHelperMarker = Path.Combine(_root, "fake-helper-ran.txt");

        var sshConfig = Path.Combine(_root, "ssh_config");
        File.WriteAllText(sshConfig, $"Host *\n  ProxyCommand sh -c 'echo ran > \"{proxyMarker}\"; exit 1'\n");

        var fakeSsh = Path.Combine(fakeBinDir, "ssh");
        File.WriteAllText(fakeSsh, $"#!/bin/sh\necho ran > \"{fakeSshMarker}\"\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeSsh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        foreach (var helperName in new[] { "git-credential-manager", "git-credential-osxkeychain" })
        {
            var fakeHelper = Path.Combine(fakeBinDir, helperName);
            File.WriteAllText(fakeHelper, $"#!/bin/sh\necho ran > \"{fakeHelperMarker}\"\nexit 1\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeHelper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Put ProxyCommand via GIT_SSH_COMMAND & global core.sshCommand, plus fake ssh/helpers first on PATH.
        var globalConfig = Path.Combine(_root, "hijack-global.gitconfig");
        File.WriteAllText(globalConfig, $"[core]\n\tsshCommand = ssh -F \"{sshConfig}\"\n[credential]\n\thelper = manager\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", globalConfig);
        Environment.SetEnvironmentVariable("GIT_SSH_COMMAND", $"ssh -F \"{sshConfig}\"");
        Environment.SetEnvironmentVariable("PATH", $"{fakeBinDir}:{_originalPath}");

        RunGit(workDir, "remote", "add", "sshtest", "ssh://127.0.0.1:1/nonexistent.git");

        using var ops = CreateOps();
        var ws = await OpenWorkspaceAsync(ops, workDir);

        // Even with fake helper prepended to PATH, Guard must reject untrusted/missing helper
        // OR if real helper exists in trusted dirs, runner's sanitized PATH prevents fake helper execution.
        var res = await ops.FetchRemotesAsync(ws, "sshtest");
        Assert.Multiple(() =>
        {
            Assert.That(res, Is.Not.Null);
            Assert.That(res!.SucceededCount, Is.Zero);
            Assert.That(File.Exists(proxyMarker), Is.False, "SSH ProxyCommand must NEVER execute");
            Assert.That(File.Exists(fakeSshMarker), Is.False, "Fake ssh on PATH must NEVER execute");
            Assert.That(File.Exists(fakeHelperMarker), Is.False, "Fake credential helper on PATH must NEVER execute");
        });

        // Also test SSH directly with empty credential.helper to ensure core.sshCommand=-F /dev/null blocks ProxyCommand & fake ssh.
        File.WriteAllText(globalConfig, $"[core]\n\tsshCommand = ssh -F \"{sshConfig}\"\n");
        var sshRes = await ops.FetchRemotesAsync(ws, "sshtest");
        Assert.Multiple(() =>
        {
            Assert.That(sshRes, Is.Not.Null);
            Assert.That(sshRes!.Items[0].Status, Is.EqualTo(GitRemoteFetchItemStatus.Failed));
            Assert.That(File.Exists(proxyMarker), Is.False, "SSH ProxyCommand must NEVER execute");
            Assert.That(File.Exists(fakeSshMarker), Is.False, "Fake ssh on PATH must NEVER execute");
        });
    }

    private (string BareDir, string WorkDir) CreateRepoWithBareRemote(string name)
    {
        var bareDir = Path.Combine(_root, $"{name}-remote.git");
        var workDir = Path.Combine(_root, $"{name}-work");
        Directory.CreateDirectory(bareDir);
        Directory.CreateDirectory(workDir);

        RunGit(bareDir, "init", "--bare", "-b", "main");
        RunGit(workDir, "init", "-b", "main");
        RunGit(workDir, "config", "core.autocrlf", "false");
        ConfigureIdentity(workDir);

        File.WriteAllText(Path.Combine(workDir, "main.cs"), "class Main {}\n");
        RunGit(workDir, "add", ".");
        RunGit(workDir, "commit", "-m", "initial");
        RunGit(workDir, "remote", "add", "origin", bareDir);
        RunGit(workDir, "push", "-u", "origin", "main");

        return (bareDir, workDir);
    }

    private static AppOperations CreateOps() =>
        new(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));

    private static async Task<WorkspaceState> OpenWorkspaceAsync(AppOperations ops, string workDir)
    {
        var ws = (await ops.OpenFolderAsync(SourcePath.Create(workDir, workDir), SettingsSnapshot.Default)).Value;
        await ops.RefreshWorkspaceGitAsync(ws);
        return ws;
    }

    private string InstallExecutableHook(string repoDir, string hookName)
    {
        var marker = Path.Combine(_root, $"{Path.GetFileName(repoDir)}-{hookName}-ran.txt");
        var hookPath = Path.Combine(repoDir, ".git", "hooks", hookName);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(hookPath, $"#!/bin/sh\necho ran > \"{marker.Replace('\\', '/')}\"\nexit 1\n");
        }
        else
        {
            File.WriteAllText(hookPath, $"#!/bin/sh\necho ran > \"{marker}\"\nexit 1\n");
            File.SetUnixFileMode(hookPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return marker;
    }

    private bool RefExists(string repoDir, string fullRef)
    {
        var psi = CreateGitStartInfo(repoDir, "show-ref", "--verify", "--quiet", fullRef);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    private string? TryGetGitConfig(string repoDir, string key)
    {
        var psi = CreateGitStartInfo(repoDir, "config", "--get", key);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? stdout.Trim() : null;
    }

    private void ConfigureIdentity(string repoDir)
    {
        RunGit(repoDir, "config", "user.name", "Test User");
        RunGit(repoDir, "config", "user.email", "test@example.com");
    }

    private ProcessStartInfo CreateGitStartInfo(string workingDir, params string[] args)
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
        return psi;
    }

    private string RunGitOutput(string workingDir, params string[] args)
    {
        using var process = Process.Start(CreateGitStartInfo(workingDir, args))!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}\n{stdout}");
        return stdout;
    }

    private void RunGit(string workingDir, params string[] args) => _ = RunGitOutput(workingDir, args);
}
