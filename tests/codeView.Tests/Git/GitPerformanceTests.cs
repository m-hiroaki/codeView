using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Git;
using CodeView.Tests.Performance;

namespace CodeView.Tests.Git;

/// <summary>Opt-in baseline measurements for representative Git status, history, diff, and branch operations.</summary>
internal sealed class GitPerformanceTests
{
    [Test, Category("Performance")]
    public async Task MeasureGitStatusHistoryAndDiff()
    {
        var repoSetting = Environment.GetEnvironmentVariable("CODEVIEW_PERF_GIT_REPO");
        if (string.IsNullOrWhiteSpace(repoSetting))
            Assert.Ignore("CODEVIEW_PERF_GIT_REPOに測定対象リポジトリパスまたは 'fixture' を指定した時だけGit性能測定します。");

        var gitExe = new GitExecutableResolver().Resolve();
        if (gitExe is null)
            Assert.Ignore("Git executable is unavailable in this test environment.");

        var rounds = PerformanceReportHelpers.ParseBoundedInt(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_GIT_ROUNDS"), 3, 1, 20, "CODEVIEW_PERF_GIT_ROUNDS");
        var label = PerformanceReportHelpers.ValidateLabel(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_LABEL"), "git-baseline");
        var cache = Environment.GetEnvironmentVariable("CODEVIEW_PERF_CACHE") ?? "unknown";
        var targetFileOverride = Environment.GetEnvironmentVariable("CODEVIEW_PERF_GIT_FILE");

        var isFixture = string.Equals(repoSetting, "fixture", StringComparison.OrdinalIgnoreCase);
        string? tempRoot = null;
        string repoRoot;
        string? fixtureTargetFile = null;
        int? fixtureCommitCount = null;
        int? fixtureFileCount = null;

        try
        {
            if (isFixture)
            {
                fixtureCommitCount = PerformanceReportHelpers.ParseBoundedInt(
                    Environment.GetEnvironmentVariable("CODEVIEW_PERF_GIT_COMMITS"), 100, 2, 2000, "CODEVIEW_PERF_GIT_COMMITS");
                fixtureFileCount = PerformanceReportHelpers.ParseBoundedInt(
                    Environment.GetEnvironmentVariable("CODEVIEW_PERF_GIT_FILES"), 200, 1, 5000, "CODEVIEW_PERF_GIT_FILES");
                tempRoot = Path.Combine(Path.GetTempPath(), "codeview-git-perf-" + Guid.NewGuid().ToString("N"));
                repoRoot = Path.Combine(tempRoot, "repo");
                fixtureTargetFile = await CreateDeterministicFixtureAsync(gitExe!, repoRoot, fixtureCommitCount.Value, fixtureFileCount.Value);
            }
            else
            {
                repoRoot = Path.GetFullPath(repoSetting);
                Assert.That(Directory.Exists(repoRoot), Is.True, $"Repository directory not found: {repoRoot}");
            }

            var client = new GitClient();
            var workspacePath = SourcePath.Create(repoRoot, repoRoot);
            var gitVersion = await client.ProbeGitVersionAsync(gitExe!, repoRoot, CancellationToken.None);
            var headHash = RunGitOutput(gitExe!, repoRoot, "rev-parse", "HEAD").Trim();

            // Resolve a tracked target file outside the timed section.
            var initialSnapshot = await client.FetchWorkspaceSnapshotAsync(0, workspacePath, CancellationToken.None);
            Assert.That(initialSnapshot.FetchState, Is.EqualTo(GitFetchState.Complete), "Initial repository probe failed.");
            var initialDetail = await client.FetchCommitDetailAsync(initialSnapshot, headHash, CancellationToken.None);
            var targetRelative = !string.IsNullOrWhiteSpace(targetFileOverride)
                ? targetFileOverride!.Replace('\\', '/')
                : fixtureTargetFile
                    ?? initialDetail.Files.FirstOrDefault(f => f.Status != GitChangeKind.Deleted)?.RepoRelativePath
                    ?? RunGitOutput(gitExe!, repoRoot, "ls-files").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            Assert.That(targetRelative, Is.Not.Null.And.Not.Empty, "Could not resolve a tracked target file for Git measurements.");

            var targetFullPath = Path.Combine(repoRoot, targetRelative!.Replace('/', Path.DirectorySeparatorChar));
            Assert.That(File.Exists(targetFullPath), Is.True, $"Target file does not exist on disk: {targetFullPath}");
            var targetSourcePath = SourcePath.Create(targetFullPath, repoRoot);
            var targetStamp = new SourceStamp(new FileInfo(targetFullPath).Length, File.GetLastWriteTimeUtc(targetFullPath));

            var targetHistoryProbe = await client.FetchCommitHistoryAsync(
                initialSnapshot, GitHistoryScope.CurrentFile, targetRelative, 0, 5, CancellationToken.None);
            var diffCommitHash = targetHistoryProbe.Commits.FirstOrDefault()?.CommitHash ?? headHash;
            var diffTargetPath = targetHistoryProbe.Commits.FirstOrDefault()?.PathAtCommit ?? targetRelative;
            var diffRef = new GitDiffRef(GitDiffTargetKind.CommitVsParent, $"{diffCommitHash}^1", diffCommitHash, diffCommitHash[..7], diffTargetPath);

            var statusTimes = new List<double>(rounds);
            var workspaceHistoryTimes = new List<double>(rounds);
            var fileHistoryTimes = new List<double>(rounds);
            var commitDetailTimes = new List<double>(rounds);
            var fileDiffHunkTimes = new List<double>(rounds);
            var unifiedDiffCompactTimes = new List<double>(rounds);
            var unifiedDiffFullTimes = new List<double>(rounds);
            var localBranchesTimes = new List<double>(rounds);

            int statusEntryCount = 0, workspaceHistoryCount = 0, fileHistoryCount = 0;
            int commitDetailFileCount = 0, hunkCount = 0, compactDiffLines = 0, fullDiffLines = 0, branchCount = 0;

            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            using var memory = new ProcessMemory();
            var memoryBefore = memory.ReadBytes();
            var peakMemory = memoryBefore;
            var allocatedBefore = GC.GetTotalAllocatedBytes(true);
            var pauseBefore = GC.GetTotalPauseDuration();
            var collectionsBefore = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
            using var sampling = new CancellationTokenSource();
            var samples = 0;
            var sampler = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        peakMemory = Math.Max(peakMemory, memory.ReadBytes());
                        samples++;
                        await Task.Delay(10, sampling.Token);
                    }
                }
                catch (OperationCanceledException) when (sampling.IsCancellationRequested) { }
            });

            var watch = new Stopwatch();
            try
            {
                for (var round = 1; round <= rounds; round++)
                {
                    watch.Restart();
                    var snapshot = await client.FetchWorkspaceSnapshotAsync(round, workspacePath, CancellationToken.None);
                    watch.Stop();
                    Assert.That(snapshot.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    statusTimes.Add(watch.Elapsed.TotalMilliseconds);
                    statusEntryCount = snapshot.ParsedEntryCount;

                    watch.Restart();
                    var wsHistory = await client.FetchCommitHistoryAsync(snapshot, GitHistoryScope.Workspace, null, 0, 50, CancellationToken.None);
                    watch.Stop();
                    Assert.That(wsHistory.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    workspaceHistoryTimes.Add(watch.Elapsed.TotalMilliseconds);
                    workspaceHistoryCount = wsHistory.Commits.Count;

                    watch.Restart();
                    var fileHistory = await client.FetchCommitHistoryAsync(snapshot, GitHistoryScope.CurrentFile, targetRelative, 0, 50, CancellationToken.None);
                    watch.Stop();
                    Assert.That(fileHistory.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    fileHistoryTimes.Add(watch.Elapsed.TotalMilliseconds);
                    fileHistoryCount = fileHistory.Commits.Count;

                    watch.Restart();
                    var detail = await client.FetchCommitDetailAsync(snapshot, headHash, CancellationToken.None);
                    watch.Stop();
                    Assert.That(detail.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    commitDetailTimes.Add(watch.Elapsed.TotalMilliseconds);
                    commitDetailFileCount = detail.Files.Count;

                    watch.Restart();
                    var fileDiff = await client.FetchFileDiffAsync(snapshot, round, targetSourcePath, targetStamp, round, CancellationToken.None);
                    watch.Stop();
                    Assert.That(fileDiff.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    fileDiffHunkTimes.Add(watch.Elapsed.TotalMilliseconds);
                    hunkCount = fileDiff.Hunks.Count;

                    watch.Restart();
                    var compactDiff = await client.FetchUnifiedDiffAsync(
                        snapshot, diffRef, GitDiffContextMode.Compact, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
                    watch.Stop();
                    Assert.That(compactDiff.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    unifiedDiffCompactTimes.Add(watch.Elapsed.TotalMilliseconds);
                    compactDiffLines = compactDiff.UnifiedLines.Count;

                    watch.Restart();
                    var fullDiff = await client.FetchUnifiedDiffAsync(
                        snapshot, diffRef, GitDiffContextMode.Full, bytes => FileReader.DetectDiffBodyEncoding(bytes), CancellationToken.None);
                    watch.Stop();
                    Assert.That(fullDiff.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    unifiedDiffFullTimes.Add(watch.Elapsed.TotalMilliseconds);
                    fullDiffLines = fullDiff.UnifiedLines.Count;

                    watch.Restart();
                    var branches = await client.FetchLocalBranchesAsync(snapshot, CancellationToken.None);
                    watch.Stop();
                    Assert.That(branches.FetchState, Is.EqualTo(GitFetchState.Complete).Or.EqualTo(GitFetchState.Partial));
                    localBranchesTimes.Add(watch.Elapsed.TotalMilliseconds);
                    branchCount = branches.Branches.Count;
                }
            }
            finally
            {
                sampling.Cancel();
                await sampler;
            }

            Assert.That(File.Exists(Path.Combine(repoRoot, ".git", "index.lock")), Is.False, "Read-only Git operations must not create index.lock.");

            peakMemory = Math.Max(peakMemory, memory.ReadBytes());
            var gc = GC.GetGCMemoryInfo();
            var version = typeof(GitClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var report = new
            {
                FormatVersion = 1,
                Scenario = "git-status-history-diff",
                Label = label,
                MeasuredAtUtc = DateTimeOffset.UtcNow,
                ProductInformationalVersion = version,
                Os = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                Runtime = Environment.Version.ToString(),
                CacheCondition = cache,
                GitVersion = gitVersion?.RawText ?? "unknown",
                InputMode = isFixture ? "deterministic-fixture" : "existing-repository",
                FixtureCommits = fixtureCommitCount,
                FixtureFiles = fixtureFileCount,
                RepositoryHeadCommit = headHash,
                TargetFile = targetRelative,
                DiffCommit = diffCommitHash,
                Rounds = rounds,
                ObservedCounts = new
                {
                    StatusEntries = statusEntryCount,
                    WorkspaceHistoryPage = workspaceHistoryCount,
                    FileHistoryPage = fileHistoryCount,
                    CommitDetailFiles = commitDetailFileCount,
                    FileDiffHunks = hunkCount,
                    UnifiedDiffCompactLines = compactDiffLines,
                    UnifiedDiffFullLines = fullDiffLines,
                    LocalBranches = branchCount
                },
                Operations = new
                {
                    WorkspaceSnapshot = PerformanceReportHelpers.Summarize(statusTimes),
                    WorkspaceHistory = PerformanceReportHelpers.Summarize(workspaceHistoryTimes),
                    FileHistory = PerformanceReportHelpers.Summarize(fileHistoryTimes),
                    CommitDetail = PerformanceReportHelpers.Summarize(commitDetailTimes),
                    FileDiffHunks = PerformanceReportHelpers.Summarize(fileDiffHunkTimes),
                    UnifiedDiffCompact = PerformanceReportHelpers.Summarize(unifiedDiffCompactTimes),
                    UnifiedDiffFull = PerformanceReportHelpers.Summarize(unifiedDiffFullTimes),
                    LocalBranches = PerformanceReportHelpers.Summarize(localBranchesTimes)
                },
                HostCpuMilliseconds = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
                HostAllocatedBytes = GC.GetTotalAllocatedBytes(true) - allocatedBefore,
                MemoryMetric = memory.Metric,
                HostMemoryBefore = memoryBefore,
                HostSampledPeakMemory = peakMemory,
                HostMemoryIncrease = peakMemory - memoryBefore,
                SamplingIntervalMilliseconds = 10,
                SampleCount = samples,
                GcPauseTotalMilliseconds = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds,
                GcCollections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collectionsBefore[i]).ToArray(),
                LastGcHeapBytes = gc.HeapSizeBytes,
                LastGcFragmentationBytes = gc.FragmentedBytes,
                LastGcLohBytes = gc.GenerationInfo[3].SizeAfterBytes,
                ChildProcessMetrics = "not-measured; git child process CPU/memory is external to host",
                IndividualGcPauses = "not-traced",
                GuiRendering = "not-measured"
            };

            var output = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestResults", $"{label}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            TestContext.AddTestAttachment(output);
            TestContext.Progress.WriteLine(JsonSerializer.Serialize(report));
        }
        finally
        {
            if (tempRoot is not null && Directory.Exists(tempRoot))
            {
                foreach (var file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); }
                    catch (Exception) { }
                }
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task<string> CreateDeterministicFixtureAsync(string gitExe, string repoRoot, int commits, int files)
    {
        Directory.CreateDirectory(repoRoot);
        RunGit(gitExe, repoRoot, "init", "-b", "main");
        RunGit(gitExe, repoRoot, "config", "user.name", "Perf Fixture");
        RunGit(gitExe, repoRoot, "config", "user.email", "perf@example.com");

        var srcDir = Path.Combine(repoRoot, "src");
        Directory.CreateDirectory(srcDir);
        for (var i = 0; i < files; i++)
        {
            var group = Path.Combine(srcDir, $"mod-{i / 50:D2}");
            Directory.CreateDirectory(group);
            var builder = new StringBuilder();
            builder.AppendLine($"namespace PerfFixture.Mod{i / 50:D2};");
            builder.AppendLine($"public static class Item{i:D4}");
            builder.AppendLine("{");
            for (var line = 0; line < 40; line++)
                builder.AppendLine($"    public static int Value{line:D2}() => {i * 100 + line};");
            builder.AppendLine("}");
            await File.WriteAllTextAsync(Path.Combine(group, $"Item{i:D4}.cs"), builder.ToString());
        }

        RunGit(gitExe, repoRoot, "add", ".");
        RunGit(gitExe, repoRoot, "commit", "-q", "-m", "initial fixture commit");

        const string targetRelative = "src/mod-00/Item0000.cs";
        var targetPath = Path.Combine(repoRoot, "src", "mod-00", "Item0000.cs");
        for (var c = 2; c <= commits; c++)
        {
            var content = await File.ReadAllTextAsync(targetPath);
            var updated = content.Replace(
                $"Value{(c - 2) % 40:D2}() => {(c - 2) % 40}",
                $"Value{(c - 2) % 40:D2}() => {c * 1000}",
                StringComparison.Ordinal);
            if (updated == content)
                updated = content + $"// revision {c}\n";
            await File.WriteAllTextAsync(targetPath, updated);
            RunGit(gitExe, repoRoot, "add", targetRelative);
            RunGit(gitExe, repoRoot, "commit", "-q", "-m", $"fixture commit {c:D4}");
        }

        // Add local branches and a working-tree modification + untracked file for realistic status/diff.
        RunGit(gitExe, repoRoot, "branch", "release/v1");
        RunGit(gitExe, repoRoot, "branch", "feature/perf-sample");
        await File.AppendAllTextAsync(targetPath, "// uncommitted working tree change\n");
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "untracked-note.txt"), "untracked\n");
        return targetRelative;
    }

    private static string RunGitOutput(string gitExe, string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = gitExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    private static void RunGit(string gitExe, string workingDirectory, params string[] args)
    {
        _ = RunGitOutput(gitExe, workingDirectory, args);
    }
}
