using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.NUnit;

namespace CodeView.Tests.ArchitectureRules;

public sealed partial class ArchitectureRulesTests
{
    private static readonly Architecture ProductArchitecture = new ArchLoader()
        .LoadAssemblies(typeof(App).Assembly)
        .Build();

    private static readonly Architecture TestFixtureArchitecture = new ArchLoader()
        .LoadAssemblies(typeof(ArchitectureRulesTests).Assembly)
        .Build();

    private const string AllowedFixtureRoot = "CodeView.Tests.ArchitectureRules.Fixtures.Allowed";
    private const string ForbiddenFixtureRoot = "CodeView.Tests.ArchitectureRules.Fixtures.Forbidden";

    private static readonly string[] InternalRuleModules =
    [
        "Contracts",
        "Diagnostics",
        "Files",
        "Git",
        "Documents",
        "Search",
        "Navigation",
        "Settings",
        "Operations",
    ];

    [TestCaseSource(nameof(InternalRuleModules))]
    public void ProductModuleShouldOnlyDependOnAllowedInternalModules(string sourceModule)
    {
        var rule = ArchitectureRuleSet.CreateInternalDependencyRule(
            ArchitectureRuleSet.ProductRootNamespace,
            sourceModule);

        rule.Check(ProductArchitecture);
    }

    [TestCaseSource(typeof(ArchitectureRuleSet), nameof(ArchitectureRuleSet.ModulesForbiddenAvaloniaUi))]
    public void ProductModuleShouldNotDependOnAvaloniaUi(string sourceModule)
    {
        var rule = ArchitectureRuleSet.CreateForbiddenExternalNamespaceRule(
            ArchitectureRuleSet.ProductRootNamespace,
            sourceModule,
            ArchitectureRuleSet.AvaloniaUiNamespacePattern,
            "Avalonia UI フレームワーク");

        rule.Check(ProductArchitecture);
    }

    [TestCaseSource(typeof(ArchitectureRuleSet), nameof(ArchitectureRuleSet.ModulesForbiddenEditorLibraries))]
    public void ProductModuleShouldNotDependOnEditorLibraries(string sourceModule)
    {
        var rule = ArchitectureRuleSet.CreateForbiddenExternalNamespaceRule(
            ArchitectureRuleSet.ProductRootNamespace,
            sourceModule,
            ArchitectureRuleSet.EditorLibrariesNamespacePattern,
            "AvaloniaEdit / TextMateSharp");

        rule.Check(ProductArchitecture);
    }

    [TestCaseSource(typeof(ArchitectureRuleSet), nameof(ArchitectureRuleSet.ModulesForbiddenPresentationGraphics))]
    public void ProductModuleShouldNotDependOnPresentationGraphicsLibraries(string sourceModule)
    {
        var rule = ArchitectureRuleSet.CreateForbiddenExternalNamespaceRule(
            ArchitectureRuleSet.ProductRootNamespace,
            sourceModule,
            ArchitectureRuleSet.PresentationGraphicsNamespacePattern,
            "MarkView / SkiaSharp / HarfBuzzSharp / Svg");

        rule.Check(ProductArchitecture);
    }

    [TestCaseSource(typeof(ArchitectureRuleSet), nameof(ArchitectureRuleSet.ModulesForbiddenUiConcreteTypes))]
    public void ProductModuleShouldNotDependOnUiConcreteTypes(string sourceModule)
    {
        var rule = ArchitectureRuleSet.CreateForbiddenUiConcreteTypesRule(
            ArchitectureRuleSet.ProductRootNamespace,
            sourceModule);

        rule.Check(ProductArchitecture);
    }

    [Test]
    public void ProductSourceFoldersShouldMatchDeclaredNamespaces()
    {
        var productRoot = Path.Combine(FindRepositoryRoot(), "src", "codeView");
        Assert.That(Directory.Exists(productRoot), Is.True, $"Product source directory not found: {productRoot}");

        var mismatches = new List<string>();
        foreach (var filePath in Directory.EnumerateFiles(productRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(productRoot, filePath);
            var segments = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(segment => string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var content = StripComments(File.ReadAllText(filePath));
            var matches = NamespaceDeclarationRegex().Matches(content);
            if (matches.Count == 0)
            {
                mismatches.Add($"{relativePath}: namespace 宣言が見つかりません");
                continue;
            }

            var expectedPrefix = segments.Length == 1
                ? ArchitectureRuleSet.ProductRootNamespace
                : $"{ArchitectureRuleSet.ProductRootNamespace}.{segments[0]}";

            foreach (Match match in matches)
            {
                var declared = match.Groups[1].Value;
                var isMatch = segments.Length == 1
                    ? string.Equals(declared, expectedPrefix, StringComparison.Ordinal)
                    : string.Equals(declared, expectedPrefix, StringComparison.Ordinal)
                        || declared.StartsWith(expectedPrefix + ".", StringComparison.Ordinal);

                if (!isMatch)
                {
                    mismatches.Add($"{relativePath}: 期待 '{expectedPrefix}' に対して '{declared}' が宣言されています");
                }
            }
        }

        Assert.That(mismatches, Is.Empty, string.Join(Environment.NewLine, mismatches));
    }

    [TestCaseSource(nameof(InternalRuleModules))]
    public void CheckerAllowsPermittedDependenciesAndBoundaryCases(string sourceModule)
    {
        var internalRule = ArchitectureRuleSet.CreateInternalDependencyRule(AllowedFixtureRoot, sourceModule);
        var avaloniaRule = ArchitectureRuleSet.CreateForbiddenExternalNamespaceRule(
            AllowedFixtureRoot,
            sourceModule,
            ArchitectureRuleSet.AvaloniaUiNamespacePattern,
            "Avalonia UI フレームワーク");
        var uiConcreteRule = ArchitectureRuleSet.CreateForbiddenUiConcreteTypesRule(AllowedFixtureRoot, sourceModule);

        internalRule.Check(TestFixtureArchitecture);
        avaloniaRule.Check(TestFixtureArchitecture);
        uiConcreteRule.Check(TestFixtureArchitecture);
    }

    [Test]
    public void CheckerDetectsForbiddenInternalDependencies()
    {
        foreach (var module in new[] { "Contracts", "Diagnostics", "Files", "Search", "Git", "Documents", "Navigation" })
        {
            var rule = ArchitectureRuleSet.CreateInternalDependencyRule(ForbiddenFixtureRoot, module);
            Assert.That(
                rule.HasNoViolations(TestFixtureArchitecture),
                Is.False,
                $"禁止内部依存を含むフィクスチャ '{module}' で違反が検出されませんでした。");
        }
    }

    [Test]
    public void CheckerDetectsForbiddenAvaloniaUiDependencies()
    {
        foreach (var module in new[] { "Contracts", "Diagnostics", "Search", "Git", "Navigation" })
        {
            var rule = ArchitectureRuleSet.CreateForbiddenExternalNamespaceRule(
                ForbiddenFixtureRoot,
                module,
                ArchitectureRuleSet.AvaloniaUiNamespacePattern,
                "Avalonia UI フレームワーク");

            Assert.That(
                rule.HasNoViolations(TestFixtureArchitecture),
                Is.False,
                $"Avalonia UI 依存を含むフィクスチャ '{module}' で違反が検出されませんでした。");
        }
    }

    [Test]
    public void CheckerDetectsForbiddenUiConcreteTypeDependencies()
    {
        foreach (var module in new[] { "Contracts", "Diagnostics", "Files", "Search", "Git", "Documents", "Navigation" })
        {
            var rule = ArchitectureRuleSet.CreateForbiddenUiConcreteTypesRule(ForbiddenFixtureRoot, module);
            Assert.That(
                rule.HasNoViolations(TestFixtureArchitecture),
                Is.False,
                $"画面具体型依存を含むフィクスチャ '{module}' で違反が検出されませんでした。");
        }
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "codeView.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Repository root containing 'codeView.slnx' was not found.");
    }

    private static string StripComments(string source)
    {
        var withoutBlockComments = BlockCommentRegex().Replace(source, " ");
        return LineCommentRegex().Replace(withoutBlockComments, string.Empty);
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex BlockCommentRegex();

    [GeneratedRegex(@"//[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex LineCommentRegex();

    [GeneratedRegex(@"\bnamespace\s+([A-Za-z_][A-Za-z0-9_.]*)", RegexOptions.CultureInvariant)]
    private static partial Regex NamespaceDeclarationRegex();
}
