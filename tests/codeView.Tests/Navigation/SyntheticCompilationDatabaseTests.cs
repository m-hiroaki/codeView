using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Navigation;

namespace CodeView.Tests.Navigation;

public sealed class SyntheticCompilationDatabaseTests
{
    private string _root = null!;
    private string _cacheRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-synth-" + Guid.NewGuid().ToString("N"));
        _cacheRoot = Path.Combine(_root, "cache");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_cacheRoot);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SystemToolchainProbe EmptyProbe() =>
        new(
            directoryExists: _ => false,
            fileExists: _ => false,
            getEnvironmentVariable: _ => null,
            runProcess: (_, _, _) => null,
            isMacOs: false,
            isWindows: false);

    // SCC-01: Priority order, FindEffectiveDatabase, Description hides cache path, auto-promotion to official DB.
    [Test]
    public async Task OfficialDatabaseTakesPrecedenceAndTriggersAutoPromotionOnRefresh()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "scc01")).FullName;
        var src = Path.Combine(workspace, "main.cpp");
        await File.WriteAllTextAsync(src, "int main() { return 0; }");

        var store = new SyntheticDatabaseStore(_cacheRoot);
        var generator = new SyntheticCompilationDatabaseGenerator(new DirectoryReader(new SourceAccess()), store, EmptyProbe());
        var generated = await generator.GenerateAsync(
            SourcePath.Create(workspace, workspace),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            ct: CancellationToken.None);

        Assert.That(generated.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(generated.DatabasePath, Is.Not.Null);
        Assert.That(generated.Metadata, Is.Not.Null);

        // FindEffectiveDatabase returns synthetic when official is absent.
        Assert.That(ClangdCompilationDatabase.FindOfficialDatabase(workspace, null), Is.Null);
        Assert.That(ClangdCompilationDatabase.FindEffectiveDatabase(workspace, null, generated.DatabasePath)?.FullName, Is.EqualTo(generated.DatabasePath));

        var db = new ClangdCompilationDatabase(workspace, null, _cacheRoot, generated.DatabasePath, generated.Metadata);
        await db.RefreshAsync(CancellationToken.None);
        Assert.That(db.Origin, Is.EqualTo(ClangdDatabaseOrigin.Synthetic));
        Assert.That(db.PromotedToOfficial, Is.False);
        Assert.That(db.IsComplete, Is.True);
        Assert.That(db.Description, Does.StartWith("clangd（推定設定："));
        Assert.That(db.Description, Does.Not.Contain("cache"));
        Assert.That(db.Description, Does.Not.Contain(".."));

        // Now place an official compile_commands.json and refresh -> auto-promotion.
        var officialPath = Path.Combine(workspace, "compile_commands.json");
        await File.WriteAllTextAsync(officialPath,
            $$"""[{"directory":{{JsonSerializer.Serialize(workspace)}},"file":"main.cpp","arguments":["clang++","-c","main.cpp"]}]""");

        await db.RefreshAsync(CancellationToken.None);
        Assert.That(db.Origin, Is.EqualTo(ClangdDatabaseOrigin.Official));
        Assert.That(db.PromotedToOfficial, Is.True);
        Assert.That(db.Description, Is.EqualTo("compile_commands.json"));

        // Re-running generator when official exists returns PromotedToOfficial without regenerating.
        var second = await generator.GenerateAsync(
            SourcePath.Create(workspace, workspace),
            new ExclusionPolicy([]),
            contentEpoch: 2,
            ct: CancellationToken.None);
        Assert.That(second.PromotedToOfficial, Is.True);
    }

    // SCC-03: c_cpp_properties.json (JSONC, trailing commas, /**) and compile_flags.txt (nearest ancestor + relative -I).
    [Test]
    public void ParsesVsCodeCppPropertiesJsoncAndSubfolderCompileFlags()
    {
        var wsVsc = Directory.CreateDirectory(Path.Combine(_root, "scc03_vsc")).FullName;
        var incRoot = Directory.CreateDirectory(Path.Combine(wsVsc, "include")).FullName;
        var incSub = Directory.CreateDirectory(Path.Combine(incRoot, "sub")).FullName;
        Directory.CreateDirectory(Path.Combine(wsVsc, ".vscode"));
        File.WriteAllText(Path.Combine(wsVsc, ".vscode", "c_cpp_properties.json"), """
            {
              // JSONC comment
              "configurations": [
                {
                  "name": "Mac",
                  "includePath": ["${workspaceFolder}/include/**",],
                  "defines": ["VSC_MAC=1",],
                  "cppStandard": "c++20",
                  "cStandard": "c11",
                },
                {
                  "name": "Win32",
                  "includePath": ["${workspaceFolder}/include"],
                  "defines": ["VSC_WIN=1"],
                }
              ],
              "version": 4,
            }
            """);

        var canonicalVsc = LspFilePath.Resolve(wsVsc);
        var vscResult = VsCodeCppPropertiesParser.TryParse(
            canonicalVsc,
            SyntheticExclusionPolicy.CreateComposite(new ExclusionPolicy([])),
            isMacOs: true,
            isWindows: false,
            ct: CancellationToken.None);
        Assert.That(vscResult, Is.Not.Null);
        Assert.That(vscResult!.IncludeDirectories, Does.Contain(LspFilePath.Resolve(incRoot)));
        Assert.That(vscResult.IncludeDirectories, Does.Contain(LspFilePath.Resolve(incSub)));
        Assert.That(vscResult.Defines, Does.Contain("VSC_MAC=1"));

        // compile_flags.txt nearest ancestor
        var wsFlags = Directory.CreateDirectory(Path.Combine(_root, "scc03_flags")).FullName;
        var compA = Directory.CreateDirectory(Path.Combine(wsFlags, "compA")).FullName;
        var compAInc = Directory.CreateDirectory(Path.Combine(compA, "hdrs")).FullName;
        var compASrc = Path.Combine(compA, "a.cpp");
        File.WriteAllText(compASrc, "int a() { return 1; }");
        File.WriteAllText(Path.Combine(wsFlags, "compile_flags.txt"), "# root comment\n-DROOT_FLAG=1\n");
        File.WriteAllText(Path.Combine(compA, "compile_flags.txt"), "# compA comment\n-I\nhdrs\n-DCOMP_A=1\n");

        var canonicalFlags = LspFilePath.Resolve(wsFlags);
        var parsedFlags = CompileFlagsParser.Discover(
            new DirectoryReader(new SourceAccess()),
            SourcePath.Create(wsFlags, wsFlags),
            canonicalFlags,
            SyntheticExclusionPolicy.CreateComposite(new ExclusionPolicy([])),
            CancellationToken.None);
        Assert.That(parsedFlags, Is.Not.Null);

        var applied = parsedFlags!.FindNearestForFile(LspFilePath.Resolve(compASrc));
        Assert.That(applied, Is.Not.Null);
        Assert.That(applied!.Flags, Does.Contain("-DCOMP_A=1"));
        Assert.That(applied.Flags, Does.Contain("-I"));
        Assert.That(applied.Flags, Does.Contain(LspFilePath.Resolve(compAInc)));
        Assert.That(applied.Flags, Does.Not.Contain("-DROOT_FLAG=1"));
    }

    // SCC-04: #include inference reads only first 200 lines, skips build/obj, and resolves local headers.
    [Test]
    public void IncludePathInferrerReadsOnlyFirst200LinesAndExcludesBuildArtifacts()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "scc04")).FullName;
        var srcDir = Directory.CreateDirectory(Path.Combine(workspace, "src")).FullName;
        var incDir = Directory.CreateDirectory(Path.Combine(workspace, "third_party", "mylib")).FullName;
        var buildDir = Directory.CreateDirectory(Path.Combine(workspace, "obj")).FullName;

        File.WriteAllText(Path.Combine(incDir, "foo.h"), "int foo();");
        File.WriteAllText(Path.Combine(incDir, "late.h"), "int late();");
        File.WriteAllText(Path.Combine(buildDir, "generated.cpp"), "#include \"foo.h\"\n");

        var lines = new List<string>
        {
            "#include \"foo.h\"",
            "#include \"missing_local.h\"",
            "#include <vector>"
        };
        for (var i = 0; i < 210; i++)
            lines.Add("// filler line");
        lines.Add("#include \"late.h\"");
        File.WriteAllLines(Path.Combine(srcDir, "app.cpp"), lines);

        var canonicalRoot = LspFilePath.Resolve(workspace);
        var inferred = IncludePathInferrer.Infer(
            new DirectoryReader(new SourceAccess()),
            SourcePath.Create(workspace, workspace),
            canonicalRoot,
            SyntheticExclusionPolicy.CreateComposite(new ExclusionPolicy([])),
            existingIncludeDirectories: [],
            ct: CancellationToken.None);

        Assert.That(inferred.InferredIncludeDirectories, Does.Contain(LspFilePath.Resolve(incDir)));
        Assert.That(inferred.SourceFiles, Does.Not.Contain(LspFilePath.Resolve(Path.Combine(buildDir, "generated.cpp"))));
        // missing_local.h is counted; <vector> is system include so not counted; late.h is after line 200 so ignored.
        Assert.That(inferred.UnresolvedLocalIncludeCount, Is.EqualTo(1));
    }

    // SCC-05: C vs C++ separation and header-only project (-x c++-header, real headers only, IsComplete == true).
    [Test]
    public async Task SeparatesCAndCppStandardsAndSupportsHeaderOnlyProjects()
    {
        // C and C++ separation
        var wsMixed = Directory.CreateDirectory(Path.Combine(_root, "scc05_mixed")).FullName;
        var cFile = Path.Combine(wsMixed, "legacy.c");
        var cppFile = Path.Combine(wsMixed, "modern.cpp");
        await File.WriteAllTextAsync(cFile, "int c_fn(void) { return 0; }");
        await File.WriteAllTextAsync(cppFile, "int cpp_fn() { return 0; }");

        var store = new SyntheticDatabaseStore(_cacheRoot);
        var generator = new SyntheticCompilationDatabaseGenerator(new DirectoryReader(new SourceAccess()), store, EmptyProbe());
        var mixedResult = await generator.GenerateAsync(
            SourcePath.Create(wsMixed, wsMixed),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            ct: CancellationToken.None);
        Assert.That(mixedResult.Status, Is.EqualTo(OperationStatus.Success));

        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(mixedResult.DatabasePath!)))
        {
            var entries = doc.RootElement.EnumerateArray().ToList();
            Assert.That(entries, Has.Count.EqualTo(2));
            var cArgs = entries.Single(e => e.GetProperty("file").GetString() == LspFilePath.Resolve(cFile))
                .GetProperty("arguments").EnumerateArray().Select(a => a.GetString()).ToList();
            var cppArgs = entries.Single(e => e.GetProperty("file").GetString() == LspFilePath.Resolve(cppFile))
                .GetProperty("arguments").EnumerateArray().Select(a => a.GetString()).ToList();

            Assert.That(cArgs[0], Is.EqualTo("clang"));
            Assert.That(cArgs, Does.Contain("-std=c11"));
            Assert.That(cppArgs[0], Is.EqualTo("clang++"));
            Assert.That(cppArgs, Does.Contain("-std=c++17"));
        }

        // Header-only project
        var wsHeaderOnly = Directory.CreateDirectory(Path.Combine(_root, "scc05_hdr")).FullName;
        var hdr = Path.Combine(wsHeaderOnly, "math_utils.hpp");
        await File.WriteAllTextAsync(hdr, "inline int add(int a, int b) { return a + b; }");

        var hdrResult = await generator.GenerateAsync(
            SourcePath.Create(wsHeaderOnly, wsHeaderOnly),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            ct: CancellationToken.None);
        Assert.That(hdrResult.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(hdrResult.Metadata!.IsHeaderOnly, Is.True);

        var db = new ClangdCompilationDatabase(wsHeaderOnly, null, _cacheRoot, hdrResult.DatabasePath, hdrResult.Metadata);
        await db.RefreshAsync(CancellationToken.None);
        Assert.That(db.IsComplete, Is.True);
        Assert.That(db.HasCommand(LspFilePath.Resolve(hdr)), Is.True);

        using var hdrDoc = JsonDocument.Parse(await File.ReadAllTextAsync(hdrResult.DatabasePath!));
        var hdrArgs = hdrDoc.RootElement.EnumerateArray().Single().GetProperty("arguments").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.That(hdrArgs, Does.Contain("-x"));
        Assert.That(hdrArgs, Does.Contain("c++-header"));
    }

    // SCC-06: macOS known SDK path avoids xcrun stub; Windows INCLUDE + MSVC flag.
    [Test]
    public void SystemToolchainProbeAvoidsMacOsXcrunWhenKnownSdkExistsAndDetectsWindowsInclude()
    {
        var xcrunInvocations = 0;
        var macProbe = new SystemToolchainProbe(
            directoryExists: path => path == "/Library/Developer/CommandLineTools/SDKs/MacOSX.sdk",
            fileExists: _ => false,
            getEnvironmentVariable: _ => null,
            runProcess: (_, _, _) => { xcrunInvocations++; return "/should/not/run"; },
            isMacOs: true,
            isWindows: false);

        var macResult = macProbe.Probe(forceRefresh: true, useProcessCache: false);
        Assert.That(xcrunInvocations, Is.EqualTo(0));
        Assert.That(macResult.SystemIncludeFlags, Is.EqualTo(new[] { "-isysroot", "/Library/Developer/CommandLineTools/SDKs/MacOSX.sdk" }));

        var winInc = Path.Combine(_root, "MSVC", "include");
        Directory.CreateDirectory(winInc);
        var winProbe = new SystemToolchainProbe(
            directoryExists: path => string.Equals(path, winInc, StringComparison.OrdinalIgnoreCase),
            fileExists: _ => false,
            getEnvironmentVariable: name => name == "INCLUDE" ? winInc : null,
            runProcess: (_, _, _) => null,
            isMacOs: false,
            isWindows: true);

        var winResult = winProbe.Probe(forceRefresh: true, useProcessCache: false);
        Assert.That(winResult.IsMsvcEnvironment, Is.True);
        Assert.That(winResult.SystemIncludeFlags, Is.EqualTo(new[] { "-isystem", winInc }));
    }

    // SCC-07: Persistence separation, workspace read-only guarantee, corrupted metadata safe fallback.
    [Test]
    public async Task StoreIsolatesNamespaceNeverWritesToWorkspaceAndHandlesCorruptMetadataSafely()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "scc07")).FullName;
        var src = Path.Combine(workspace, "a.cpp");
        await File.WriteAllTextAsync(src, "int a() { return 0; }");

        var store = new SyntheticDatabaseStore(_cacheRoot);
        var generator = new SyntheticCompilationDatabaseGenerator(new DirectoryReader(new SourceAccess()), store, EmptyProbe());
        var result = await generator.GenerateAsync(
            SourcePath.Create(workspace, workspace),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            ct: CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        // Workspace contains ONLY a.cpp (read-only guarantee).
        Assert.That(Directory.GetFileSystemEntries(workspace), Is.EqualTo(new[] { src }));

        // Namespace is under cacheRoot/synthetic/<hash>/
        var canonicalRoot = LspFilePath.Resolve(workspace);
        var metaPath = store.GetMetadataPath(canonicalRoot);
        Assert.That(metaPath, Does.Contain(Path.Combine(_cacheRoot, "synthetic")));
        Assert.That(File.Exists(metaPath), Is.True);

        var loaded = store.Load(canonicalRoot);
        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.Enabled, Is.True);

        // Corrupt metadata safely returns null without throwing.
        await File.WriteAllTextAsync(metaPath, "{ corrupt json");
        Assert.That(store.Load(canonicalRoot), Is.Null);
    }

    [Test]
    public async Task CompileFlagsTxtPassesKnownIncludesWithoutSpuriousHybridPromotion()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "cf_known")).FullName;
        var incDir = Directory.CreateDirectory(Path.Combine(workspace, "inc")).FullName;
        await File.WriteAllTextAsync(Path.Combine(incDir, "mylib.h"), "int mylib();");
        await File.WriteAllTextAsync(Path.Combine(workspace, "compile_flags.txt"), "-Iinc\n-std=c++20\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "main.cpp"), "#include \"mylib.h\"\nint main() { return mylib(); }\n");

        var store = new SyntheticDatabaseStore(_cacheRoot);
        var generator = new SyntheticCompilationDatabaseGenerator(new DirectoryReader(new SourceAccess()), store, EmptyProbe());
        var result = await generator.GenerateAsync(
            SourcePath.Create(workspace, workspace),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            ct: CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        Assert.That(result.Metadata!.SourceKind, Is.EqualTo(SyntheticSourceKind.CompileFlagsTxt));
        Assert.That(result.Metadata.UnresolvedIncludeCount, Is.EqualTo(0));
    }

    [Test]
    public async Task VcxprojWithMsvcProbeEmitsClangClCompatibleFlags()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "msvc_cl")).FullName;
        var src = Path.Combine(workspace, "app.cpp");
        var forced = Path.Combine(workspace, "pch.h");
        await File.WriteAllTextAsync(src, "int main() { return 0; }");
        await File.WriteAllTextAsync(forced, "#pragma once\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "App.vcxproj"), """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemDefinitionGroup Condition="'$(Configuration)|$(Platform)'=='Debug|x64'">
                <ClCompile>
                  <LanguageStandard>stdcpp20</LanguageStandard>
                  <ForcedIncludeFiles>pch.h</ForcedIncludeFiles>
                </ClCompile>
              </ItemDefinitionGroup>
              <ItemGroup>
                <ClCompile Include="app.cpp" />
              </ItemGroup>
            </Project>
            """);

        var winInc = Directory.CreateDirectory(Path.Combine(_root, "MSVC_Tool", "include")).FullName;
        var msvcProbe = new SystemToolchainProbe(
            directoryExists: path => string.Equals(path, winInc, StringComparison.OrdinalIgnoreCase),
            fileExists: _ => false,
            getEnvironmentVariable: name => name == "INCLUDE" ? winInc : null,
            runProcess: (_, _, _) => null,
            isMacOs: false,
            isWindows: true);

        var store = new SyntheticDatabaseStore(_cacheRoot);
        var generator = new SyntheticCompilationDatabaseGenerator(new DirectoryReader(new SourceAccess()), store, msvcProbe);
        var result = await generator.GenerateAsync(
            SourcePath.Create(workspace, workspace),
            new ExclusionPolicy([]),
            contentEpoch: 1,
            forceToolchainRefresh: true,
            ct: CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Success));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(result.DatabasePath!));
        var args = doc.RootElement.EnumerateArray().Single()
            .GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!).ToList();

        Assert.That(args[0], Is.EqualTo("clang-cl"));
        Assert.That(args, Does.Contain("--driver-mode=cl"));
        Assert.That(args, Does.Contain("/std:c++20"));
        Assert.That(args, Does.Not.Contain("-std=c++20"));
        Assert.That(args, Does.Contain("/FI"));
        Assert.That(args, Does.Not.Contain("-include"));
        Assert.That(args, Does.Contain("/imsvc"));
        Assert.That(args, Does.Not.Contain("-isystem"));
    }
}
