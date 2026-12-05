using System.ComponentModel;
using System.Xml.Linq;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class FileManagerLauncherTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void FileOrLinkExistsDistinguishesFilesSymlinksBrokenLinksDirectoriesAndInvalidPaths()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-reveal-exists-");
        try
        {
            var normal = Path.Combine(temp.FullName, "sample file, 日本語 'quoted'.cs");
            File.WriteAllText(normal, "class Sample {}");
            var validLink = Path.Combine(temp.FullName, "valid-link.cs");
            var brokenLink = Path.Combine(temp.FullName, "broken-link.cs");
            var subDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "sub dir")).FullName;
            File.CreateSymbolicLink(validLink, normal);
            File.CreateSymbolicLink(brokenLink, Path.Combine(temp.FullName, "absent.cs"));

            Assert.Multiple(() =>
            {
                Assert.That(FileManagerLauncher.FileOrLinkExists(normal), Is.True);
                Assert.That(FileManagerLauncher.FileOrLinkExists(validLink), Is.True);
                Assert.That(FileManagerLauncher.FileOrLinkExists(brokenLink), Is.True);
                Assert.That(FileManagerLauncher.FileOrLinkExists(subDir), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists(Path.Combine(temp.FullName, "missing.cs")), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists(null), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists(""), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists("   "), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists("relative/path.cs"), Is.False);
                Assert.That(FileManagerLauncher.FileOrLinkExists(normal + "\0"), Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    }

    [TestCase("/Users/dev/my folder/App, v1.cs")]
    [TestCase("/tmp/日本語 \"quote\" ; $(echo hi) & file.cs")]
    [TestCase("/tmp/sym link.cs")]
    public void BuildMacOpenStartInfoUsesOpenWithoutShellAndPreservesExactPathArgument(string path)
    {
        var info = FileManagerLauncher.BuildMacOpenStartInfo(path);

        Assert.Multiple(() =>
        {
            Assert.That(info.FileName, Is.EqualTo("/usr/bin/open"));
            Assert.That(info.UseShellExecute, Is.False);
            Assert.That(info.CreateNoWindow, Is.True);
            Assert.That(info.Arguments, Is.Empty);
            Assert.That(info.ArgumentList, Is.EqualTo(new[] { "-R", path }));
        });
    }

    [Test]
    public void RevealAsyncChecksExistenceBeforeInvokingLauncherAndHandlesFailures()
    {
        SingleThreadTestContext.Run(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("codeview-reveal-async-");
            try
            {
                var existing = Path.Combine(temp.FullName, "code file, 日本語.cs");
                await File.WriteAllTextAsync(existing, "class Code {}");
                var missing = Path.Combine(temp.FullName, "deleted.cs");

                var calls = new List<string>();
                var missingResult = await FileManagerLauncher.RevealAsync(missing, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var successResult = await FileManagerLauncher.RevealAsync(existing, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var falseResult = await FileManagerLauncher.RevealAsync(existing, (_, _) => Task.FromResult(false));
                var exceptionResult = await FileManagerLauncher.RevealAsync(existing, (_, _) =>
                    Task.FromException<bool>(new Win32Exception("failed")));

                Assert.Multiple(() =>
                {
                    Assert.That(missingResult, Is.EqualTo(FileManagerRevealResult.NotFound));
                    Assert.That(calls, Is.EqualTo(new[] { existing }));
                    Assert.That(successResult, Is.EqualTo(FileManagerRevealResult.Success));
                    Assert.That(falseResult, Is.EqualTo(FileManagerRevealResult.Failed));
                    Assert.That(exceptionResult, Is.EqualTo(FileManagerRevealResult.Failed));
                });
            }
            finally { temp.Delete(recursive: true); }
        });
    }

    [Test]
    public void ViewModelRevealHandlesActiveTabMissingFileFailureAndTabClosure() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-reveal-vm-");
        try
        {
            var file = Path.Combine(temp.FullName, "hello, 日本語 file.cs");
            var symlink = Path.Combine(temp.FullName, "hello-link.cs");
            await File.WriteAllTextAsync(file, "class Hello {}");
            File.CreateSymbolicLink(symlink, file);

            await WithViewModelAsync(temp.FullName, [symlink], async view =>
            {
                var changed = new HashSet<string>(StringComparer.Ordinal);
                view.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is not null) changed.Add(args.PropertyName);
                };

                var expectedLabel = OperatingSystem.IsMacOS() ? UiStrings.RevealInFinder : UiStrings.RevealInExplorer;
                var expectedFailedStatus = OperatingSystem.IsMacOS()
                    ? UiStrings.RevealInFinderFailed
                    : UiStrings.RevealInExplorerFailed;

                Assert.Multiple(() =>
                {
                    Assert.That(view.CanRevealInFileManager, Is.True);
                    Assert.That(view.RevealInFileManagerMenuLabel, Is.EqualTo(expectedLabel));
                });

                var revealedPaths = new List<string>();
                view.RevealFileInOsAsync = (path, _) =>
                {
                    revealedPaths.Add(path);
                    return Task.FromResult(FileManagerRevealResult.Success);
                };
                await view.RevealInFileManagerAsync();
                Assert.That(revealedPaths, Is.EqualTo(new[] { symlink }));

                view.RevealFileInOsAsync = (_, _) => Task.FromResult(FileManagerRevealResult.Failed);
                await view.RevealInFileManagerAsync();
                Assert.That(view.Status, Is.EqualTo(expectedFailedStatus));

                // Delete the file while tab stays open and use the real FileManagerLauncher existence check.
                File.Delete(symlink);
                view.RevealFileInOsAsync = FileManagerLauncher.RevealAsync;
                await view.RevealInFileManagerAsync();
                Assert.That(view.Status, Is.EqualTo(UiStrings.RevealInFileManagerNotFound));

                changed.Clear();
                view.CloseFile();
                Assert.Multiple(() =>
                {
                    Assert.That(view.HasTabs, Is.False);
                    Assert.That(view.CanRevealInFileManager, Is.False);
                    Assert.That(changed, Does.Contain(nameof(MainWindowViewModel.CanRevealInFileManager)));
                });

                var invokedWithoutTab = false;
                view.RevealFileInOsAsync = (_, _) =>
                {
                    invokedWithoutTab = true;
                    return Task.FromResult(FileManagerRevealResult.Success);
                };
                await view.RevealInFileManagerAsync();
                Assert.That(invokedWithoutTab, Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void ResourcesAndMainWindowXamlExposeRevealInFileManagerItems()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UiStrings.RevealInExplorer, Is.Not.Empty);
            Assert.That(UiStrings.RevealInFinder, Is.Not.Empty);
            Assert.That(UiStrings.RevealInFileManagerNotFound, Is.Not.Empty);
            Assert.That(UiStrings.RevealInExplorerFailed, Is.Not.Empty);
            Assert.That(UiStrings.RevealInFinderFailed, Is.Not.Empty);
        });

        var root = FindRepositoryRoot();
        var axamlPath = Path.Combine(root, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(axamlPath);
        var fileRevealMenu = doc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "RevealInFileManagerMenu");
        var contextRevealMenu = doc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "EditorContextRevealInFileManager");

        Assert.Multiple(() =>
        {
            Assert.That(fileRevealMenu, Is.Not.Null);
            Assert.That((string?)fileRevealMenu!.Attribute("Header"), Is.EqualTo("{Binding RevealInFileManagerMenuLabel}"));
            Assert.That((string?)fileRevealMenu.Attribute("IsEnabled"), Is.EqualTo("{Binding CanRevealInFileManager}"));
            Assert.That(contextRevealMenu, Is.Not.Null);
            Assert.That((string?)contextRevealMenu!.Attribute("Header"), Is.EqualTo("{Binding RevealInFileManagerMenuLabel}"));
        });
    }

    private static async Task WithViewModelAsync(string tempRoot, string[] args, Func<MainWindowViewModel, Task> verify)
    {
        var access = new SourceAccess();
        using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        var settings = new SettingsStore(new(Path.Combine(tempRoot, "portable.json"),
            Path.Combine(tempRoot, "user.json")));
        var view = new MainWindowViewModel(operations, settings, YieldTreeAsync);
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
