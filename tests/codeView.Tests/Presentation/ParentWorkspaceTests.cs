using System.Text;
using System.Xml.Linq;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class ParentWorkspaceTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void TryGetParentWorkspacePathResolvesNormalTrailingSeparatorsAndRootBoundaries()
    {
        var tempRoot = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fsRoot = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var directUnderRoot = Path.Combine(fsRoot, "codeview-direct");
        var nested = Path.Combine(directUnderRoot, "child");

        Assert.Multiple(() =>
        {
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(null), Is.Null);
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(""), Is.Null);
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath("   "), Is.Null);
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(fsRoot), Is.Null);
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(directUnderRoot), Is.EqualTo(fsRoot));
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(nested), Is.EqualTo(directUnderRoot));
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(nested + Path.DirectorySeparatorChar), Is.EqualTo(directUnderRoot));
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(nested + new string(Path.DirectorySeparatorChar, 2)),
                Is.EqualTo(directUnderRoot));
            Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(tempRoot), Is.EqualTo(Path.GetDirectoryName(tempRoot)));
        });

        if (OperatingSystem.IsWindows())
        {
            Assert.Multiple(() =>
            {
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(@"C:\"), Is.Null);
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(@"C:\repo"), Is.EqualTo(@"C:\"));
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(@"\\server\share"), Is.Null);
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(@"\\server\share\"), Is.Null);
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath(@"\\server\share\sub\"), Is.EqualTo(@"\\server\share"));
            });
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath("/"), Is.Null);
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath("///"), Is.Null);
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath("/tmp"), Is.EqualTo("/"));
                Assert.That(MainWindowViewModel.TryGetParentWorkspacePath("/tmp/"), Is.EqualTo("/"));
            });
        }
    }

    [Test]
    public void OpenParentWorkspaceMovesUpSelectsPreviousChildKeepsTabsAndUpdatesProperties() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-parent-normal-");
        var parent = Directory.CreateDirectory(Path.Combine(temp.FullName, "parent")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        var filePath = Path.Combine(child, "App.cs");
        await File.WriteAllTextAsync(filePath, "class App {}");
        try
        {
            await WithViewModelAsync(temp.FullName, [child, filePath], async view =>
            {
                var changed = new HashSet<string>(StringComparer.Ordinal);
                view.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is not null) changed.Add(args.PropertyName);
                };

                Assert.Multiple(() =>
                {
                    Assert.That(view.WorkspacePath, Is.EqualTo(child));
                    Assert.That(view.ParentWorkspacePath, Is.EqualTo(parent));
                    Assert.That(view.CanOpenParentWorkspace, Is.True);
                    Assert.That(view.OpenParentWorkspaceTooltip,
                        Is.EqualTo(string.Format(UiStrings.OpenParentWorkspaceTooltip, parent)));
                    Assert.That(view.HasDocument, Is.True);
                });

                var originalDocument = view.Document;
                changed.Clear();
                await view.OpenParentWorkspaceAsync();
                await view.PendingWork;

                Assert.Multiple(() =>
                {
                    Assert.That(view.WorkspacePath, Is.EqualTo(parent));
                    Assert.That(view.ParentWorkspacePath, Is.EqualTo(temp.FullName));
                    Assert.That(view.CanOpenParentWorkspace, Is.True);
                    Assert.That(view.FileTree.SelectedRow?.Name, Is.EqualTo("child"));
                    Assert.That(view.FileTree.SelectedRow?.IsFile, Is.False);
                    Assert.That(view.HasDocument, Is.True);
                    Assert.That(ReferenceEquals(view.Document, originalDocument), Is.True);
                    Assert.That(view.FilePath, Is.EqualTo(filePath));
                    Assert.That(changed, Does.Contain(nameof(MainWindowViewModel.CanOpenParentWorkspace)));
                    Assert.That(changed, Does.Contain(nameof(MainWindowViewModel.ParentWorkspacePath)));
                    Assert.That(changed, Does.Contain(nameof(MainWindowViewModel.OpenParentWorkspaceTooltip)));
                });

                view.CloseWorkspace();
                Assert.Multiple(() =>
                {
                    Assert.That(view.CanOpenParentWorkspace, Is.False);
                    Assert.That(view.ParentWorkspacePath, Is.Null);
                    Assert.That(view.OpenParentWorkspaceTooltip, Is.EqualTo(UiStrings.OpenParentWorkspace));
                });
                await view.OpenParentWorkspaceAsync();
                Assert.That(view.HasWorkspace, Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void OpenParentWorkspaceIsDisabledWithoutWorkspaceOrAtFilesystemRoot() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-parent-empty-");
        try
        {
            await WithViewModelAsync(temp.FullName, [], async view =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(view.HasWorkspace, Is.False);
                    Assert.That(view.CanOpenParentWorkspace, Is.False);
                    Assert.That(view.ParentWorkspacePath, Is.Null);
                    Assert.That(view.OpenParentWorkspaceTooltip, Is.EqualTo(UiStrings.OpenParentWorkspace));
                });

                await view.OpenParentWorkspaceAsync();
                Assert.That(view.HasWorkspace, Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void OpenParentWorkspaceCancelsWhenUnsavedReadingTrailConfirmationIsCancelled() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-parent-trail-");
        var parent = Directory.CreateDirectory(Path.Combine(temp.FullName, "parent")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        var filePath = Path.Combine(child, "App.cs");
        await File.WriteAllTextAsync(filePath, "class App {}");
        try
        {
            await WithViewModelAsync(temp.FullName, [child, filePath], async view =>
            {
                await view.ToggleTrailRecordingAsync();
                await view.PendingWork;
                Assert.That(view.IsTrailRecording, Is.True);
                Assert.That(view.TrailRows, Has.Count.EqualTo(1));

                var promptCount = 0;
                view.ConfirmUnsavedTrail = () =>
                {
                    promptCount++;
                    return Task.FromResult(UnsavedTrailChoice.Cancel);
                };

                await view.OpenParentWorkspaceAsync();
                await view.PendingWork;

                Assert.Multiple(() =>
                {
                    Assert.That(promptCount, Is.EqualTo(1));
                    Assert.That(view.WorkspacePath, Is.EqualTo(child));
                    Assert.That(view.TrailRows, Has.Count.EqualTo(1));
                });

                view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Discard);
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void OpenParentWorkspaceReportsFailureWhenParentFolderCannotBeRead() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-parent-fail-");
        var parent = Directory.CreateDirectory(Path.Combine(temp.FullName, "parent")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        var filePath = Path.Combine(child, "App.cs");
        await File.WriteAllTextAsync(filePath, "class App {}");
        try
        {
            await WithViewModelAsync(temp.FullName, [child, filePath], async view =>
            {
                Directory.Delete(parent, recursive: true);

                await view.OpenParentWorkspaceAsync();
                await view.PendingWork;

                var expected = string.Format(UiStrings.WorkspaceLoadFailed, UiStrings.PathNotFound);
                Assert.Multiple(() =>
                {
                    Assert.That(view.WorkspacePath, Is.EqualTo(parent));
                    Assert.That(view.FileTree.Rows, Is.Empty);
                    Assert.That(view.Status, Is.EqualTo(expected));
                });
            });
        }
        finally
        {
            if (temp.Exists) temp.Delete(recursive: true);
        }
    });

    [Test]
    public void OpenParentWorkspaceLeavesSelectionUnsetWhenPreviousChildIsExcluded() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-parent-excluded-");
        var parent = Directory.CreateDirectory(Path.Combine(temp.FullName, "parent")).FullName;
        var excludedChild = Directory.CreateDirectory(Path.Combine(parent, "bin")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(parent, "src")).FullName;
        _ = sibling;
        try
        {
            await WithViewModelAsync(temp.FullName, [excludedChild], async view =>
            {
                await view.OpenParentWorkspaceAsync();
                await view.PendingWork;

                Assert.Multiple(() =>
                {
                    Assert.That(view.WorkspacePath, Is.EqualTo(parent));
                    Assert.That(view.FileTree.Rows.Select(row => row.Name), Does.Not.Contain("bin"));
                    Assert.That(view.FileTree.Rows.Select(row => row.Name), Does.Contain("src"));
                    Assert.That(view.FileTree.SelectedRow, Is.Null);
                });
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void ResourcesAndMainWindowXamlExposeOpenParentWorkspaceControls()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UiStrings.OpenParentWorkspace, Is.Not.Empty);
            Assert.That(UiStrings.OpenParentWorkspaceTooltip, Does.Contain("{0}"));
        });

        var root = FindRepositoryRoot();
        var axamlPath = Path.Combine(root, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(axamlPath);
        var button = doc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "Button"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "OpenParentWorkspaceButton");
        var menu = doc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "OpenParentWorkspaceMenu");

        Assert.Multiple(() =>
        {
            Assert.That(button, Is.Not.Null);
            Assert.That((string?)button!.Attribute("Content"), Is.EqualTo("↑"));
            Assert.That(menu, Is.Not.Null);
        });
    }

    private static async Task WithViewModelAsync(string tempRoot, string[] args, Func<MainWindowViewModel, Task> verify)
    {
        var access = new SourceAccess();
        using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        var settings = new SettingsStore(new(Path.Combine(tempRoot, "portable.json"),
            Path.Combine(tempRoot, "user.json")));
        var trailStore = new ReadingTrailStore(Path.Combine(tempRoot, "trail"));
        var view = new MainWindowViewModel(operations, settings, YieldTreeAsync, readingTrailStore: trailStore);
        try
        {
            await view.InitializeAsync(args, Task.CompletedTask);
            await view.PendingWork;
            await verify(view);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
