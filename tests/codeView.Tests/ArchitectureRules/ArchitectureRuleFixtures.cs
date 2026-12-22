// チェッカー自身の正常系・禁止系・境界値テスト用フィクスチャ型。
// Release ビルドで参照が最適化消去されないよう、フィールド・引数・戻り値として明示的に使用する。

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts
{
    public sealed class AllowedContractSample
    {
        // コメント内の禁止語は誤検出しないこと:
        // using CodeView.Presentation;
        // Avalonia.Controls.Window MainWindow MainWindowViewModel
        /* CodeView.Operations.AppOperations */
        public string Description { get; } = "CodeView.Presentation / Avalonia.Controls / MainWindow / MainWindowViewModel";
    }

    // 部分一致する型名が誤検出されないことの境界検証
    public sealed class MainWindowTitle
    {
        public string Value { get; } = "codeView";
    }

    public sealed class PresentationMode
    {
        public bool IsCompact { get; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Diagnostics
{
    public sealed class AllowedDiagnosticsSample
    {
        public string Write(string category, string message) => $"{category}:{message}";
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Diagnostics;

    public sealed class AllowedFilesSample
    {
        public AllowedContractSample Read(MainWindowTitle title, PresentationMode mode, AllowedDiagnosticsSample? log = null) =>
            new();
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Git
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;

    public sealed class AllowedGitSample
    {
        public AllowedContractSample Status() => new();
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources
{
    public sealed class AllowedResourceSample
    {
        public string Text { get; } = "ok";
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Documents
{
    using AvaloniaEdit.Document;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources;

    // AvaloniaEdit は Documents で許可され、Avalonia UI 違反として誤検出されないこと
    public sealed class AllowedDocumentsSample
    {
        public TextDocument CreateDocument(AllowedContractSample contract, AllowedResourceSample resource) =>
            new(contract.Description + resource.Text);
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Search
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Documents;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files;

    public sealed class AllowedSearchSample
    {
        public AllowedDocumentsSample? Execute(AllowedContractSample contract, AllowedFilesSample files) =>
            files is not null && contract is not null ? new AllowedDocumentsSample() : null;
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Navigation
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Diagnostics;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Documents;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Search;

    public sealed class AllowedNavigationSample
    {
        public AllowedSearchSample? Resolve(
            AllowedContractSample contract,
            AllowedFilesSample files,
            AllowedDocumentsSample docs,
            AllowedResourceSample resource,
            AllowedDiagnosticsSample? log = null) =>
            contract is not null && files is not null && docs is not null && resource is not null
                ? new AllowedSearchSample()
                : null;
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Settings
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Navigation;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources;

    public sealed class AllowedSettingsSample
    {
        public AllowedNavigationSample? Load(
            AllowedContractSample contract,
            AllowedFilesSample files,
            AllowedResourceSample resource) =>
            contract is not null && files is not null && resource is not null
                ? new AllowedNavigationSample()
                : null;
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Operations
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Documents;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Git;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Navigation;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Search;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Settings;

    public sealed class AllowedOperationsSample
    {
        public AllowedGitSample? Coordinate(
            AllowedContractSample contract,
            AllowedDocumentsSample docs,
            AllowedFilesSample files,
            AllowedNavigationSample nav,
            AllowedResourceSample resource,
            AllowedSearchSample search,
            AllowedSettingsSample settings) =>
            contract is not null && docs is not null && files is not null && nav is not null
            && resource is not null && search is not null && settings is not null
                ? new AllowedGitSample()
                : null;
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Presentation
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Contracts;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Documents;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Files;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Git;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Navigation;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Operations;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Resources;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Search;
    using CodeView.Tests.ArchitectureRules.Fixtures.Allowed.Settings;

    // Presentation が表示接続のため Documents / Files / Navigation / Settings / Search / Git を直接利用する現状を許可
    public sealed class AllowedPresentationSample
    {
        public Control? Bind(
            AllowedContractSample contract,
            AllowedDocumentsSample docs,
            AllowedFilesSample files,
            AllowedGitSample git,
            AllowedNavigationSample nav,
            AllowedOperationsSample ops,
            AllowedResourceSample resource,
            AllowedSearchSample search,
            AllowedSettingsSample settings) =>
            contract is not null && docs is not null && files is not null && git is not null
            && nav is not null && ops is not null && resource is not null && search is not null && settings is not null
                ? new TextBlock()
                : null;
    }
}

// --- 以下、禁止依存を意図的に含むフィクスチャ（各ルールが確実に失敗することを検証する） ---

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation
{
    public sealed class MainWindow
    {
        public string Title { get; } = "forbidden";
    }

    public sealed class MainWindowViewModel
    {
        public string State { get; } = "forbidden";
    }

    public sealed class CustomPanelViewModel
    {
        public string Label { get; } = "forbidden";
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Operations
{
    public sealed class ForbiddenOperationsTarget
    {
        public int Epoch { get; } = 1;
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Contracts
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Operations;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class ContractsDependingOnForbiddenTargets
    {
        public MainWindow? Window { get; set; }
        public ForbiddenOperationsTarget? Operations { get; set; }
        public Control? UiControl { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Files
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class FilesDependingOnPresentation
    {
        public MainWindow? Window { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Search
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class SearchDependingOnPresentationAndAvalonia
    {
        public MainWindowViewModel? ViewModel { get; set; }
        public Control? UiControl { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Git
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class GitDependingOnPresentationAndAvalonia
    {
        public MainWindow? Window { get; set; }
        public Control? UiControl { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Documents
{
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Operations;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class DocumentsDependingOnOperationsAndUi
    {
        public ForbiddenOperationsTarget? Operations { get; set; }
        public MainWindow? Window { get; set; }
        public CustomPanelViewModel? PanelViewModel { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Navigation
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class NavigationDependingOnAvaloniaAndUi
    {
        public Control? UiControl { get; set; }
        public MainWindowViewModel? ViewModel { get; set; }
    }
}

namespace CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Diagnostics
{
    using Avalonia.Controls;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Operations;
    using CodeView.Tests.ArchitectureRules.Fixtures.Forbidden.Presentation;

    public sealed class DiagnosticsDependingOnForbiddenTargets
    {
        public ForbiddenOperationsTarget? Operations { get; set; }
        public MainWindow? Window { get; set; }
        public Control? UiControl { get; set; }
    }
}
