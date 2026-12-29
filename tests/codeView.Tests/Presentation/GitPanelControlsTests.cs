using System.Xml.Linq;

namespace CodeView.Tests.Presentation;

public sealed class GitPanelControlsTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace VmNs = "using:CodeView.Presentation";

    [Test]
    public void GitHistoryPanelControlXamlPreservesDataTypeNamesAccessibilityAndResources()
    {
        var doc = XDocument.Load(FindPresentationFile("GitHistoryPanelControl.axaml"));
        var root = doc.Root!;
        var names = GetElementNames(doc);
        var xml = File.ReadAllText(FindPresentationFile("GitHistoryPanelControl.axaml"));

        Assert.Multiple(() =>
        {
            Assert.That((string?)root.Attribute(XamlNs + "Class"), Is.EqualTo("CodeView.Presentation.GitHistoryPanelControl"));
            Assert.That((string?)root.Attribute(XamlNs + "DataType"), Is.EqualTo("vm:GitHistoryPanelViewModel"));
            Assert.That(names, Is.SupersetOf(new[]
            {
                "RefreshGitHistoryButton",
                "HideGitHistoryButton",
                "GitHistoryScopeFileButton",
                "GitHistoryScopeWorkspaceButton",
                "GitHistorySplitGrid",
                "RetryGitHistoryButton",
                "GitHistoryCommitList",
                "GitHistoryLoadMoreButton",
                "GitHistoryHeightSplitter",
                "GitHistoryFilesList",
                "GitHistoryFilesContextMenu",
                "GitHistoryOpenFileMenuItem"
            }));
            Assert.That(xml, Does.Contain("AutomationProperties.Name=\"{resources:UiText GitHistoryAccessibleName}\""));
            Assert.That(xml, Does.Contain("AutomationProperties.Name=\"{resources:UiText GitHistoryResizeSplitter}\""));
            Assert.That(xml, Does.Contain("{DynamicResource PanelBackground}"));
            Assert.That(xml, Does.Contain("{DynamicResource ReadingForeground}"));
            Assert.That(xml, Does.Contain("{DynamicResource MutedForeground}"));
            Assert.That(xml, Does.Not.Contain("GitHistoryPanel."));
        });
    }

    [Test]
    public void GitBranchSwitcherControlXamlPreservesDataTypeNamesAccessibilityAndResources()
    {
        var doc = XDocument.Load(FindPresentationFile("GitBranchSwitcherControl.axaml"));
        var root = doc.Root!;
        var names = GetElementNames(doc);
        var xml = File.ReadAllText(FindPresentationFile("GitBranchSwitcherControl.axaml"));

        Assert.Multiple(() =>
        {
            Assert.That((string?)root.Attribute(XamlNs + "Class"), Is.EqualTo("CodeView.Presentation.GitBranchSwitcherControl"));
            Assert.That((string?)root.Attribute(XamlNs + "DataType"), Is.EqualTo("vm:GitBranchSwitcherViewModel"));
            Assert.That(names, Is.SupersetOf(new[]
            {
                "GitBranchSwitcherPopup",
                "GitBranchFilterInput",
                "GitBranchPopupRefreshButton",
                "GitBranchTruncatedNoticeText",
                "GitBranchSwitcherStatusText",
                "GitBranchList"
            }));
            Assert.That(xml, Does.Contain("AutomationProperties.Name=\"{resources:UiText GitBranchFilterPlaceholder}\""));
            Assert.That(xml, Does.Contain("AutomationProperties.Name=\"{resources:UiText GitBranchRefreshTooltip}\""));
            Assert.That(xml, Does.Contain("VerticalContentAlignment=\"Center\""));
            Assert.That(xml, Does.Contain("{DynamicResource PanelBackground}"));
            Assert.That(xml, Does.Contain("{DynamicResource GitBranchPopupCurrentBackground}"));
            Assert.That(xml, Does.Not.Contain("Grid.current"));
            Assert.That(xml, Does.Not.Contain("BranchSwitcher."));
        });
    }

    [Test]
    public void MainWindowWiresExtractedGitControlsAndRemovesMovedCodeBehind()
    {
        var mainDoc = XDocument.Load(FindPresentationFile("MainWindow.axaml"));
        var historyHost = mainDoc.Descendants(VmNs + "GitHistoryPanelControl")
            .SingleOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitHistoryPane");
        var switcherHost = mainDoc.Descendants(VmNs + "GitBranchSwitcherControl")
            .SingleOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitBranchSwitcher");

        var mainHistoryCs = File.ReadAllText(FindPresentationFile("MainWindow.GitHistory.cs"));
        var mainBranchCs = File.ReadAllText(FindPresentationFile("MainWindow.GitBranchSwitch.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(historyHost?.Attribute("DataContext")?.Value, Is.EqualTo("{Binding GitHistoryPanel}"));
            Assert.That(historyHost?.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsVisible}"));
            Assert.That(switcherHost?.Attribute("DataContext")?.Value, Is.EqualTo("{Binding BranchSwitcher}"));

            Assert.That(mainHistoryCs, Does.Not.Contain("_savedGitHistoryCommitsHeight"));
            Assert.That(mainHistoryCs, Does.Not.Contain("FindGitCommitRow"));
            Assert.That(mainHistoryCs, Does.Not.Contain("FindGitHistoryFileRow"));
            Assert.That(mainBranchCs, Does.Not.Contain("FindTappedBranchRow"));
            Assert.That(mainBranchCs, Does.Not.Contain("new Window"));
        });
    }

    private static HashSet<string> GetElementNames(XDocument doc) =>
        doc.Descendants()
            .Select(e => (string?)e.Attribute(XamlNs + "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.Ordinal);

    private static string FindPresentationFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "Presentation", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate src/codeView/Presentation/{fileName}");
    }
}
