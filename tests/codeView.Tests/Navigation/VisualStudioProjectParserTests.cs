using CodeView.Contracts;
using CodeView.Files;
using CodeView.Navigation;

namespace CodeView.Tests.Navigation;

public sealed class VisualStudioProjectParserTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-vcxproj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void ParsesSubfolderSlnResolvesSolutionDirAndFiltersMissingOrOutOfRootFiles()
    {
        var workspace = Path.Combine(_root, "repo");
        var slnDir = Path.Combine(workspace, "projects");
        var appDir = Path.Combine(slnDir, "app");
        var incDir = Path.Combine(slnDir, "common", "include");
        var srcDir = Path.Combine(workspace, "src");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(incDir);
        Directory.CreateDirectory(srcDir);

        var mainCpp = Path.Combine(srcDir, "main.cpp");
        File.WriteAllText(mainCpp, "int main() { return 0; }");
        File.WriteAllText(Path.Combine(_root, "outside.cpp"), "int outside() { return 1; }");

        var slnPath = Path.Combine(slnDir, "suite.sln");
        File.WriteAllText(slnPath, """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "App", "app\App.vcxproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            """);

        var vcxprojPath = Path.Combine(appDir, "App.vcxproj");
        File.WriteAllText(vcxprojPath, """
            <?xml version="1.0" encoding="utf-8"?>
            <Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemDefinitionGroup Condition="'$(Configuration)|$(Platform)'=='Debug|x64'">
                <ClCompile>
                  <AdditionalIncludeDirectories>$(SolutionDir)common\include;$(ThirdPartyRoot)\inc;%(AdditionalIncludeDirectories)</AdditionalIncludeDirectories>
                  <PreprocessorDefinitions>APP_DEBUG=1;_DEBUG;%(PreprocessorDefinitions)</PreprocessorDefinitions>
                  <LanguageStandard>stdcpp20</LanguageStandard>
                </ClCompile>
              </ItemDefinitionGroup>
              <ItemGroup>
                <ClCompile Include="..\..\src\main.cpp" />
                <ClCompile Include="..\..\src\generated_missing.cpp" />
                <ClCompile Include="..\..\..\outside.cpp" />
              </ItemGroup>
            </Project>
            """);

        var canonicalRoot = LspFilePath.Resolve(workspace);
        var result = VisualStudioProjectParser.DiscoverAndParse(
            new DirectoryReader(new SourceAccess()),
            SourcePath.Create(workspace, workspace),
            canonicalRoot,
            SyntheticExclusionPolicy.CreateComposite(new ExclusionPolicy([])),
            CancellationToken.None);

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.HasUnexpandedVariables, Is.True);
        Assert.That(result.SkippedMissingFileCount, Is.EqualTo(1));
        Assert.That(result.SkippedOutOfRootCount, Is.EqualTo(1));
        Assert.That(result.Entries, Has.Count.EqualTo(1));

        var entry = result.Entries[0];
        Assert.That(entry.FileCanonicalPath, Is.EqualTo(LspFilePath.Resolve(mainCpp)));
        Assert.That(entry.IncludeDirectories, Does.Contain(LspFilePath.Resolve(incDir)));
        Assert.That(entry.Defines, Does.Contain("APP_DEBUG=1"));
        Assert.That(entry.CppStandard, Is.EqualTo("-std=c++20"));
    }

    [Test]
    public void DiscoversDistributedVcxprojWithoutSlnAndAppliesConfigFallbackAndDeduplication()
    {
        var workspace = Path.Combine(_root, "distributed");
        var coreDir = Path.Combine(workspace, "components", "core");
        var testDir = Path.Combine(workspace, "components", "core_tests");
        var coreInc = Path.Combine(coreDir, "inc");
        Directory.CreateDirectory(coreInc);
        Directory.CreateDirectory(testDir);

        var sharedCpp = Path.Combine(coreDir, "shared.cpp");
        File.WriteAllText(sharedCpp, "int shared_fn() { return 42; }");

        // Test project has MORE defines, but non-test project must win deduplication.
        File.WriteAllText(Path.Combine(testDir, "CoreTests.vcxproj"), """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemDefinitionGroup Condition="'$(Configuration)|$(Platform)'=='Debug|x64'">
                <ClCompile>
                  <PreprocessorDefinitions>FROM_TEST=1;EXTRA1;EXTRA2;EXTRA3</PreprocessorDefinitions>
                </ClCompile>
              </ItemDefinitionGroup>
              <ItemGroup>
                <ClCompile Include="..\core\shared.cpp" />
              </ItemGroup>
            </Project>
            """);

        // Non-test project only defines Release|x64 (tests config fallback: Debug|x64 -> any x64).
        File.WriteAllText(Path.Combine(coreDir, "Core.vcxproj"), """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemDefinitionGroup Condition="'$(Configuration)|$(Platform)'=='Release|Win32'">
                <ClCompile>
                  <PreprocessorDefinitions>WIN32_ONLY=1</PreprocessorDefinitions>
                </ClCompile>
              </ItemDefinitionGroup>
              <ItemDefinitionGroup Condition="'$(Configuration)|$(Platform)'=='Release|x64'">
                <ClCompile>
                  <AdditionalIncludeDirectories>inc</AdditionalIncludeDirectories>
                  <PreprocessorDefinitions>FROM_CORE_X64=1</PreprocessorDefinitions>
                  <LanguageStandard>stdcpp17</LanguageStandard>
                </ClCompile>
              </ItemDefinitionGroup>
              <ItemGroup>
                <ClCompile Include="shared.cpp" />
              </ItemGroup>
            </Project>
            """);

        var canonicalRoot = LspFilePath.Resolve(workspace);
        var result = VisualStudioProjectParser.DiscoverAndParse(
            new DirectoryReader(new SourceAccess()),
            SourcePath.Create(workspace, workspace),
            canonicalRoot,
            SyntheticExclusionPolicy.CreateComposite(new ExclusionPolicy([])),
            CancellationToken.None);

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Entries, Has.Count.EqualTo(1));
        var entry = result.Entries[0];
        Assert.That(entry.FileCanonicalPath, Is.EqualTo(LspFilePath.Resolve(sharedCpp)));
        Assert.That(entry.Defines, Does.Contain("FROM_CORE_X64=1"));
        Assert.That(entry.Defines, Does.Not.Contain("FROM_TEST=1"));
        Assert.That(entry.Defines, Does.Not.Contain("WIN32_ONLY=1"));
        Assert.That(entry.IncludeDirectories, Does.Contain(LspFilePath.Resolve(coreInc)));
    }
}
