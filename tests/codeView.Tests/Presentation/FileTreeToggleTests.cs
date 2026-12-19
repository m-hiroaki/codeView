using System.Xml.Linq;
using Avalonia.Input;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class FileTreeToggleTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void ShortcutRequiresExactlyPlatformModifierAndB(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateFileTreeToggleGesture(modifier);
        var otherModifier = modifier == KeyModifiers.Control ? KeyModifiers.Meta : KeyModifiers.Control;

        Assert.Multiple(() =>
        {
            Assert.That(Matches(Key.B, modifier), Is.True);
            Assert.That(Matches(Key.B, KeyModifiers.None), Is.False);
            Assert.That(Matches(Key.B, otherModifier), Is.False);
            Assert.That(Matches(Key.B, modifier | KeyModifiers.Shift), Is.False);
            Assert.That(Matches(Key.B, modifier | KeyModifiers.Alt), Is.False);
            Assert.That(Matches(Key.J, modifier), Is.False);
        });

        bool Matches(Key key, KeyModifiers modifiers) =>
            gesture.Matches(new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    [Test]
    public void MainWindowXamlPlacesFileTreeToggleNextToMenuAndBindsConsistentState()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);

        var xamlPath = Path.Combine(dir!.FullName, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        XElement? FindByName(string name) =>
            doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == name);

        var header = FindByName("ChromeHeader");
        var menuButton = FindByName("ChromeMenuButton");
        var toggleButton = FindByName("FileTreeToggleButton");
        var breadcrumb = FindByName("BreadcrumbText");
        var fileTreeMenu = FindByName("FileTreeMenu");
        var fileTreePane = FindByName("FileTreePane");
        var fileTreeSplitter = FindByName("FileTreeSplitter");

        Assert.Multiple(() =>
        {
            Assert.That(header, Is.Not.Null);
            Assert.That(header!.Attribute("ColumnDefinitions")?.Value,
                Is.EqualTo("Auto,Auto,*,Auto,Auto,Auto,Auto,Auto,Auto"));

            Assert.That(menuButton, Is.Not.Null);
            Assert.That(toggleButton, Is.Not.Null);
            Assert.That(breadcrumb, Is.Not.Null);

            Assert.That(toggleButton!.Parent, Is.SameAs(header));
            Assert.That(toggleButton.Attribute("Grid.Column")?.Value, Is.EqualTo("1"));
            Assert.That(breadcrumb!.Attribute("Grid.Column")?.Value, Is.EqualTo("2"));
            Assert.That(toggleButton.Attribute("Classes")?.Value, Is.EqualTo("ink quiet icon"));
            Assert.That(toggleButton.Attribute("Classes.primary")?.Value, Is.EqualTo("{Binding IsTreeVisible}"));
            Assert.That(toggleButton.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding HasWorkspace}"));
            Assert.That(toggleButton.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding HasWorkspace}"));
            Assert.That(toggleButton.Attribute("Click")?.Value, Is.EqualTo("ToggleFileTreeClicked"));

            Assert.That(fileTreeMenu, Is.Not.Null);
            Assert.That(fileTreeMenu!.Attribute("ToggleType")?.Value, Is.EqualTo("CheckBox"));
            Assert.That(fileTreeMenu.Attribute("IsChecked")?.Value, Is.EqualTo("{Binding IsTreeVisible, Mode=OneWay}"));
            Assert.That(fileTreeMenu.Attribute("IsEnabled")?.Value, Is.EqualTo("{Binding HasWorkspace}"));
            Assert.That(fileTreeMenu.Attribute("Click")?.Value, Is.EqualTo("ToggleFileTreeClicked"));

            Assert.That(fileTreePane, Is.Not.Null);
            Assert.That(fileTreePane!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsTreeVisible}"));
            Assert.That(fileTreeSplitter, Is.Not.Null);
            Assert.That(fileTreeSplitter!.Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsTreeVisible}"));

            Assert.That(string.Format(UiStrings.FileTreeToggleTooltip, "Ctrl+B"), Does.Contain("Ctrl+B"));
            Assert.That(string.Format(UiStrings.FileTreeToggleTooltip, "Cmd+B"), Does.Contain("Cmd+B"));
        });
    }

    [Test]
    public void ToggleTreeIsNoOpWithoutWorkspaceAndTogglesCleanlyWithWorkspace() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-tree-toggle-");
        var workspace = root.CreateSubdirectory("workspace").FullName;
        var file = Path.Combine(workspace, "sample.cs");
        await File.WriteAllTextAsync(file, "class Sample { }");
        var access = new SourceAccess();
        using var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
        var view = new MainWindowViewModel(
            operations,
            new SettingsStore(new(Path.Combine(root.FullName, "portable.json"), Path.Combine(root.FullName, "user.json"))),
            YieldTreeAsync);
        var treeVisibleNotifications = 0;
        view.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.IsTreeVisible))
                treeVisibleNotifications++;
        };
        try
        {
            await view.InitializeAsync([]);

            // Boundary: without workspace, ToggleTree and setter are no-ops and do not corrupt initial open state.
            Assert.That(view.HasWorkspace, Is.False);
            Assert.That(view.IsTreeVisible, Is.False);
            Assert.That(view.ToggleTree(), Is.False);
            view.IsTreeVisible = false;
            view.IsTreeVisible = true;
            Assert.That(view.IsTreeVisible, Is.False);
            Assert.That(treeVisibleNotifications, Is.Zero);

            // Boundary: single file open without workspace still treats ToggleTree as no-op.
            await view.OpenFilesAsync([file], OpenOrigin.Menu);
            Assert.That(view.HasWorkspace, Is.False);
            Assert.That(view.ToggleTree(), Is.False);
            Assert.That(view.IsTreeVisible, Is.False);

            // Normal: opening a workspace shows the tree initially, then ToggleTree hides and re-shows it.
            await view.OpenFilesAsync([workspace], OpenOrigin.Menu);
            Assert.That(view.HasWorkspace, Is.True);
            Assert.That(view.IsTreeVisible, Is.True);
            Assert.That(view.FileTree.Rows, Is.Not.Empty);

            treeVisibleNotifications = 0;
            Assert.That(view.ToggleTree(), Is.True);
            Assert.That(view.IsTreeVisible, Is.False);
            Assert.That(treeVisibleNotifications, Is.EqualTo(1));
            Assert.That(view.FileTree.Rows, Is.Not.Empty);

            // Setting the same value does not emit redundant notifications.
            view.IsTreeVisible = false;
            Assert.That(treeVisibleNotifications, Is.EqualTo(1));

            Assert.That(view.ToggleTree(), Is.True);
            Assert.That(view.IsTreeVisible, Is.True);
            Assert.That(treeVisibleNotifications, Is.EqualTo(2));

            // Closing workspace hides the tree and disables ToggleTree again.
            view.CloseWorkspace();
            Assert.That(view.HasWorkspace, Is.False);
            Assert.That(view.IsTreeVisible, Is.False);
            Assert.That(view.ToggleTree(), Is.False);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
            root.Delete(recursive: true);
        }
    });
}
