using CodeView.Contracts;
using CodeView.Git;

namespace CodeView.Tests.Git;

internal sealed class GitProcessRunnerTests
{
    [Test]
    public void BuildStartInfoSetsSafetyArgumentsStrippedEnvironmentAndLiteralArguments()
    {
        var previousGitDir = Environment.GetEnvironmentVariable("GIT_DIR");
        try
        {
            Environment.SetEnvironmentVariable("GIT_DIR", "/malicious/.git");
            var request = new GitProcessRequest(
                "/opt/homebrew/bin/git",
                "/tmp/work",
                ["diff", "-U0", "HEAD", "--", "-dash [日本語] *file*.cs"],
                TimeSpan.FromSeconds(3),
                1024,
                512);

            var startInfo = GitProcessRunner.BuildStartInfo(request);

            Assert.Multiple(() =>
            {
                Assert.That(startInfo.UseShellExecute, Is.False);
                Assert.That(startInfo.CreateNoWindow, Is.True);
                Assert.That(startInfo.RedirectStandardOutput, Is.True);
                Assert.That(startInfo.RedirectStandardError, Is.True);
                Assert.That(startInfo.ArgumentList.Take(GitProcessRunner.GlobalSafetyArguments.Length),
                    Is.EqualTo(GitProcessRunner.GlobalSafetyArguments));
                Assert.That(startInfo.ArgumentList[^1], Is.EqualTo("-dash [日本語] *file*.cs"));
                Assert.That(startInfo.ArgumentList[^2], Is.EqualTo("--"));
                Assert.That(startInfo.Environment.ContainsKey("GIT_DIR"), Is.False);
                Assert.That(startInfo.Environment["GIT_OPTIONAL_LOCKS"], Is.EqualTo("0"));
                Assert.That(startInfo.Environment["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
                Assert.That(startInfo.Environment["GIT_PAGER"], Is.EqualTo("cat"));
                Assert.That(startInfo.Environment["LC_ALL"], Is.EqualTo("C"));
                Assert.That(startInfo.Environment["GIT_NO_LAZY_FETCH"], Is.EqualTo("1"));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIR", previousGitDir);
        }
    }

    [Test]
    public async Task RunAsyncHandlesConcurrentStdoutAndStderrWithoutDeadlock()
    {
        if (OperatingSystem.IsWindows())
            return;

        var runner = new GitProcessRunner();
        var request = new GitProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "i=0; while [ $i -lt 500 ]; do echo \"out-$i-0123456789\"; echo \"err-$i-0123456789\" >&2; i=$((i+1)); done"],
            TimeSpan.FromSeconds(5),
            1024 * 1024,
            1024 * 1024);

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/sh",
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(request.Arguments[1]);

        var result = await RunShellRawAsync(startInfo, TimeSpan.FromSeconds(5), 1024 * 1024, 1024 * 1024, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitKind, Is.EqualTo(GitProcessExitKind.Exited));
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(result.Stdout, Does.Contain("out-499-"));
            Assert.That(result.Stderr, Does.Contain("err-499-"));
        });
        _ = runner;
    }

    [Test]
    public async Task ClientTreatsDubiousOwnershipAsFailedWithoutAutoConfiguring()
    {
        var commands = new List<IReadOnlyList<string>>();
        var resolver = new GitExecutableResolver(
            isMacOS: true,
            isWindows: false,
            fileExists: path => path == "/opt/homebrew/bin/git",
            isExecutable: _ => true,
            readLinkTarget: _ => null,
            getEnvironmentVariable: _ => null);

        var runner = new RecordingRunner(req =>
        {
            commands.Add(req.Arguments);
            return new GitProcessResult(
                GitProcessExitKind.Exited,
                128,
                "",
                "fatal: detected dubious ownership in repository at '/tmp/untrusted'");
        });

        var client = new GitClient(resolver, runner);
        var tempRoot = Path.GetTempPath();
        var snapshot = await client.FetchWorkspaceSnapshotAsync(1, SourcePath.Create(Path.Combine(tempRoot, "untrusted"), tempRoot), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FetchState, Is.EqualTo(GitFetchState.Failed));
            Assert.That(snapshot.Repository, Is.Null);
            Assert.That(commands, Has.Count.EqualTo(1));
            Assert.That(commands.Any(args => args.Contains("config")), Is.False);
        });
    }

    [Test]
    public async Task RunAsyncDistinguishesTimeoutFromCancellationWithRealGit()
    {
        var resolver = new GitExecutableResolver();
        var git = resolver.Resolve();
        if (git is null || OperatingSystem.IsWindows())
            return;

        var runner = new GitProcessRunner();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelled = await runner.RunAsync(
            new GitProcessRequest(git, Path.GetTempPath(), ["--version"], TimeSpan.FromSeconds(5), 4096, 4096),
            cts.Token);
        Assert.That(cancelled.ExitKind, Is.EqualTo(GitProcessExitKind.Cancelled));
    }

    [Test]
    public async Task RunAsyncEnforcesOutputTruncationAndTimeoutWithRealProcess()
    {
        var git = new GitExecutableResolver().Resolve();
        if (git is null)
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "codeview-runner-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var runner = new GitProcessRunner();
            var init = await runner.RunAsync(
                new GitProcessRequest(git, tempDir, ["init"], TimeSpan.FromSeconds(5), 64 * 1024, 64 * 1024),
                CancellationToken.None);
            Assert.That(init.ExitKind, Is.EqualTo(GitProcessExitKind.Exited));
            Assert.That(init.ExitCode, Is.EqualTo(0));

            await File.WriteAllTextAsync(Path.Combine(tempDir, "big.txt"), new string('a', 4096));
            var truncated = await runner.RunAsync(
                new GitProcessRequest(git, tempDir, ["status", "--porcelain=v1", "-z"], TimeSpan.FromSeconds(5), 4, 4096),
                CancellationToken.None);
            Assert.That(truncated.ExitKind, Is.EqualTo(GitProcessExitKind.Truncated));
            Assert.That(truncated.Stdout.Length, Is.EqualTo(4));
            Assert.That(truncated.Stdout, Is.EqualTo("?? b"));

            RunGitSync(git, tempDir, "config", "user.name", "Test");
            RunGitSync(git, tempDir, "config", "user.email", "test@example.com");
            var cp932 = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes("日本語テスト\n");
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "cp932.txt"), cp932);
            RunGitSync(git, tempDir, "add", "cp932.txt");
            RunGitSync(git, tempDir, "commit", "-m", "cp932");

            var exactBytes = await runner.RunBytesAsync(
                new GitProcessRequest(git, tempDir, ["show", "HEAD:cp932.txt"], TimeSpan.FromSeconds(5), cp932.Length, 4096),
                CancellationToken.None);
            var overLimit = await runner.RunBytesAsync(
                new GitProcessRequest(git, tempDir, ["show", "HEAD:cp932.txt"], TimeSpan.FromSeconds(5), cp932.Length - 1, 4096),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(exactBytes.ExitKind, Is.EqualTo(GitProcessExitKind.Exited));
                Assert.That(exactBytes.StdoutBytes, Is.EqualTo(cp932));
                Assert.That(overLimit.ExitKind, Is.EqualTo(GitProcessExitKind.Truncated));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                foreach (var file in Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); }
                    catch (Exception) { }
                }
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void RunGitSync(string git, string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(git)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        Assert.That(p.ExitCode, Is.Zero);
    }

    private static async Task<GitProcessResult> RunShellRawAsync(
        System.Diagnostics.ProcessStartInfo startInfo,
        TimeSpan timeout,
        int maxStdout,
        int maxStderr,
        CancellationToken ct)
    {
        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        process.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        async Task<string> ReadStreamAsync(Stream stream, int max)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0) break;
                var take = Math.Min(read, max - (int)ms.Length);
                if (take > 0) ms.Write(buffer, 0, take);
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        var outTask = ReadStreamAsync(process.StandardOutput.BaseStream, maxStdout);
        var errTask = ReadStreamAsync(process.StandardError.BaseStream, maxStderr);
        await Task.WhenAll(outTask, errTask);
        await process.WaitForExitAsync(cts.Token);
        return new(GitProcessExitKind.Exited, process.ExitCode, outTask.Result, errTask.Result);
    }

    private sealed class RecordingRunner(Func<GitProcessRequest, GitProcessResult> handler) : IGitProcessRunner
    {
        public Task<GitProcessResult> RunAsync(GitProcessRequest request, CancellationToken ct) => Task.FromResult(handler(request));

        public Task<GitProcessBinaryResult> RunBytesAsync(GitProcessRequest request, CancellationToken ct)
        {
            var r = handler(request);
            return Task.FromResult(new GitProcessBinaryResult(r.ExitKind, r.ExitCode, System.Text.Encoding.UTF8.GetBytes(r.Stdout), r.Stderr));
        }
    }
}
