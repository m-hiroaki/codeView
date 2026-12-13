using CodeView.Contracts;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitExecutableResolverTests
{
    [Test]
    public void MacOsExcludesUsrBinShimAndSymlinkToShimAndSelectsHomebrew()
    {
        var checkedPaths = new List<string>();
        var resolver = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path =>
            {
                checkedPaths.Add(path);
                return path is "/usr/bin/git" or "/opt/homebrew/bin/git" or "/Library/Developer/CommandLineTools/usr/bin/git";
            },
            isExecutable: _ => true,
            readLinkTarget: path => path == "/tmp/shim-link/git" ? "/usr/bin/git" : null,
            getEnvironmentVariable: name => name == "PATH" ? "/usr/bin:/tmp/shim-link" : null);

        var resolved = resolver.Resolve();

        Assert.That(resolved, Is.EqualTo("/opt/homebrew/bin/git"));
        Assert.That(checkedPaths, Does.Not.Contain("/usr/bin/git"));
    }

    [Test]
    public void MacOsWalksCommandLineToolsXcodeAndXcodeSelectFallbackOrder()
    {
        var clt = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path => path is "/Library/Developer/CommandLineTools/usr/bin/git" or "/Applications/Xcode.app/Contents/Developer/usr/bin/git",
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: _ => null);
        Assert.That(clt.Resolve(), Is.EqualTo("/Library/Developer/CommandLineTools/usr/bin/git"));

        var select = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path => path == "/Custom/Developer/usr/bin/git",
            isExecutable: _ => true,
            readLinkTarget: path => path == "/var/db/xcode_select_link" ? "/Custom/Developer" : null,
            getEnvironmentVariable: _ => null);
        Assert.That(select.Resolve(), Is.EqualTo("/Custom/Developer/usr/bin/git"));
    }

    [Test]
    public void SkipsNonExecutableCandidatesAndReturnsNullWithoutCachingFailureToSpawn()
    {
        var envCalls = 0;
        var resolver = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path => path == "/opt/homebrew/bin/git",
            isExecutable: _ => false,
            readLinkTarget: _ => null,
            getEnvironmentVariable: name =>
            {
                if (name == "PATH") envCalls++;
                return null;
            });

        Assert.That(resolver.Resolve(), Is.Null);
        Assert.That(resolver.Resolve(), Is.Null);
        Assert.That(envCalls, Is.EqualTo(1));
    }

    [Test]
    public void WindowsStripsQuotesInPathAndFallsBackToStandardInstallations()
    {
        var customDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CustomGit", "bin"));
        var customExe = Path.Combine(customDir, "git.exe");
        var fromPath = new GitExecutableResolver(
            isMacOS: false,
            isWindows: true,
            fileExists: path => path == customExe,
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: name => name == "PATH" ? $"\"C:\\Invalid<Dir\";\"{customDir}\"" : null);
        Assert.That(fromPath.Resolve(), Is.EqualTo(customExe));

        var localBase = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LocalAppData"));
        var localExe = Path.Combine(localBase, "Programs", "Git", "cmd", "git.exe");
        var fromLocal = new GitExecutableResolver(
            isMacOS: false,
            isWindows: true,
            fileExists: path => path == localExe,
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: name => name == "LocalAppData" ? localBase : null);
        Assert.That(fromLocal.Resolve(), Is.EqualTo(localExe));
    }

    [Test]
    public async Task ClientLatchesUnsupportedOldGitOptionFailure()
    {
        var calls = 0;
        var resolver = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path => path == "/opt/homebrew/bin/git",
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: _ => null);

        var runner = new StubRunner(_ =>
        {
            calls++;
            return Task.FromResult(new GitProcessResult(
                GitProcessExitKind.Exited,
                129,
                "",
                "error: unknown option `no-optional-locks'"));
        });

        var client = new GitClient(resolver, runner);
        var tempRoot = Path.GetTempPath();
        var path = SourcePath.Create(Path.Combine(tempRoot, "repo"), tempRoot);
        var first = await client.FetchWorkspaceSnapshotAsync(1, path, CancellationToken.None);
        var second = await client.FetchWorkspaceSnapshotAsync(2, path, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(second.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(calls, Is.EqualTo(1));
        });
    }

    private sealed class StubRunner(Func<GitProcessRequest, Task<GitProcessResult>> handler) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => handler(request);

        public async Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            var r = await handler(request);
            return new(r.ExitKind, r.ExitCode, System.Text.Encoding.UTF8.GetBytes(r.Stdout), r.Stderr);
        }
    }
}
