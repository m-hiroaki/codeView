using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class DefaultTextEditorLauncherTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void ExistingFileExistsDistinguishesFilesSymlinksBrokenLinksDirectoriesAndInvalidPaths()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-open-editor-exists-");
        try
        {
            var normal = Path.Combine(temp.FullName, "sample file, 日本語 'quoted'.cs");
            File.WriteAllText(normal, "class Sample {}");
            var validLink = Path.Combine(temp.FullName, "valid-link.cs");
            var brokenLink = Path.Combine(temp.FullName, "broken-link.cs");
            var subDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "sub dir")).FullName;
            var dirLink = Path.Combine(temp.FullName, "dir-link");
            File.CreateSymbolicLink(validLink, normal);
            File.CreateSymbolicLink(brokenLink, Path.Combine(temp.FullName, "absent.cs"));
            Directory.CreateSymbolicLink(dirLink, subDir);

            Assert.Multiple(() =>
            {
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(normal), Is.True);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(validLink), Is.True);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(brokenLink), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(subDir), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(dirLink), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(Path.Combine(temp.FullName, "missing.cs")), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(null), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(""), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists("   "), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists("relative/path.cs"), Is.False);
                Assert.That(DefaultTextEditorLauncher.ExistingFileExists(normal + "\0"), Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    }

    [TestCase("/Users/dev/my folder/App, v1.cs")]
    [TestCase("/tmp/日本語 \"quote\" ; $(echo hi) & file.sh")]
    [TestCase("/tmp/script.command")]
    [TestCase("/tmp/page.html")]
    [TestCase("/tmp/icon.svg")]
    [TestCase("/tmp/sym link.cs")]
    public void BuildMacOpenStartInfoUsesOpenDashTWithoutShellAndPreservesExactPathArgument(string path)
    {
        var info = DefaultTextEditorLauncher.BuildMacOpenStartInfo(path);

        Assert.Multiple(() =>
        {
            Assert.That(info.FileName, Is.EqualTo("/usr/bin/open"));
            Assert.That(info.UseShellExecute, Is.False);
            Assert.That(info.CreateNoWindow, Is.True);
            Assert.That(info.Arguments, Is.Empty);
            Assert.That(info.ArgumentList, Is.EqualTo(new[] { "-t", path }));
        });
    }

    [Test]
    public void NormalizeProgIdAndShellExecuteInfoSizeValidateBoundaries()
    {
        var maxValid = new string('A', DefaultTextEditorLauncher.MaxProgIdChars);
        var tooLong = new string('A', DefaultTextEditorLauncher.MaxProgIdChars + 1);
        var expectedStructSize = nint.Size == 8 ? 112 : 60;

        Assert.Multiple(() =>
        {
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId("txtfile\0ignored"), Is.EqualTo("txtfile"));
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId("  AppX4ztfk9wxr86nxmzzq47px0nh0e58b8fw  \0"),
                Is.EqualTo("AppX4ztfk9wxr86nxmzzq47px0nh0e58b8fw"));
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId(maxValid), Is.EqualTo(maxValid));
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId(tooLong), Is.Null);
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId(""), Is.Null);
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId("   "), Is.Null);
            Assert.That(DefaultTextEditorLauncher.NormalizeProgId("\0txtfile"), Is.Null);
            Assert.That(DefaultTextEditorLauncher.ShellExecuteInfoSize, Is.EqualTo(expectedStructSize));
        });
    }

    [Test]
    public void OpenAsyncChecksExistenceBeforeInvokingLauncherAndHandlesFailuresAndExceptions()
    {
        SingleThreadTestContext.Run(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("codeview-open-editor-async-");
            try
            {
                var existing = Path.Combine(temp.FullName, "code file, 日本語 \"quote\" & $(x).bat");
                await File.WriteAllTextAsync(existing, "@echo off\r\necho hello\r\n");
                var validLink = Path.Combine(temp.FullName, "valid-link.ps1");
                var brokenLink = Path.Combine(temp.FullName, "broken-link.ps1");
                var missing = Path.Combine(temp.FullName, "deleted.cs");
                File.CreateSymbolicLink(validLink, existing);
                File.CreateSymbolicLink(brokenLink, missing);

                var calls = new List<string>();
                var missingResult = await DefaultTextEditorLauncher.OpenAsync(missing, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var brokenLinkResult = await DefaultTextEditorLauncher.OpenAsync(brokenLink, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var successResult = await DefaultTextEditorLauncher.OpenAsync(existing, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var symlinkSuccessResult = await DefaultTextEditorLauncher.OpenAsync(validLink, (p, _) =>
                {
                    calls.Add(p);
                    return Task.FromResult(true);
                });
                var falseResult = await DefaultTextEditorLauncher.OpenAsync(existing, (_, _) => Task.FromResult(false));

                var expectedExceptions = new Exception[]
                {
                    new Win32Exception("failed"),
                    new IOException("io"),
                    new InvalidOperationException("invalid"),
                    new NotSupportedException("unsupported"),
                    new UnauthorizedAccessException("denied"),
                    new COMException("com"),
                    new OperationCanceledException(),
                    new TimeoutException("timeout"),
                };
                var exceptionResults = new List<DefaultTextEditorOpenResult>();
                foreach (var error in expectedExceptions)
                {
                    exceptionResults.Add(await DefaultTextEditorLauncher.OpenAsync(existing,
                        (_, _) => Task.FromException<bool>(error)));
                }

                Assert.Multiple(() =>
                {
                    Assert.That(missingResult, Is.EqualTo(DefaultTextEditorOpenResult.NotFound));
                    Assert.That(brokenLinkResult, Is.EqualTo(DefaultTextEditorOpenResult.NotFound));
                    Assert.That(calls, Is.EqualTo(new[] { existing, validLink }));
                    Assert.That(successResult, Is.EqualTo(DefaultTextEditorOpenResult.Success));
                    Assert.That(symlinkSuccessResult, Is.EqualTo(DefaultTextEditorOpenResult.Success));
                    Assert.That(falseResult, Is.EqualTo(DefaultTextEditorOpenResult.Failed));
                    Assert.That(exceptionResults, Has.All.EqualTo(DefaultTextEditorOpenResult.Failed));
                    Assert.ThrowsAsync<ArgumentNullException>(async () =>
                        await DefaultTextEditorLauncher.OpenAsync(existing, null!));
                });
            }
            finally { temp.Delete(recursive: true); }
        });
    }

    [Test]
    public void ViewModelOpenInDefaultTextEditorHandlesActiveTabMissingTargetFailureAndTabClosure() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-open-editor-vm-");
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

                Assert.That(view.CanOpenInDefaultTextEditor, Is.True);

                var openedPaths = new List<string>();
                view.OpenFileInDefaultTextEditorAsync = (path, _) =>
                {
                    openedPaths.Add(path);
                    return Task.FromResult(DefaultTextEditorOpenResult.Success);
                };
                await view.OpenInDefaultTextEditorAsync();
                Assert.That(openedPaths, Is.EqualTo(new[] { symlink }));

                view.OpenFileInDefaultTextEditorAsync = (_, _) => Task.FromResult(DefaultTextEditorOpenResult.Failed);
                await view.OpenInDefaultTextEditorAsync();
                Assert.That(view.Status, Is.EqualTo(UiStrings.OpenInDefaultTextEditorFailed));

                // Delete target file so symlink becomes broken while tab stays open, then verify real existence check.
                File.Delete(file);
                view.OpenFileInDefaultTextEditorAsync = DefaultTextEditorLauncher.OpenAsync;
                await view.OpenInDefaultTextEditorAsync();
                Assert.That(view.Status, Is.EqualTo(UiStrings.OpenInDefaultTextEditorNotFound));

                changed.Clear();
                view.CloseFile();
                Assert.Multiple(() =>
                {
                    Assert.That(view.HasTabs, Is.False);
                    Assert.That(view.CanOpenInDefaultTextEditor, Is.False);
                    Assert.That(changed, Does.Contain(nameof(MainWindowViewModel.CanOpenInDefaultTextEditor)));
                });

                var invokedWithoutTab = false;
                view.OpenFileInDefaultTextEditorAsync = (_, _) =>
                {
                    invokedWithoutTab = true;
                    return Task.FromResult(DefaultTextEditorOpenResult.Success);
                };
                await view.OpenInDefaultTextEditorAsync();
                Assert.That(invokedWithoutTab, Is.False);
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void ViewModelDisablesOpenInDefaultTextEditorInWelcomeAndEmptyWorkspaceStates() =>
        SingleThreadTestContext.Run(async () =>
    {
        var temp = Directory.CreateTempSubdirectory("codeview-open-editor-empty-");
        try
        {
            await WithViewModelAsync(temp.FullName, [], view =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(view.IsWelcomeVisible, Is.True);
                    Assert.That(view.CanOpenInDefaultTextEditor, Is.False);
                });
                return Task.CompletedTask;
            });

            await WithViewModelAsync(temp.FullName, [temp.FullName], view =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(view.HasWorkspace, Is.True);
                    Assert.That(view.HasTabs, Is.False);
                    Assert.That(view.CanOpenInDefaultTextEditor, Is.False);
                });
                return Task.CompletedTask;
            });
        }
        finally { temp.Delete(recursive: true); }
    });

    [Test]
    public void ResourcesAndXamlExposeOpenInDefaultTextEditorItemsWithoutShortcuts()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UiStrings.OpenInDefaultTextEditor, Is.EqualTo("既定のテキストエディタで開く"));
            Assert.That(UiStrings.OpenInDefaultTextEditorNotFound, Is.Not.Empty);
            Assert.That(UiStrings.OpenInDefaultTextEditorFailed, Is.Not.Empty);
        });

        var root = FindRepositoryRoot();
        var mainAxamlPath = Path.Combine(root, "src", "codeView", "Presentation", "MainWindow.axaml");
        var mainDoc = XDocument.Load(mainAxamlPath);
        var fileOpenMenu = mainDoc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "OpenInDefaultTextEditorMenu");
        var contextOpenMenu = mainDoc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "EditorContextOpenInDefaultTextEditor");

        var paneAxamlPath = Path.Combine(root, "src", "codeView", "Presentation", "EditorPaneControl.axaml");
        var paneDoc = XDocument.Load(paneAxamlPath);
        var paneContextOpenMenu = paneDoc.Descendants().SingleOrDefault(e =>
            e.Name.LocalName == "MenuItem"
            && (string?)e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name") == "PaneEditorContextOpenInDefaultTextEditor");

        Assert.Multiple(() =>
        {
            Assert.That(fileOpenMenu, Is.Not.Null);
            Assert.That((string?)fileOpenMenu!.Attribute("Header"), Is.EqualTo("{resources:UiText OpenInDefaultTextEditor}"));
            Assert.That((string?)fileOpenMenu.Attribute("IsEnabled"), Is.EqualTo("{Binding CanOpenInDefaultTextEditor}"));
            Assert.That(fileOpenMenu.Attribute("InputGesture"), Is.Null);

            Assert.That(contextOpenMenu, Is.Not.Null);
            Assert.That((string?)contextOpenMenu!.Attribute("Header"), Is.EqualTo("{resources:UiText OpenInDefaultTextEditor}"));
            Assert.That(contextOpenMenu.Attribute("InputGesture"), Is.Null);

            Assert.That(paneContextOpenMenu, Is.Not.Null);
            Assert.That((string?)paneContextOpenMenu!.Attribute("Header"), Is.EqualTo("{resources:UiText OpenInDefaultTextEditor}"));
            Assert.That(paneContextOpenMenu.Attribute("InputGesture"), Is.Null);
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
