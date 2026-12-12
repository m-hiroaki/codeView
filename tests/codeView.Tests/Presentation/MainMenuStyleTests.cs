using System.Globalization;
using System.Xml.Linq;

namespace CodeView.Tests.Presentation;

internal sealed class MainMenuStyleTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const double ExpectedMenuFontSize = 12;
    private const double ExpectedToggleIconSize = 11;
    private const string ContextAndFlyoutSelector = "ContextMenu MenuItem, MenuFlyoutPresenter MenuItem";
    private const string ToggleIconSelector = "MenuItem /template/ ContentControl#PART_ToggleIconPresenter";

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

    [Test]
    public void AppStylesMatchMenuBarFontSizeAndScaleToggleIcons()
    {
        var app = XDocument.Load(FindSourceFile("App.axaml"));
        var mainWindow = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));

        Assert.That(ValidateAppMenuStyles(app, mainWindow), Is.Empty);
    }

    [Test]
    public void AppMenuStylesValidatorRejectsMissingOrMismatchedRules()
    {
        var mainWindow = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));
        var missingContextRule = BuildApp("""
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="11" />
                <Setter Property="Height" Value="11" />
            </Style>
            """);
        var mismatchedContextFontSize = BuildApp("""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="14" />
            </Style>
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="11" />
                <Setter Property="Height" Value="11" />
            </Style>
            """);
        var missingToggleIconRule = BuildApp("""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="12" />
            </Style>
            """);
        var oversizedToggleIcon = BuildApp("""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="12" />
            </Style>
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="16" />
                <Setter Property="Height" Value="16" />
            </Style>
            """);
        var nonSquareToggleIcon = BuildApp("""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="12" />
            </Style>
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="11" />
                <Setter Property="Height" Value="12" />
            </Style>
            """);

        Assert.Multiple(() =>
        {
            Assert.That(ValidateAppMenuStyles(missingContextRule, mainWindow), Has.Some.Contains(ContextAndFlyoutSelector));
            Assert.That(ValidateAppMenuStyles(mismatchedContextFontSize, mainWindow), Has.Some.Contains("does not match"));
            Assert.That(ValidateAppMenuStyles(missingToggleIconRule, mainWindow), Has.Some.Contains(ToggleIconSelector));
            Assert.That(ValidateAppMenuStyles(oversizedToggleIcon, mainWindow), Has.Some.Contains("Width"));
            Assert.That(ValidateAppMenuStyles(nonSquareToggleIcon, mainWindow), Has.Some.Contains("Height"));
        });
    }

    [TestCase("", false)]
    [TestCase("0", false)]
    [TestCase("-12", false)]
    [TestCase("11", false)]
    [TestCase("13", false)]
    [TestCase("12.0", true)]
    public void AppMenuStylesValidatorEnforcesBoundaryContextMenuFontSizes(string fontSizeText, bool expectedValid)
    {
        var mainWindow = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));
        var app = BuildApp($"""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="{fontSizeText}" />
            </Style>
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="11" />
                <Setter Property="Height" Value="11" />
            </Style>
            """);

        var errors = ValidateAppMenuStyles(app, mainWindow);
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [TestCase("", "11", false)]
    [TestCase("0", "0", false)]
    [TestCase("-11", "-11", false)]
    [TestCase("10", "10", false)]
    [TestCase("12", "12", false)]
    [TestCase("11.0", "11.0", true)]
    public void AppMenuStylesValidatorEnforcesBoundaryToggleIconSizes(string widthText, string heightText, bool expectedValid)
    {
        var mainWindow = XDocument.Load(FindSourceFile("Presentation", "MainWindow.axaml"));
        var app = BuildApp($"""
            <Style Selector="ContextMenu MenuItem, MenuFlyoutPresenter MenuItem">
                <Setter Property="FontSize" Value="12" />
            </Style>
            <Style Selector="MenuItem /template/ ContentControl#PART_ToggleIconPresenter">
                <Setter Property="Width" Value="{widthText}" />
                <Setter Property="Height" Value="{heightText}" />
            </Style>
            """);

        var errors = ValidateAppMenuStyles(app, mainWindow);
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    private static XDocument BuildApp(string stylesXml) => XDocument.Parse($"""
        <Application xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <Application.Styles>
                {stylesXml}
            </Application.Styles>
        </Application>
        """);

    private static List<string> ValidateAppMenuStyles(XDocument app, XDocument mainWindow)
    {
        var errors = new List<string>();
        var mainMenuStyles = mainWindow.Descendants(AvaloniaNs + "Style").ToList();
        var menuBarHeaderStyle = mainMenuStyles.FirstOrDefault(s =>
            s.Attribute("Selector")?.Value == "Menu#MainMenu > MenuItem /template/ ContentPresenter#PART_HeaderPresenter");
        if (menuBarHeaderStyle is null || !TryGetNumericSetter(menuBarHeaderStyle, "FontSize", out var barFontSize))
        {
            errors.Add("Missing MainWindow menu bar header FontSize.");
            return errors;
        }

        var styles = app.Descendants(AvaloniaNs + "Style").ToList();
        var contextMenuStyle = styles.FirstOrDefault(s =>
            s.Attribute("Selector")?.Value == ContextAndFlyoutSelector);
        if (contextMenuStyle is null)
        {
            errors.Add($"Missing {ContextAndFlyoutSelector} style.");
        }
        else if (!TryGetNumericSetter(contextMenuStyle, "FontSize", out var contextFontSize) || contextFontSize <= 0)
        {
            errors.Add($"{ContextAndFlyoutSelector} must define a positive FontSize.");
        }
        else if (Math.Abs(contextFontSize - ExpectedMenuFontSize) > 1e-9 || Math.Abs(contextFontSize - barFontSize) > 1e-9)
        {
            errors.Add($"{ContextAndFlyoutSelector} FontSize ({contextFontSize}) does not match menu bar header FontSize ({barFontSize}).");
        }

        var toggleIconStyle = styles.FirstOrDefault(s =>
            s.Attribute("Selector")?.Value == ToggleIconSelector);
        if (toggleIconStyle is null)
        {
            errors.Add($"Missing {ToggleIconSelector} style.");
        }
        else
        {
            if (!TryGetNumericSetter(toggleIconStyle, "Width", out var width) || Math.Abs(width - ExpectedToggleIconSize) > 1e-9)
                errors.Add($"{ToggleIconSelector} Width must be {ExpectedToggleIconSize}.");
            if (!TryGetNumericSetter(toggleIconStyle, "Height", out var height) || Math.Abs(height - ExpectedToggleIconSize) > 1e-9)
                errors.Add($"{ToggleIconSelector} Height must be {ExpectedToggleIconSize}.");
        }

        return errors;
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

    private static bool TryGetFontSize(XElement style, out double fontSize) =>
        TryGetNumericSetter(style, "FontSize", out fontSize);

    private static bool TryGetNumericSetter(XElement style, string property, out double value)
    {
        var setter = style.Elements(AvaloniaNs + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == property);
        return TryParseFontSize(setter?.Attribute("Value")?.Value, out value);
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

    private static string FindPresentationFile(string fileName) => FindSourceFile("Presentation", fileName);

    private static string FindSourceFile(params string[] relativeSegments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, "src", "codeView", .. relativeSegments]);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate src/codeView/{string.Join('/', relativeSegments)}");
    }
}
