using System.Globalization;
using System.Xml.Linq;

namespace CodeView.Tests.Presentation;

internal sealed class MainWindowStatusBarTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test]
    public void MainWindowStatusBarKeepsUniformSingleRowMetrics()
    {
        var xamlPath = FindMainWindowXaml();
        var document = XDocument.Load(xamlPath);
        Assert.That(ValidateStatusBarLayout(document), Is.Empty);
    }

    [Test]
    public void ValidatorRejectsMissingMinHeightMismatchedFontSizeAndMissingMaxLines()
    {
        var invalid = XDocument.Parse("""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Border x:Name="StatusBar">
                    <Grid>
                        <TextBlock x:Name="ReadOnlyStatus" FontSize="11" />
                        <TextBlock x:Name="DocumentStatus" FontSize="12" />
                    </Grid>
                </Border>
            </Window>
            """);
        var errors = ValidateStatusBarLayout(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Some.Contains("MinHeight"));
            Assert.That(errors, Has.Some.Contains("FontSize"));
            Assert.That(errors, Has.Some.Contains("MaxLines"));
        });
    }

    [Test]
    public void ValidatorRejectsMissingFontSizeOnBothStatusLabels()
    {
        var missingFontSize = XDocument.Parse("""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Border x:Name="StatusBar">
                    <Grid MinHeight="24">
                        <TextBlock x:Name="ReadOnlyStatus" />
                        <TextBlock x:Name="DocumentStatus" MaxLines="1" />
                    </Grid>
                </Border>
            </Window>
            """);
        Assert.That(ValidateStatusBarLayout(missingFontSize), Has.Some.Contains("FontSize"));
    }

    [TestCase(23.9, false)]
    [TestCase(24.0, true)]
    public void ValidatorEnforcesMinimumRowHeightBoundary(double minHeight, bool expectedValid)
    {
        var document = XDocument.Parse($"""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Border x:Name="StatusBar">
                    <Grid MinHeight="{minHeight.ToString(CultureInfo.InvariantCulture)}">
                        <TextBlock x:Name="ReadOnlyStatus" FontSize="11" />
                        <TextBlock x:Name="DocumentStatus" FontSize="11" MaxLines="1" />
                    </Grid>
                </Border>
            </Window>
            """);
        Assert.That(ValidateStatusBarLayout(document).Count == 0, Is.EqualTo(expectedValid));
    }

    private static List<string> ValidateStatusBarLayout(XDocument document)
    {
        var errors = new List<string>();
        var statusBar = document.Descendants(AvaloniaNs + "Border")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "StatusBar");
        if (statusBar is null)
        {
            errors.Add("Missing StatusBar border.");
            return errors;
        }
        var grid = statusBar.Element(AvaloniaNs + "Grid");
        if (grid is null || !double.TryParse(grid.Attribute("MinHeight")?.Value, CultureInfo.InvariantCulture, out var minHeight) || minHeight < 24)
            errors.Add("StatusBar Grid must specify MinHeight >= 24.");

        var readOnly = grid?.Elements(AvaloniaNs + "TextBlock")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ReadOnlyStatus");
        var documentStatus = grid?.Elements(AvaloniaNs + "TextBlock")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "DocumentStatus");
        if (readOnly is null || documentStatus is null)
        {
            errors.Add("Missing ReadOnlyStatus or DocumentStatus.");
            return errors;
        }
        if (!TryParsePositiveDouble(readOnly.Attribute("FontSize")?.Value, out var readOnlyFontSize)
            || !TryParsePositiveDouble(documentStatus.Attribute("FontSize")?.Value, out var documentStatusFontSize)
            || readOnlyFontSize != documentStatusFontSize)
            errors.Add("ReadOnlyStatus and DocumentStatus must specify the same positive FontSize.");
        if (documentStatus.Attribute("MaxLines")?.Value != "1")
            errors.Add("DocumentStatus must keep MaxLines=1.");

        var gitBranchButton = grid?.Elements(AvaloniaNs + "Button")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitBranchButton");
        if (gitBranchButton is not null)
        {
            if (!TryParsePositiveDouble(gitBranchButton.Attribute("FontSize")?.Value, out var branchFont) || branchFont != readOnlyFontSize)
                errors.Add("GitBranchButton must match status FontSize.");
            if (!TryParsePositiveDouble(gitBranchButton.Attribute("MinHeight")?.Value, out var branchHeight) || branchHeight < 20)
                errors.Add("GitBranchButton must keep MinHeight >= 20.");
        }

        var gitBlameSummary = grid?.Elements(AvaloniaNs + "TextBlock")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitBlameSummary");
        if (gitBlameSummary is not null)
        {
            if (!TryParsePositiveDouble(gitBlameSummary.Attribute("FontSize")?.Value, out var blameFont) || blameFont != readOnlyFontSize)
                errors.Add("GitBlameSummary must match status FontSize.");
            if (gitBlameSummary.Attribute("MaxLines")?.Value != "1")
                errors.Add("GitBlameSummary must keep MaxLines=1.");
        }

        var gitBlameToggle = grid?.Elements(AvaloniaNs + "Button")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "GitBlameToggle");
        if (gitBlameToggle is not null)
        {
            if (!TryParsePositiveDouble(gitBlameToggle.Attribute("FontSize")?.Value, out var toggleFont) || toggleFont != readOnlyFontSize)
                errors.Add("GitBlameToggle must match status FontSize.");
            if (!TryParsePositiveDouble(gitBlameToggle.Attribute("MinHeight")?.Value, out var toggleHeight) || toggleHeight < 20)
                errors.Add("GitBlameToggle must keep MinHeight >= 20.");
            if (gitBlameToggle.Attribute("ToolTip.ShowOnDisabled")?.Value != "True")
                errors.Add("GitBlameToggle must set ToolTip.ShowOnDisabled=True.");
        }

        var semanticActivity = grid?.Descendants(AvaloniaNs + "TextBlock")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "SemanticActivityStatus");
        if (semanticActivity is not null)
        {
            if (!TryParsePositiveDouble(semanticActivity.Attribute("FontSize")?.Value, out var activityFont) || activityFont != readOnlyFontSize)
                errors.Add("SemanticActivityStatus must match status FontSize.");
            if (semanticActivity.Attribute("MaxLines")?.Value != "1")
                errors.Add("SemanticActivityStatus must keep MaxLines=1.");
        }
        return errors;
    }

    private static bool TryParsePositiveDouble(string? value, out double parsed) =>
        double.TryParse(value, CultureInfo.InvariantCulture, out parsed) && parsed > 0;

    private static string FindMainWindowXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "Presentation", "MainWindow.axaml");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate src/codeView/Presentation/MainWindow.axaml");
    }
}
