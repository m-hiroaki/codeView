using System.Xml.Linq;

namespace CodeView.Tests.Presentation;

internal sealed class HeaderToggleButtonStyleTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test]
    public void ButtonStylesAndHeaderToggleBindingsProvideReadableActiveColors()
    {
        var buttonStyles = XDocument.Load(FindPresentationFile("ButtonStyles.axaml"));
        var mainWindow = XDocument.Load(FindPresentationFile("MainWindow.axaml"));

        Assert.Multiple(() =>
        {
            Assert.That(ValidateButtonStyles(buttonStyles), Is.Empty);
            Assert.That(ValidateHeaderButtons(mainWindow), Is.Empty);
        });
    }

    [Test]
    public void ButtonStylesValidatorRejectsQuietAfterPrimaryAndMissingHoverPressedForeground()
    {
        var wrongOrder = XDocument.Parse("""
            <Styles xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Styles.Resources>
                    <ControlTheme x:Key="InkButton" TargetType="Button">
                        <Style Selector="^.primary">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" />
                            <Style Selector="^:pointerover"><Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" /></Style>
                            <Style Selector="^:pressed"><Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" /></Style>
                        </Style>
                        <Style Selector="^.quiet">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonQuietForeground}" />
                        </Style>
                    </ControlTheme>
                </Styles.Resources>
            </Styles>
            """);
        var missingHoverForeground = XDocument.Parse("""
            <Styles xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Styles.Resources>
                    <ControlTheme x:Key="InkButton" TargetType="Button">
                        <Style Selector="^.quiet">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonQuietForeground}" />
                        </Style>
                        <Style Selector="^.primary">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" />
                            <Style Selector="^:pointerover"><Setter Property="Background" Value="{DynamicResource InkButtonPrimaryHoverBackground}" /></Style>
                            <Style Selector="^:pressed"><Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" /></Style>
                        </Style>
                    </ControlTheme>
                </Styles.Resources>
            </Styles>
            """);
        var mismatchedPressedForeground = XDocument.Parse("""
            <Styles xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Styles.Resources>
                    <ControlTheme x:Key="InkButton" TargetType="Button">
                        <Style Selector="^.quiet">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonQuietForeground}" />
                        </Style>
                        <Style Selector="^.primary">
                            <Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" />
                            <Style Selector="^:pointerover"><Setter Property="Foreground" Value="{DynamicResource InkButtonPrimaryForeground}" /></Style>
                            <Style Selector="^:pressed"><Setter Property="Foreground" Value="{DynamicResource InkButtonForeground}" /></Style>
                        </Style>
                    </ControlTheme>
                </Styles.Resources>
            </Styles>
            """);

        Assert.Multiple(() =>
        {
            Assert.That(ValidateButtonStyles(wrongOrder), Has.Some.Contains("before ^.primary"));
            Assert.That(ValidateButtonStyles(missingHoverForeground), Has.Some.Contains("^:pointerover"));
            Assert.That(ValidateButtonStyles(mismatchedPressedForeground), Has.Some.Contains("^:pressed"));
        });
    }

    [Test]
    public void HeaderButtonsValidatorRejectsMissingOrWrongPrimaryBindings()
    {
        var missingBindings = XDocument.Parse("""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Grid>
                    <Button Classes="ink quiet" x:Name="ChromeSearch" />
                    <Button Classes="ink quiet" Classes.primary="{Binding Wrong}" x:Name="TrailButton" />
                </Grid>
            </Window>
            """);
        var errors = ValidateHeaderButtons(missingBindings);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Some.Contains("ChromeSearch"));
            Assert.That(errors, Has.Some.Contains("TrailButton"));
        });
    }

    private static List<string> ValidateButtonStyles(XDocument document)
    {
        var errors = new List<string>();
        var inkButton = document.Descendants(AvaloniaNs + "ControlTheme")
            .FirstOrDefault(e => e.Attribute(XamlNs + "Key")?.Value == "InkButton");
        if (inkButton is null)
        {
            errors.Add("Missing InkButton ControlTheme.");
            return errors;
        }

        var styles = inkButton.Elements(AvaloniaNs + "Style").ToList();
        var quietIndex = styles.FindIndex(e => e.Attribute("Selector")?.Value == "^.quiet");
        var primaryIndex = styles.FindIndex(e => e.Attribute("Selector")?.Value == "^.primary");
        if (quietIndex < 0 || primaryIndex < 0)
        {
            errors.Add("InkButton must define both ^.quiet and ^.primary styles.");
            return errors;
        }
        if (quietIndex > primaryIndex)
            errors.Add("^.quiet must appear before ^.primary so active primary Foreground overrides quiet.");

        const string primaryForeground = "{DynamicResource InkButtonPrimaryForeground}";
        var primary = styles[primaryIndex];
        if (!HasSetter(primary, "Foreground", primaryForeground))
            errors.Add($"^.primary must set Foreground=\"{primaryForeground}\".");

        foreach (var state in new[] { "^:pointerover", "^:pressed" })
        {
            var nested = primary.Elements(AvaloniaNs + "Style")
                .FirstOrDefault(e => e.Attribute("Selector")?.Value == state);
            if (nested is null || !HasSetter(nested, "Foreground", primaryForeground))
                errors.Add($"^.primary nested {state} must set Foreground=\"{primaryForeground}\".");
        }

        return errors;
    }

    private static List<string> ValidateHeaderButtons(XDocument document)
    {
        var errors = new List<string>();
        CheckBinding("FileTreeToggleButton", "{Binding IsTreeVisible}");
        CheckBinding("ChromeSearch", "{Binding SearchPanel.IsVisible}");
        CheckBinding("TrailButton", "{Binding IsTrailVisible}");
        CheckBinding("GitHistoryButton", "{Binding GitHistoryPanel.IsVisible}");
        return errors;

        void CheckBinding(string name, string expectedBinding)
        {
            var button = document.Descendants(AvaloniaNs + "Button")
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == name);
            if (button is null)
            {
                errors.Add($"Missing header button {name}.");
                return;
            }
            if (button.Attribute("Classes.primary")?.Value != expectedBinding)
                errors.Add($"{name} must bind Classes.primary=\"{expectedBinding}\".");
        }
    }

    private static bool HasSetter(XElement style, string property, string expectedValue) =>
        style.Elements(AvaloniaNs + "Setter")
            .Any(s => s.Attribute("Property")?.Value == property
                && string.Equals(s.Attribute("Value")?.Value, expectedValue, StringComparison.OrdinalIgnoreCase));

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
