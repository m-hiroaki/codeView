using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using CodeView.Navigation;
using CodeView.Tests.Performance;

namespace CodeView.Tests.Navigation;

/// <summary>Opt-in baseline measurements for Roslyn and clangd startup, first request, and subsequent requests.</summary>
internal sealed class LanguageServerPerformanceTests
{
    [Test, Category("Performance")]
    public async Task MeasureRoslynStartupAndRequests()
    {
        var enabled = PerformanceReportHelpers.IsFlagEnabled(Environment.GetEnvironmentVariable("CODEVIEW_PERF_LSP"), "CODEVIEW_PERF_LSP")
            || PerformanceReportHelpers.IsFlagEnabled(Environment.GetEnvironmentVariable("CODEVIEW_PERF_ROSLYN"), "CODEVIEW_PERF_ROSLYN");
        if (!enabled)
            Assert.Ignore("CODEVIEW_PERF_LSP=1 または CODEVIEW_PERF_ROSLYN=1 指定時だけRoslyn性能測定します。");

        var executable = Environment.GetEnvironmentVariable("CODEVIEW_TEST_ROSLYN");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            Assert.Ignore("CODEVIEW_TEST_ROSLYNが未設定または存在しないためRoslyn性能測定をスキップします。");
        executable = Path.GetFullPath(executable!);

        var rounds = PerformanceReportHelpers.ParseBoundedInt(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_LSP_ROUNDS"), 5, 1, 50, "CODEVIEW_PERF_LSP_ROUNDS");
        var label = PerformanceReportHelpers.ValidateLabel(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_LABEL"), "roslyn-baseline");
        var cache = Environment.GetEnvironmentVariable("CODEVIEW_PERF_CACHE") ?? "unknown";

        var root = new DirectoryInfo(LspFilePath.Resolve(Directory.CreateTempSubdirectory("codeview-roslyn-perf-").FullName));
        try
        {
            // Create and restore fixture completely outside the measured window.
            var fixture = await CreateRoslynFixtureAsync(root.FullName);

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

            double firstRequestMs;
            double readyDefinitionMs;
            bool firstReplyIsPartial;
            int readyPollCount = 0;
            var subsequentDefTimes = new List<double>(rounds);
            var subsequentRefTimes = new List<double>(rounds);
            double shutdownMs;
            string? configuration;
            string? positionEncoding;

            try
            {
                var roslyn = new RoslynNavigation(root.FullName, fixture.Project);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var totalWatch = Stopwatch.StartNew();
                var session = roslyn.CreateSession(executable);
                try
                {
                    var first = await roslyn.SearchAsync(
                        session, SemanticOperation.Definition, fixture.Uri, 1, fixture.Text, _ => new(4, 21), deadline.Token);
                    firstRequestMs = totalWatch.Elapsed.TotalMilliseconds;
                    firstReplyIsPartial = first.IsPartial;

                    var ready = first;
                    while (ready.IsPartial && ready.Configuration == Path.GetFileName(fixture.Project))
                    {
                        readyPollCount++;
                        await Task.Delay(100, deadline.Token);
                        ready = await roslyn.SearchAsync(
                            session, SemanticOperation.Definition, fixture.Uri, 1, fixture.Text, _ => new(4, 21), deadline.Token);
                    }
                    readyDefinitionMs = totalWatch.Elapsed.TotalMilliseconds;
                    Assert.That(ready.IsPartial, Is.False, ready.Status);
                    Assert.That(ready.Locations.GetArrayLength(), Is.EqualTo(1));
                    configuration = ready.Configuration;
                    positionEncoding = ready.PositionEncoding;

                    var reqWatch = new Stopwatch();
                    for (var i = 0; i < rounds; i++)
                    {
                        reqWatch.Restart();
                        var def = await roslyn.SearchAsync(
                            session, SemanticOperation.Definition, fixture.Uri, 1, fixture.Text, _ => new(4, 21), deadline.Token);
                        reqWatch.Stop();
                        Assert.That(def.IsPartial, Is.False, def.Status);
                        Assert.That(def.Locations.GetArrayLength(), Is.EqualTo(1));
                        subsequentDefTimes.Add(reqWatch.Elapsed.TotalMilliseconds);

                        reqWatch.Restart();
                        var refs = await roslyn.SearchAsync(
                            session, SemanticOperation.References, fixture.Uri, 1, fixture.Text, _ => new(4, 21), deadline.Token);
                        reqWatch.Stop();
                        Assert.That(refs.IsPartial, Is.False, refs.Status);
                        Assert.That(refs.Locations.GetArrayLength(), Is.GreaterThanOrEqualTo(2));
                        subsequentRefTimes.Add(reqWatch.Elapsed.TotalMilliseconds);
                    }
                }
                finally
                {
                    var shutdownWatch = Stopwatch.StartNew();
                    await session.DisposeAsync();
                    shutdownWatch.Stop();
                    shutdownMs = shutdownWatch.Elapsed.TotalMilliseconds;
                }
            }
            finally
            {
                sampling.Cancel();
                await sampler;
            }

            peakMemory = Math.Max(peakMemory, memory.ReadBytes());
            var gc = GC.GetGCMemoryInfo();
            var version = typeof(RoslynNavigation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var report = new
            {
                FormatVersion = 1,
                Scenario = "roslyn-startup-and-requests",
                Label = label,
                MeasuredAtUtc = DateTimeOffset.UtcNow,
                ProductInformationalVersion = version,
                Os = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                Runtime = Environment.Version.ToString(),
                CacheCondition = cache,
                ServerExecutableName = Path.GetFileName(executable),
                Configuration = configuration,
                PositionEncoding = positionEncoding,
                Rounds = rounds,
                FirstRequestMilliseconds = firstRequestMs,
                FirstReplyIsPartial = firstReplyIsPartial,
                ReadyDefinitionMilliseconds = readyDefinitionMs,
                ReadyPollCount = readyPollCount,
                SubsequentDefinition = PerformanceReportHelpers.Summarize(subsequentDefTimes),
                SubsequentReferences = PerformanceReportHelpers.Summarize(subsequentRefTimes),
                ShutdownMilliseconds = shutdownMs,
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
                ChildProcessMetrics = "not-measured; Roslyn language server process CPU/memory is external to host",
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
            await DeleteDirectoryWithRetryAsync(root);
        }
    }

    [Test, Category("Performance")]
    public async Task MeasureClangdStartupAndRequests()
    {
        var enabled = PerformanceReportHelpers.IsFlagEnabled(Environment.GetEnvironmentVariable("CODEVIEW_PERF_LSP"), "CODEVIEW_PERF_LSP")
            || PerformanceReportHelpers.IsFlagEnabled(Environment.GetEnvironmentVariable("CODEVIEW_PERF_CLANGD"), "CODEVIEW_PERF_CLANGD");
        if (!enabled)
            Assert.Ignore("CODEVIEW_PERF_LSP=1 または CODEVIEW_PERF_CLANGD=1 指定時だけclangd性能測定します。");

        var executable = Environment.GetEnvironmentVariable("CODEVIEW_TEST_CLANGD");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            Assert.Ignore("CODEVIEW_TEST_CLANGDが未設定または存在しないためclangd性能測定をスキップします。");
        executable = Path.GetFullPath(executable!);

        var rounds = PerformanceReportHelpers.ParseBoundedInt(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_LSP_ROUNDS"), 5, 1, 50, "CODEVIEW_PERF_LSP_ROUNDS");
        var label = PerformanceReportHelpers.ValidateLabel(
            Environment.GetEnvironmentVariable("CODEVIEW_PERF_LABEL"), "clangd-baseline");
        var cache = Environment.GetEnvironmentVariable("CODEVIEW_PERF_CACHE") ?? "unknown";

        var temporary = Directory.CreateTempSubdirectory("codeview-clangd-perf-");
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(temporary.FullName, "src")).FullName;
            var cacheDir = Path.Combine(temporary.FullName, "cache");
            var header = Path.Combine(workspace, "api.h");
            var api = Path.Combine(workspace, "api.cpp");
            var caller = Path.Combine(workspace, "caller.cpp");
            var extra = Path.Combine(workspace, "other.cpp");
            var configurationPath = Path.Combine(workspace, "compile_commands.json");

            const string prefix = "#include \"api.h\"\n";
            const string goodCall = "int calling() { return run(1); }\n";
            const string callerText = prefix + goodCall;
            await File.WriteAllTextAsync(header, "int run(int);\nint run(char);\n");
            await File.WriteAllTextAsync(api, prefix + "int run(int n) { return n; }\nint run(char n) { return n; }\n");
            await File.WriteAllTextAsync(caller, callerText);
            await File.WriteAllTextAsync(extra, prefix + "int secondary() { return run(2); }\nint differently() { return run('x'); }\n");
            var records = new[] { api, caller, extra }.Select(file => new
            {
                directory = workspace,
                file = Path.GetFileName(file),
                arguments = new[] { "clang++", "-c", Path.GetFileName(file) }
            });
            await File.WriteAllTextAsync(configurationPath, JsonSerializer.Serialize(records));

            var callerUri = new Uri(caller).AbsoluteUri;
            var targetColumn = goodCall.IndexOf("run", StringComparison.Ordinal);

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

            double firstRequestMs;
            double readyDefinitionMs;
            bool firstReplyIsPartial;
            int readyPollCount = 0;
            var subsequentDefTimes = new List<double>(rounds);
            var subsequentRefTimes = new List<double>(rounds);
            double shutdownMs;
            string? configuration;
            string? positionEncoding;

            try
            {
                var clang = new ClangdNavigation(workspace, configurationPath, cacheDir);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var totalWatch = Stopwatch.StartNew();
                var session = clang.CreateSession(executable);
                try
                {
                    var first = await clang.SearchAsync(
                        session, SemanticOperation.Definition, callerUri, "cpp", 1, callerText, _ => new(1, targetColumn), deadline.Token);
                    firstRequestMs = totalWatch.Elapsed.TotalMilliseconds;
                    firstReplyIsPartial = first.IsPartial;

                    var ready = first;
                    while (ready.IsPartial)
                    {
                        readyPollCount++;
                        await Task.Delay(50, deadline.Token);
                        ready = await clang.SearchAsync(
                            session, SemanticOperation.Definition, callerUri, "cpp", 1, callerText, _ => new(1, targetColumn), deadline.Token);
                    }
                    readyDefinitionMs = totalWatch.Elapsed.TotalMilliseconds;
                    Assert.That(ready.IsPartial, Is.False, ready.Status);
                    Assert.That(ready.Locations.GetArrayLength(), Is.GreaterThanOrEqualTo(1));
                    configuration = ready.Configuration;
                    positionEncoding = ready.PositionEncoding;

                    var reqWatch = new Stopwatch();
                    for (var i = 0; i < rounds; i++)
                    {
                        reqWatch.Restart();
                        var def = await clang.SearchAsync(
                            session, SemanticOperation.Definition, callerUri, "cpp", 1, callerText, _ => new(1, targetColumn), deadline.Token);
                        reqWatch.Stop();
                        Assert.That(def.IsPartial, Is.False, def.Status);
                        Assert.That(def.Locations.GetArrayLength(), Is.GreaterThanOrEqualTo(1));
                        subsequentDefTimes.Add(reqWatch.Elapsed.TotalMilliseconds);

                        reqWatch.Restart();
                        var refs = await clang.SearchAsync(
                            session, SemanticOperation.References, callerUri, "cpp", 1, callerText, _ => new(1, targetColumn), deadline.Token);
                        reqWatch.Stop();
                        Assert.That(refs.IsPartial, Is.False, refs.Status);
                        Assert.That(refs.Locations.GetArrayLength(), Is.GreaterThanOrEqualTo(2));
                        subsequentRefTimes.Add(reqWatch.Elapsed.TotalMilliseconds);
                    }
                }
                finally
                {
                    var shutdownWatch = Stopwatch.StartNew();
                    await session.DisposeAsync();
                    shutdownWatch.Stop();
                    shutdownMs = shutdownWatch.Elapsed.TotalMilliseconds;
                }
            }
            finally
            {
                sampling.Cancel();
                await sampler;
            }

            peakMemory = Math.Max(peakMemory, memory.ReadBytes());
            var gc = GC.GetGCMemoryInfo();
            var version = typeof(ClangdNavigation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var report = new
            {
                FormatVersion = 1,
                Scenario = "clangd-startup-and-requests",
                Label = label,
                MeasuredAtUtc = DateTimeOffset.UtcNow,
                ProductInformationalVersion = version,
                Os = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                Runtime = Environment.Version.ToString(),
                CacheCondition = cache,
                ServerExecutableName = Path.GetFileName(executable),
                Configuration = configuration,
                PositionEncoding = positionEncoding,
                Rounds = rounds,
                FirstRequestMilliseconds = firstRequestMs,
                FirstReplyIsPartial = firstReplyIsPartial,
                ReadyDefinitionMilliseconds = readyDefinitionMs,
                ReadyPollCount = readyPollCount,
                SubsequentDefinition = PerformanceReportHelpers.Summarize(subsequentDefTimes),
                SubsequentReferences = PerformanceReportHelpers.Summarize(subsequentRefTimes),
                ShutdownMilliseconds = shutdownMs,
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
                ChildProcessMetrics = "not-measured; clangd language server process CPU/memory is external to host",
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
            await DeleteDirectoryWithRetryAsync(temporary);
        }
    }

    private static async Task<(string Project, string Uri, string Text)> CreateRoslynFixtureAsync(string root)
    {
        const string projectStart = """
            <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup><TargetFramework>net10.0</TargetFramework><DefineConstants>SELECT_INT</DefineConstants></PropertyGroup>
            """;
        const string caller = """
            using Library;
            class Caller
            {
                int Unrelated() => 0;
                int One() => Api.Run(1);
                int Two() => Api.Run(2);
                string Other() => Api.Run("x");
                // Run(3);
            }
            """;
        var app = Directory.CreateDirectory(Path.Combine(root, "App")).FullName;
        var lib = Directory.CreateDirectory(Path.Combine(root, "Lib")).FullName;
        var appProject = Path.Combine(app, "App.csproj");
        var libProject = Path.Combine(lib, "Lib.csproj");
        const string reference = """<ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>""";
        await File.WriteAllTextAsync(appProject, projectStart + reference + "</Project>");
        await File.WriteAllTextAsync(libProject, projectStart + "</Project>");
        var path = Path.Combine(app, "Caller.cs");
        await File.WriteAllTextAsync(path, caller);
        await File.WriteAllTextAsync(Path.Combine(lib, "Api.cs"), """
            namespace Library;
            #if SELECT_INT
            public static class Api { public static int Run(int value) => value; public static string Run(string value) => value; }
            #else
            public static class Api { public static int Run(int value) => -1; public static string Run(string value) => value; }
            #endif
            """);

        var solution = Path.Combine(root, "Probe.slnx");
        await File.WriteAllTextAsync(solution,
            """<Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>""");
        await DotnetAsync(root, "restore", appProject, "--ignore-failed-sources", "--disable-build-servers");
        return (solution, new Uri(path).AbsoluteUri, caller);
    }

    private static async Task DotnetAsync(string root, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        var messages = await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(process.ExitCode, Is.Zero, string.Concat(messages));
    }

    private static async Task DeleteDirectoryWithRetryAsync(DirectoryInfo root)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { root.Delete(recursive: true); return; }
            catch (IOException) when (OperatingSystem.IsWindows() && attempt < 50) { await Task.Delay(200); }
        }
    }
}
