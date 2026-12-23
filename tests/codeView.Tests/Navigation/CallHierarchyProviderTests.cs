using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Resources;

namespace CodeView.Tests.Navigation;

internal sealed class CallHierarchyProviderTests
{
    private static readonly ExclusionPolicy DefaultPolicy = new(["bin", "obj", ".git"]);

    [TestCase(RoslynCallHierarchySupportMode.Full, CallHierarchyCompletionKind.Complete, "Roslyn")]
    [TestCase(RoslynCallHierarchySupportMode.PartialWithNotice, CallHierarchyCompletionKind.Partial, "Roslyn（一部制限あり）")]
    public async Task RoslynQueryFromPositionBuildsSnapshotWithSelfRecursionAndSupportMode(
        RoslynCallHierarchySupportMode mode,
        CallHierarchyCompletionKind expectedStatus,
        string expectedEngineLabel)
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-roslyn-ch-");
        try
        {
            var projectPath = Path.Combine(workspace.FullName, "App.slnx");
            var sourcePath = Path.Combine(workspace.FullName, "Program.cs");
            const string sourceText = "class Demo {\n    void Caller() => Target();\n    void Target() { Callee(); }\n    void Callee() {}\n}\n";
            await File.WriteAllTextAsync(projectPath, "<Solution />");
            await File.WriteAllTextAsync(sourcePath, sourceText);

            var canonicalSource = LspFilePath.Resolve(sourcePath);
            var sourceUri = new Uri(canonicalSource).AbsoluteUri;
            using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["originName"] = "Target",
                ["originLine"] = 2,
                ["originCol"] = 9,
                ["callerName"] = "Caller",
                ["callerUri"] = sourceUri,
                ["callerLine"] = 1,
                ["callerCol"] = 9,
                ["calleeName"] = "Callee",
                ["calleeUri"] = sourceUri,
                ["calleeLine"] = 3,
                ["calleeCol"] = 9,
                ["includeSelfRecursion"] = true
            });

            var roslyn = new RoslynNavigation(workspace.FullName, projectPath);
            await using var session = roslyn.CreateSession(lsp.ExecutablePath);
            var files = new FileReader(new SourceAccess());
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;
            var provider = new RoslynCallHierarchyProvider(roslyn, files, mode);

            var result = await provider.QueryFromPositionAsync(
                session, SourcePath.Create(workspace.FullName, workspace.FullName),
                DefaultPolicy, sp, 1, sourceText, stamp, sourceText.IndexOf("Target", StringComparison.Ordinal),
                CancellationToken.None);

            Assert.That(result.Status, Is.EqualTo(expectedStatus));
            Assert.That(result.Snapshot, Is.Not.Null);
            Assert.That(result.Snapshot!.EngineLabel, Is.EqualTo(expectedEngineLabel));
            Assert.That(result.Snapshot.Origin.DisplayLabel, Does.Contain("Target"));
            Assert.That(result.Snapshot.Incoming.VisibleNodes, Has.Count.EqualTo(1));
            Assert.That(result.Snapshot.Outgoing.VisibleNodes, Has.Count.EqualTo(1));
            Assert.That(result.Snapshot.HasSelfRecursion, Is.True);
            Assert.That(result.Snapshot.SelfRecursionCount, Is.EqualTo(1));
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RoslynProviderHandlesUnsupportedEmptyAmbiguousAndOversizedResponses()
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-roslyn-ch-edge-");
        try
        {
            var projectPath = Path.Combine(workspace.FullName, "App.slnx");
            var sourcePath = Path.Combine(workspace.FullName, "Program.cs");
            const string sourceText = "class Demo {\n    void Target() {}\n}\n";
            await File.WriteAllTextAsync(projectPath, "<Solution />");
            await File.WriteAllTextAsync(sourcePath, sourceText);

            var files = new FileReader(new SourceAccess());
            var root = SourcePath.Create(workspace.FullName, workspace.FullName);
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;

            // 1. SupportMode.Unsupported short-circuits immediately
            using var lspUnsupported = await FakeCallHierarchyLspFixture.CreateAsync(new() { ["callHierarchyProvider"] = false });
            var roslynUnsupported = new RoslynNavigation(workspace.FullName, projectPath);
            await using var sessionUnsupported = roslynUnsupported.CreateSession(lspUnsupported.ExecutablePath);
            var disabledProvider = new RoslynCallHierarchyProvider(roslynUnsupported, files, RoslynCallHierarchySupportMode.Unsupported);
            var disabledResult = await disabledProvider.QueryFromPositionAsync(
                sessionUnsupported, root, DefaultPolicy, sp, 1, sourceText, stamp, 18, CancellationToken.None);
            Assert.That(disabledResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));

            // 2. Server does not advertise callHierarchyProvider -> Unsupported
            var enabledProvider = new RoslynCallHierarchyProvider(roslynUnsupported, files, RoslynCallHierarchySupportMode.Full);
            var noCapResult = await enabledProvider.QueryFromPositionAsync(
                sessionUnsupported, root, DefaultPolicy, sp, 1, sourceText, stamp, 18, CancellationToken.None);
            Assert.That(noCapResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));

            // 3. Empty prepare, ambiguous prepare, and oversized incoming response
            using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new() { ["prepareMode"] = "empty" });
            var roslyn = new RoslynNavigation(workspace.FullName, projectPath);
            await using var session = roslyn.CreateSession(lsp.ExecutablePath);
            var provider = new RoslynCallHierarchyProvider(roslyn, files, RoslynCallHierarchySupportMode.Full);

            var emptyResult = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 1, sourceText, stamp, 18, CancellationToken.None);
            Assert.That(emptyResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Empty));

            await lsp.UpdateConfigAsync(new() { ["prepareMode"] = "ambiguous" });
            var ambigResult = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 2, sourceText, stamp, 18, CancellationToken.None);
            Assert.That(ambigResult.Status, Is.EqualTo(CallHierarchyCompletionKind.Partial));
            Assert.That(ambigResult.Notice, Does.Contain("複数候補"));

            await lsp.UpdateConfigAsync(new() { ["prepareMode"] = "normal", ["oversizedIncoming"] = true });
            var oversizedResult = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 3, sourceText, stamp, 18, CancellationToken.None);
            Assert.That(oversizedResult.Status, Is.EqualTo(CallHierarchyCompletionKind.ResponseTruncated));
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RoslynQueryFromItemHandlesDirectFetchReprepareRetryAndDeletedFile()
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-roslyn-ch-item-");
        try
        {
            var projectPath = Path.Combine(workspace.FullName, "App.slnx");
            var sourcePath = Path.Combine(workspace.FullName, "Program.cs");
            const string sourceText = "class Demo {\n    void Caller() => Target();\n    void Target() { Callee(); }\n    void Callee() {}\n}\n";
            await File.WriteAllTextAsync(projectPath, "<Solution />");
            await File.WriteAllTextAsync(sourcePath, sourceText);

            var canonicalSource = LspFilePath.Resolve(sourcePath);
            var sourceUri = new Uri(canonicalSource).AbsoluteUri;
            using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["originName"] = "Target",
                ["originLine"] = 2,
                ["originCol"] = 9,
                ["callerName"] = "Caller",
                ["callerUri"] = sourceUri,
                ["callerLine"] = 1,
                ["callerCol"] = 9,
                ["calleeName"] = "Callee",
                ["calleeUri"] = sourceUri,
                ["calleeLine"] = 3,
                ["calleeCol"] = 9
            });

            var roslyn = new RoslynNavigation(workspace.FullName, projectPath);
            await using var session = roslyn.CreateSession(lsp.ExecutablePath);
            var files = new FileReader(new SourceAccess());
            var root = SourcePath.Create(workspace.FullName, workspace.FullName);
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;
            var provider = new RoslynCallHierarchyProvider(roslyn, files, RoslynCallHierarchySupportMode.Full);

            var initial = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 1, sourceText, stamp, sourceText.IndexOf("Target", StringComparison.Ordinal),
                CancellationToken.None);
            Assert.That(initial.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));
            var originNode = initial.Snapshot!.Origin;

            // 1. Direct QueryFromItemAsync without re-prepare (same generation, unchanged stamp)
            var direct = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(direct.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));

            // 2. Generation mismatch triggers ReprepareFromNodeAsync
            var reprepared = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, expectedSessionGeneration: session.SessionGeneration + 99, CancellationToken.None);
            Assert.That(reprepared.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));

            // 3. LspRequestException on incomingCalls triggers fallback ReprepareFromNodeAsync retry
            await lsp.UpdateConfigAsync(new()
            {
                ["originName"] = "Target",
                ["originLine"] = 2,
                ["originCol"] = 9,
                ["callerUri"] = sourceUri,
                ["calleeUri"] = sourceUri,
                ["failIncomingOnce"] = true
            });
            var retried = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(retried.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));

            // 4. Modified file on disk triggers stamp mismatch + re-read + reprepare
            await lsp.UpdateConfigAsync(new()
            {
                ["originName"] = "Target",
                ["originLine"] = 2,
                ["originCol"] = 9,
                ["callerUri"] = sourceUri,
                ["calleeUri"] = sourceUri
            });
            await File.WriteAllTextAsync(sourcePath, sourceText + "// updated\n");
            var modified = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(modified.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));

            // 5. Deleted file returns Failed
            File.Delete(sourcePath);
            var deleted = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(deleted.Status, Is.EqualTo(CallHierarchyCompletionKind.Failed));
            Assert.That(deleted.Notice, Does.Contain("見つかりません"));
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClangdQueryFromPositionAndItemCoversOfficialSyntheticEdgeCasesAndReprepare()
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-clangd-ch-");
        var cacheRoot = Directory.CreateTempSubdirectory("codeview-clangd-cache-");
        try
        {
            var sourcePath = Path.Combine(workspace.FullName, "main.cpp");
            var cPath = Path.Combine(workspace.FullName, "helper.c");
            const string sourceText = "void callee() {}\nvoid target() { callee(); }\nvoid caller() { target(); }\n";
            await File.WriteAllTextAsync(sourcePath, sourceText);
            await File.WriteAllTextAsync(cPath, "void helper(void) {}\n");

            var canonicalRoot = LspFilePath.Resolve(workspace.FullName);
            var canonicalSource = LspFilePath.Resolve(sourcePath);
            var canonicalC = LspFilePath.Resolve(cPath);
            var sourceUri = new Uri(canonicalSource).AbsoluteUri;

            var compDbPath = Path.Combine(workspace.FullName, "compile_commands.json");
            await File.WriteAllTextAsync(compDbPath, JsonSerializer.Serialize(new[]
            {
                new { directory = canonicalRoot, file = canonicalSource, arguments = new[] { "clang++", "-c", canonicalSource } },
                new { directory = canonicalRoot, file = canonicalC, arguments = new[] { "clang", "-c", canonicalC } }
            }));

            using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdReady"] = true,
                ["originName"] = "target",
                ["originLine"] = 1,
                ["originCol"] = 5,
                ["callerName"] = "caller",
                ["callerUri"] = sourceUri,
                ["callerLine"] = 2,
                ["callerCol"] = 5,
                ["calleeName"] = "callee",
                ["calleeUri"] = sourceUri,
                ["calleeLine"] = 0,
                ["calleeCol"] = 5,
                ["includeSelfRecursion"] = true
            });

            var clangd = new ClangdNavigation(workspace.FullName, compDbPath, cacheRoot.FullName);
            await using var session = clangd.CreateSession(lsp.ExecutablePath);
            var files = new FileReader(new SourceAccess());
            var root = SourcePath.Create(workspace.FullName, workspace.FullName);
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;
            var provider = new ClangdCallHierarchyProvider(clangd, files);

            // 1. Official DB query (.cpp)
            var result = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 1, sourceText, stamp, sourceText.IndexOf("target", StringComparison.Ordinal),
                CancellationToken.None);
            Assert.That(result.Snapshot, Is.Not.Null);
            Assert.That(result.Snapshot!.EngineLabel, Is.EqualTo("clangd"));
            Assert.That(result.Snapshot.HasSelfRecursion, Is.True);
            Assert.That(result.Snapshot.Incoming.VisibleNodes, Has.Count.EqualTo(1));
            Assert.That(result.Snapshot.Outgoing.VisibleNodes, Has.Count.EqualTo(1));

            // 2. .c file exercises ResolveCppLanguageId("c")
            var cSp = SourcePath.Create(cPath, workspace.FullName);
            var cStamp = (await files.CheckStampAsync(cSp, CancellationToken.None)).Value;
            var cResult = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, cSp, 1, "void helper(void) {}\n", cStamp, 5, CancellationToken.None);
            Assert.That(cResult.Snapshot, Is.Not.Null);

            // 3. QueryFromItemAsync direct + generation mismatch + LspRequestException retry + file modified
            var originNode = result.Snapshot.Origin;
            var direct = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(direct.Snapshot, Is.Not.Null);

            var genMismatch = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration + 10, CancellationToken.None);
            Assert.That(genMismatch.Snapshot, Is.Not.Null);

            await lsp.UpdateConfigAsync(new()
            {
                ["sendClangdReady"] = true,
                ["originName"] = "target",
                ["originLine"] = 1,
                ["originCol"] = 5,
                ["callerUri"] = sourceUri,
                ["calleeUri"] = sourceUri,
                ["failIncomingOnce"] = true
            });
            var retried = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(retried.Snapshot, Is.Not.Null);

            // 4. Empty, ambiguous, oversized
            await lsp.UpdateConfigAsync(new() { ["prepareMode"] = "empty" });
            var empty = await provider.QueryFromPositionAsync(session, root, DefaultPolicy, sp, 2, sourceText, stamp, 22, CancellationToken.None);
            Assert.That(empty.Status, Is.EqualTo(CallHierarchyCompletionKind.Empty));

            await lsp.UpdateConfigAsync(new() { ["prepareMode"] = "ambiguous" });
            var ambiguous = await provider.QueryFromPositionAsync(session, root, DefaultPolicy, sp, 3, sourceText, stamp, 22, CancellationToken.None);
            Assert.That(ambiguous.Status, Is.EqualTo(CallHierarchyCompletionKind.Partial));

            await lsp.UpdateConfigAsync(new() { ["prepareMode"] = "normal", ["oversizedIncoming"] = true });
            var oversized = await provider.QueryFromPositionAsync(session, root, DefaultPolicy, sp, 4, sourceText, stamp, 22, CancellationToken.None);
            Assert.That(oversized.Status, Is.EqualTo(CallHierarchyCompletionKind.ResponseTruncated));

            // 5. Deleted workspace file -> Failed
            File.Delete(sourcePath);
            var deleted = await provider.QueryFromItemAsync(
                session, root, DefaultPolicy, originNode, session.SessionGeneration, CancellationToken.None);
            Assert.That(deleted.Status, Is.EqualTo(CallHierarchyCompletionKind.Failed));
        }
        finally
        {
            workspace.Delete(recursive: true);
            cacheRoot.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClangdProviderReportsUnsupportedWhenCapabilityMissing()
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-clangd-nocap-");
        var cacheRoot = Directory.CreateTempSubdirectory("codeview-clangd-nocap-cache-");
        try
        {
            var sourcePath = Path.Combine(workspace.FullName, "main.cpp");
            await File.WriteAllTextAsync(sourcePath, "int main() { return 0; }\n");
            using var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new() { ["callHierarchyProvider"] = false });

            var clangd = new ClangdNavigation(workspace.FullName, null, cacheRoot.FullName);
            await using var session = clangd.CreateSession(lsp.ExecutablePath);
            var files = new FileReader(new SourceAccess());
            var root = SourcePath.Create(workspace.FullName, workspace.FullName);
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;
            var provider = new ClangdCallHierarchyProvider(clangd, files);

            var result = await provider.QueryFromPositionAsync(
                session, root, DefaultPolicy, sp, 1, "int main() { return 0; }\n", stamp, 4, CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(CallHierarchyCompletionKind.Unsupported));
        }
        finally
        {
            workspace.Delete(recursive: true);
            cacheRoot.Delete(recursive: true);
        }
    }

    [TestCase(CallHierarchyCompletionKind.ResponseTruncated, CallHierarchyCompletionKind.Complete, false, CallHierarchyCompletionKind.ResponseTruncated)]
    [TestCase(CallHierarchyCompletionKind.Complete, CallHierarchyCompletionKind.ResponseTruncated, false, CallHierarchyCompletionKind.ResponseTruncated)]
    [TestCase(CallHierarchyCompletionKind.Complete, CallHierarchyCompletionKind.Complete, true, CallHierarchyCompletionKind.Partial)]
    [TestCase(CallHierarchyCompletionKind.DisplayCapped, CallHierarchyCompletionKind.Complete, false, CallHierarchyCompletionKind.DisplayCapped)]
    [TestCase(CallHierarchyCompletionKind.Complete, CallHierarchyCompletionKind.DisplayCapped, false, CallHierarchyCompletionKind.DisplayCapped)]
    [TestCase(CallHierarchyCompletionKind.Complete, CallHierarchyCompletionKind.Complete, false, CallHierarchyCompletionKind.Complete)]
    public void ResolveOverallCompletionFollowsSeverityPrecedence(
        CallHierarchyCompletionKind incoming,
        CallHierarchyCompletionKind outgoing,
        bool isPartial,
        CallHierarchyCompletionKind expected)
    {
        Assert.That(
            ClangdCallHierarchyProvider.ResolveOverallCompletion(incoming, outgoing, isPartial),
            Is.EqualTo(expected));
    }

    [Test]
    public async Task ClangdProviderWaitsForDelayedIndexReadyAndFallsBackOnTimeoutOrCancel()
    {
        var workspace = Directory.CreateTempSubdirectory("codeview-clangd-wait-");
        var cacheRoot = Directory.CreateTempSubdirectory("codeview-clangd-wait-cache-");
        try
        {
            var sourcePath = Path.Combine(workspace.FullName, "main.cpp");
            const string sourceText = "void callee() {}\nvoid target() { callee(); }\nvoid caller() { target(); }\n";
            await File.WriteAllTextAsync(sourcePath, sourceText);

            var canonicalRoot = LspFilePath.Resolve(workspace.FullName);
            var canonicalSource = LspFilePath.Resolve(sourcePath);
            var sourceUri = new Uri(canonicalSource).AbsoluteUri;
            var compDbPath = Path.Combine(workspace.FullName, "compile_commands.json");
            await File.WriteAllTextAsync(compDbPath, JsonSerializer.Serialize(new[]
            {
                new { directory = canonicalRoot, file = canonicalSource, arguments = new[] { "clang++", "-c", canonicalSource } }
            }));

            var files = new FileReader(new SourceAccess());
            var root = SourcePath.Create(workspace.FullName, workspace.FullName);
            var sp = SourcePath.Create(sourcePath, workspace.FullName);
            var stamp = (await files.CheckStampAsync(sp, CancellationToken.None)).Value;
            var offset = sourceText.IndexOf("target", StringComparison.Ordinal);

            // 1. Delayed backgroundIndexProgress end within budget -> Complete without ClangdIndexNotReady
            using (var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdReady"] = true,
                ["clangdReadyDelayMs"] = 150,
                ["originName"] = "target",
                ["originLine"] = 1,
                ["originCol"] = 5,
                ["callerName"] = "caller",
                ["callerUri"] = sourceUri,
                ["callerLine"] = 2,
                ["callerCol"] = 5,
                ["calleeName"] = "callee",
                ["calleeUri"] = sourceUri,
                ["calleeLine"] = 0,
                ["calleeCol"] = 5
            }))
            {
                var clangd = new ClangdNavigation(workspace.FullName, compDbPath, cacheRoot.FullName);
                await using var session = clangd.CreateSession(lsp.ExecutablePath);
                var provider = new ClangdCallHierarchyProvider(clangd, files, TimeSpan.FromSeconds(3));

                var result = await provider.QueryFromPositionAsync(
                    session, root, DefaultPolicy, sp, 1, sourceText, stamp, offset, CancellationToken.None);
                Assert.Multiple(() =>
                {
                    Assert.That(result.Status, Is.EqualTo(CallHierarchyCompletionKind.Complete));
                    Assert.That(result.Snapshot, Is.Not.Null);
                    Assert.That(result.Snapshot!.IsPartial, Is.False);
                    Assert.That(result.Notice, Is.Null);
                    Assert.That(clangd.IsIndexReady, Is.True);
                });
            }

            // 2. Index does not finish before wait budget -> Partial fallback while keeping Indexing active
            using (var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdBeginOnly"] = true,
                ["originName"] = "target",
                ["originLine"] = 1,
                ["originCol"] = 5,
                ["callerName"] = "caller",
                ["callerUri"] = sourceUri,
                ["callerLine"] = 2,
                ["callerCol"] = 5,
                ["calleeName"] = "callee",
                ["calleeUri"] = sourceUri,
                ["calleeLine"] = 0,
                ["calleeCol"] = 5
            }))
            {
                var clangd = new ClangdNavigation(workspace.FullName, compDbPath, cacheRoot.FullName);
                await using var session = clangd.CreateSession(lsp.ExecutablePath);
                var provider = new ClangdCallHierarchyProvider(clangd, files, TimeSpan.FromMilliseconds(150));

                var result = await provider.QueryFromPositionAsync(
                    session, root, DefaultPolicy, sp, 1, sourceText, stamp, offset, CancellationToken.None);
                Assert.Multiple(() =>
                {
                    Assert.That(result.Status, Is.EqualTo(CallHierarchyCompletionKind.Partial));
                    Assert.That(result.Notice, Is.EqualTo(UiStrings.ClangdIndexNotReady));
                    Assert.That(clangd.IsIndexing, Is.True);
                });
            }

            // 3. Cancellation while waiting aborts promptly
            using (var lsp = await FakeCallHierarchyLspFixture.CreateAsync(new()
            {
                ["sendClangdBeginOnly"] = true,
                ["originName"] = "target",
                ["originLine"] = 1,
                ["originCol"] = 5
            }))
            {
                var clangd = new ClangdNavigation(workspace.FullName, compDbPath, cacheRoot.FullName);
                await using var session = clangd.CreateSession(lsp.ExecutablePath);
                var provider = new ClangdCallHierarchyProvider(clangd, files, TimeSpan.FromSeconds(5));
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

                Assert.CatchAsync<OperationCanceledException>(async () =>
                    await provider.QueryFromPositionAsync(
                        session, root, DefaultPolicy, sp, 1, sourceText, stamp, offset, cts.Token));
            }
        }
        finally
        {
            workspace.Delete(recursive: true);
            cacheRoot.Delete(recursive: true);
        }
    }
}
