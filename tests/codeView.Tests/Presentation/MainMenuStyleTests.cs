using System.Globalization;
using System.Xml.Linq;

namespace CodeView.Tests.Presentation;

internal sealed class MainMenuStyleTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const double ExpectedMenuFontSize = 12;

    [Test]
    public void MainWindowMenuAndSubmenuItemsMatchMenuBarFontSize()
    {
        var mainWindow = XDocument.Load(FindPresentationFile("MainWindow.axaml"));

        Assert.That(ValidateMainMenuFontSizes(mainWindow), Is.Empty);
    }

    [Test]
    public void ValidatorRejectsMissingMenuItemStyleMismatchAndLocalOverrides()
    {
        var missingMenuItemRule = BuildWindow("""
            <Style Selector="Menu#MainMenu &gt; MenuItem /template/ ContentPresenter#PART_HeaderPresenter">
                <Setter Property="FontSize" Value="12" />
                <Setter Property="FontWeight" Value="Medium" />
            </Style>
            """);
        var mismatchedMenuSize = BuildWindow("""
            <Style Selector="Menu#MainMenu MenuItem">
                <Setter Property="FontSize" Value="14" />
            </Style>
            <Style Selector="Menu#MainMenu &gt; MenuItem /template/ ContentPresenter#PART_HeaderPresenter">
                <Setter Property="FontSize" Value="12" />
                <Setter Property="FontWeight" Value="Medium" />
            </Style>
            """);
        var localOverride = BuildWindow("""
            <Style Selector="Menu#MainMenu MenuItem">
                <Setter Property="FontSize" Value="12" />
            </Style>
            <Style Selector="Menu#MainMenu &gt; MenuItem /template/ ContentPresenter#PART_HeaderPresenter">
                <Setter Property="FontSize" Value="12" />
                <Setter Property="FontWeight" Value="Medium" />
            </Style>
            """, childAttributes: """ FontSize="14" """);

        Assert.Multiple(() =>
        {
            Assert.That(ValidateMainMenuFontSizes(missingMenuItemRule), Has.Some.Contains("Menu#MainMenu MenuItem"));
            Assert.That(ValidateMainMenuFontSizes(mismatchedMenuSize), Has.Some.Contains("does not match"));
            Assert.That(ValidateMainMenuFontSizes(localOverride), Has.Some.Contains("override"));
        });
    }

    [TestCase("", false)]
    [TestCase("0", false)]
    [TestCase("-12", false)]
    [TestCase("11", false)]
    [TestCase("13", false)]
    [TestCase("12.0", true)]
    public void ValidatorEnforcesBoundaryFontSizeValues(string fontSizeText, bool expectedValid)
    {
        var window = BuildWindow($"""
            <Style Selector="Menu#MainMenu MenuItem">
                <Setter Property="FontSize" Value="{fontSizeText}" />
            </Style>
            <Style Selector="Menu#MainMenu &gt; MenuItem /template/ ContentPresenter#PART_HeaderPresenter">
                <Setter Property="FontSize" Value="12" />
                <Setter Property="FontWeight" Value="Medium" />
            </Style>
            """);

        var errors = ValidateMainMenuFontSizes(window);
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    private static XDocument BuildWindow(string stylesXml, string childAttributes = "") => XDocument.Parse($"""
        <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <Window.Styles>
                {stylesXml}
            </Window.Styles>
            <Menu x:Name="MainMenu">
                <MenuItem Header="View">
                    <MenuItem x:Name="ChildItem" Header="Child"{childAttributes} />
                </MenuItem>
            </Menu>
        </Window>
        """);

    private static List<string> ValidateMainMenuFontSizes(XDocument document)
    {
        var errors = new List<string>();
        var styles = document.Descendants(AvaloniaNs + "Style").ToList();

        var menuBarHeaderStyle = styles.FirstOrDefault(s =>
            s.Attribute("Selector")?.Value == "Menu#MainMenu > MenuItem /template/ ContentPresenter#PART_HeaderPresenter");
        if (menuBarHeaderStyle is null)
        {
            errors.Add("Missing Menu#MainMenu > MenuItem /template/ ContentPresenter#PART_HeaderPresenter style.");
            return errors;
        }

        if (!TryGetFontSize(menuBarHeaderStyle, out var barFontSize) || Math.Abs(barFontSize - ExpectedMenuFontSize) > 1e-9)
            errors.Add($"Menu bar header FontSize must be {ExpectedMenuFontSize}.");

        var fontWeightSetter = menuBarHeaderStyle.Elements(AvaloniaNs + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == "FontWeight");
        if (!string.Equals(fontWeightSetter?.Attribute("Value")?.Value, "Medium", StringComparison.Ordinal))
            errors.Add("Menu bar header must keep FontWeight=\"Medium\".");

        var menuItemStyle = styles.FirstOrDefault(s => s.Attribute("Selector")?.Value == "Menu#MainMenu MenuItem");
        if (menuItemStyle is null)
        {
            errors.Add("Missing Menu#MainMenu MenuItem style for dropdown and submenu FontSize.");
            return errors;
        }

        if (!TryGetFontSize(menuItemStyle, out var menuItemFontSize) || menuItemFontSize <= 0)
            errors.Add("Menu#MainMenu MenuItem must define a positive FontSize.");
        else if (Math.Abs(menuItemFontSize - ExpectedMenuFontSize) > 1e-9 || Math.Abs(menuItemFontSize - barFontSize) > 1e-9)
            errors.Add($"Menu#MainMenu MenuItem FontSize ({menuItemFontSize}) does not match menu bar header FontSize ({barFontSize}).");

        var mainMenu = document.Descendants(AvaloniaNs + "Menu")
            .FirstOrDefault(m => m.Attribute(XamlNs + "Name")?.Value == "MainMenu");
        if (mainMenu is null)
        {
            errors.Add("Missing Menu x:Name=\"MainMenu\".");
            return errors;
        }

        foreach (var item in mainMenu.Descendants(AvaloniaNs + "MenuItem"))
        {
            var localFontSize = item.Attribute("FontSize")?.Value;
            if (localFontSize is null) continue;
            if (!TryParseFontSize(localFontSize, out var parsed) || Math.Abs(parsed - barFontSize) > 1e-9)
                errors.Add($"MenuItem '{item.Attribute(XamlNs + "Name")?.Value ?? item.Attribute("Header")?.Value}' must not override FontSize to '{localFontSize}'.");
        }

        return errors;
    }

    private static bool TryGetFontSize(XElement style, out double fontSize)
    {
        var setter = style.Elements(AvaloniaNs + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == "FontSize");
        return TryParseFontSize(setter?.Attribute("Value")?.Value, out fontSize);
    }

    private static bool TryParseFontSize(string? value, out double fontSize)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            fontSize = default;
            return false;
        }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out fontSize);
    }

    private static string FindPresentationFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "codeView", "Presentation", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate src/codeView/Presentation/{fileName}");
    }
}
