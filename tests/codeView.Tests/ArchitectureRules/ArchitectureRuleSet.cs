using System.Text.RegularExpressions;
using ArchUnitNET.Fluent;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace CodeView.Tests.ArchitectureRules;

internal static class ArchitectureRuleSet
{
    public const string ProductRootNamespace = "CodeView";

    public static readonly string[] AllModules =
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
        "Presentation",
        "Resources",
    ];

    public static readonly IReadOnlyDictionary<string, string[]> AllowedInternalDependencies =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Contracts"] = [],
            ["Diagnostics"] = [],
            ["Files"] = ["Contracts", "Diagnostics"],
            ["Git"] = ["Contracts", "Diagnostics"],
            ["Documents"] = ["Contracts", "Diagnostics", "Resources"],
            ["Search"] = ["Contracts", "Diagnostics", "Files", "Documents"],
            ["Navigation"] = ["Contracts", "Diagnostics", "Files", "Search", "Documents", "Resources"],
            ["Settings"] = ["Contracts", "Diagnostics", "Files", "Navigation", "Resources"],
            ["Operations"] = ["Contracts", "Diagnostics", "Documents", "Files", "Git", "Navigation", "Resources", "Search", "Settings"],
            ["Presentation"] = ["Contracts", "Diagnostics", "Documents", "Files", "Git", "Navigation", "Operations", "Resources", "Search", "Settings"],
            ["Resources"] = [],
        };

    public static readonly string[] ModulesForbiddenAvaloniaUi =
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
        "Resources",
    ];

    public static readonly string[] ModulesForbiddenEditorLibraries =
    [
        "Contracts",
        "Diagnostics",
        "Files",
        "Git",
        "Search",
        "Navigation",
        "Settings",
        "Operations",
        "Resources",
    ];

    public static readonly string[] ModulesForbiddenPresentationGraphics =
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
        "Resources",
    ];

    public static readonly string[] ModulesForbiddenUiConcreteTypes =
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
        "Resources",
    ];

    public const string AvaloniaUiNamespacePattern = @"^Avalonia(\.|$)";
    public const string EditorLibrariesNamespacePattern = @"^(?:AvaloniaEdit|TextMateSharp)(\.|$)";
    public const string PresentationGraphicsNamespacePattern = @"^(?:MarkView|SkiaSharp|HarfBuzzSharp|Svg)(\.|$)";
    public const string UiConcreteTypeNamePattern = @"^(?:MainWindow|MainWindowViewModel|.*ViewModel)$";

    public static string ModuleNamespacePattern(string rootNamespace, string module) =>
        $"^{Regex.Escape(rootNamespace)}\\.{Regex.Escape(module)}(\\.|$)";

    public static string MultiModuleNamespacePattern(string rootNamespace, IEnumerable<string> modules)
    {
        var joined = string.Join("|", modules.Select(Regex.Escape));
        return $"^{Regex.Escape(rootNamespace)}\\.(?:{joined})(\\.|$)";
    }

    public static IArchRule CreateInternalDependencyRule(string rootNamespace, string sourceModule)
    {
        if (!AllowedInternalDependencies.TryGetValue(sourceModule, out var allowed))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceModule), sourceModule, "Unknown architecture module.");
        }

        var forbidden = AllModules
            .Where(module => !string.Equals(module, sourceModule, StringComparison.Ordinal)
                && !allowed.Contains(module, StringComparer.Ordinal))
            .ToArray();

        if (forbidden.Length == 0)
        {
            throw new InvalidOperationException($"Module '{sourceModule}' has no forbidden internal dependencies.");
        }

        return Types()
            .That()
            .ResideInNamespaceMatching(ModuleNamespacePattern(rootNamespace, sourceModule))
            .Should()
            .NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching(MultiModuleNamespacePattern(rootNamespace, forbidden))
            .Because($"{sourceModule} は許可された内部モジュール（{FormatList(allowed)}）以外へ依存してはならない（docs/architecture/architecture.md §3 / docs/architecture/architecture-map.md §1）");
    }

    public static IArchRule CreateForbiddenExternalNamespaceRule(
        string rootNamespace,
        string sourceModule,
        string forbiddenNamespacePattern,
        string libraryLabel) =>
        Types()
            .That()
            .ResideInNamespaceMatching(ModuleNamespacePattern(rootNamespace, sourceModule))
            .Should()
            .NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching(forbiddenNamespacePattern)
            .Because($"{sourceModule} は {libraryLabel} へ依存してはならない（docs/architecture/architecture.md §3.2 / §3.3）");

    public static IArchRule CreateForbiddenUiConcreteTypesRule(string rootNamespace, string sourceModule) =>
        Types()
            .That()
            .ResideInNamespaceMatching(ModuleNamespacePattern(rootNamespace, sourceModule))
            .Should()
            .NotDependOnAnyTypesThat()
            .HaveNameMatching(UiConcreteTypeNamePattern)
            .Because($"{sourceModule} は MainWindow / MainWindowViewModel などの画面具体型へ依存してはならない（docs/architecture/architecture.md §3.3）");

    private static string FormatList(string[] modules) =>
        modules.Length == 0 ? "なし" : string.Join(", ", modules);
}
