using System.Text;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class MainWindowViewModelTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void RecentHistoryRecordsSuccessfulOpensAndReopensAfterRestart() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-recent-window-");
        var workspace = root.CreateSubdirectory("workspace").FullName;
        var source = Path.Combine(workspace, "Source.cs");
        var missing = Path.Combine(workspace, "Missing.cs");
        var history = new RecentHistoryStore(Path.Combine(root.FullName, "user", "codeview.recent.json"));
        await File.WriteAllTextAsync(source, "class Source {}");
        try
        {
            var firstFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await WithWindowAsync([workspace, missing, source], view =>
            {
                Assert.That(view.RecentItems.Select(item => item.FullPath), Is.EqualTo(new[] { source, workspace }));
                Assert.That(view.RecentItems.Select(item => item.IsFolder), Is.EqualTo(new[] { false, true }));
                Assert.That(view.IsWelcomeVisible, Is.False);
                return Task.CompletedTask;
            }, firstFrames);
            await WithWindowAsync([], async view =>
            {
                Assert.That(view.IsWelcomeVisible, Is.True);
                Assert.That(view.HasRecentItems, Is.True);
                Assert.That(view.HasRecentFolders, Is.True);
                Assert.That(view.HasRecentFiles, Is.True);
                Assert.That(view.RecentFolders.Select(item => item.FullPath), Is.EqualTo(new[] { workspace }));
                Assert.That(view.RecentFiles.Select(item => item.FullPath), Is.EqualTo(new[] { source }));
                await view.ReopenRecentAsync(view.RecentFiles[0]);
                await view.PendingWork;
                Assert.That(view.HasDocument, Is.True);
                view.CloseFile();
                File.Delete(source);
                await view.ReopenRecentAsync(view.RecentFiles[0]);
                await view.PendingWork;
                Assert.That(view.HasDocument, Is.False);
                Assert.That(view.RecentItems.Select(item => item.FullPath), Does.Contain(source));
                view.CloseFile();
                await view.RemoveRecentAsync(source);
                Assert.That(view.RecentItems.Select(item => item.FullPath), Is.EqualTo(new[] { workspace }));
                Assert.That(view.HasRecentFiles, Is.False);
                Assert.That(view.HasRecentFolders, Is.True);
                await view.RemoveRecentAsync(null);
                Assert.That(view.HasRecentItems, Is.False);
                Assert.That(view.HasRecentFolders, Is.False);
                Assert.That(view.HasRecentFiles, Is.False);
                Assert.That(await history.LoadAsync(default), Is.Empty);
            });
        }
        finally { root.Delete(recursive: true); }

        async Task WithWindowAsync(string[] args, Func<MainWindowViewModel, Task> verify,
            TaskCompletionSource? firstFrames = null)
        {
            var access = new SourceAccess();
            using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
            var settings = new SettingsStore(new(Path.Combine(root.FullName, "portable.json"),
                Path.Combine(root.FullName, "user.json")));
            var view = new MainWindowViewModel(operations, settings, YieldTreeAsync, recentHistory: history);
            try
            {
                await view.InitializeAsync(args, firstFrames?.Task);
                if (firstFrames is not null)
                {
                    Assert.That(view.HasDocument, Is.True);
                    Assert.That(view.RecentWork.IsCompleted, Is.False);
                    firstFrames.SetResult();
                }
                await view.PendingWork;
                await verify(view);
            }
            finally
            {
                view.Stop();
                firstFrames?.TrySetResult();
                await view.PendingWork;
            }
        }
    });

    [Test]
    public void WelcomeIsVisibleOnlyWithoutTabsOrWorkspace() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-welcome-");
        var access = new SourceAccess();
        using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
        var view = new MainWindowViewModel(operations, new SettingsStore(new(
            Path.Combine(root.FullName, "portable.json"), Path.Combine(root.FullName, "user.json"))),
            YieldTreeAsync);
        try
        {
            await view.InitializeAsync([]);
            Assert.That(view.IsWelcomeVisible, Is.True);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.False);
            Assert.That(view.OpenFolderShortcutLabel, Is.EqualTo(OperatingSystem.IsMacOS() ? "⌘⇧O" : "Ctrl+Shift+O"));
            Assert.That(view.OpenFileShortcutLabel, Is.EqualTo(OperatingSystem.IsMacOS() ? "⌘O" : "Ctrl+O"));
            Assert.That(view.SearchWorkspaceShortcutLabel, Is.EqualTo(OperatingSystem.IsMacOS() ? "⌘⇧F" : "Ctrl+Shift+F"));

            await view.OpenFilesAsync([root.FullName], OpenOrigin.Menu);
            Assert.That(view.HasDocument, Is.False);
            Assert.That(view.IsWelcomeVisible, Is.False);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.True);
            view.CloseWorkspace();
            Assert.That(view.IsWelcomeVisible, Is.True);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.False);

            var binary = Path.Combine(root.FullName, "binary.dat");
            await File.WriteAllBytesAsync(binary, [0, 1, 0, 2]);
            await view.OpenFilesAsync([binary], OpenOrigin.Menu);
            Assert.That(view.HasTabs, Is.True);
            Assert.That(view.HasDocument, Is.False);
            Assert.That(view.IsWelcomeVisible, Is.False);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.True);
            view.CloseFile();
            Assert.That(view.IsWelcomeVisible, Is.True);
            Assert.That(view.IsEmptyWorkspaceVisible, Is.False);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
            root.Delete(recursive: true);
        }
    });

    [Test]
    public void WelcomeRecentBoundariesCoverEmptySingleKindAndMaxItemsPerKind() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-welcome-bounds-");
        var historyPath = Path.Combine(root.FullName, "user", "codeview.recent.json");
        var history = new RecentHistoryStore(historyPath);
        try
        {
            var access = new SourceAccess();
            using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
            var settings = new SettingsStore(new(
                Path.Combine(root.FullName, "portable.json"), Path.Combine(root.FullName, "user.json")));
            var view = new MainWindowViewModel(operations, settings, YieldTreeAsync, recentHistory: history);
            try
            {
                // 境界値: 履歴0件
                await view.InitializeAsync([]);
                await view.PendingWork;
                Assert.That(view.IsWelcomeVisible, Is.True);
                Assert.That(view.HasRecentItems, Is.False);
                Assert.That(view.HasRecentFolders, Is.False);
                Assert.That(view.HasRecentFiles, Is.False);

                // 境界値: フォルダのみ
                var firstFolder = root.CreateSubdirectory("folder-0").FullName;
                await view.OpenFilesAsync([firstFolder], OpenOrigin.Menu);
                await view.PendingWork;
                Assert.That(view.HasRecentItems, Is.True);
                Assert.That(view.HasRecentFolders, Is.True);
                Assert.That(view.HasRecentFiles, Is.False);

                // 異常系: 初期画面が非表示の間の ReopenRecentAsync は無視される
                var folderItem = view.RecentFolders[0];
                await view.ReopenRecentAsync(folderItem);
                await view.PendingWork;
                Assert.That(view.IsWelcomeVisible, Is.False);
                Assert.That(view.IsEmptyWorkspaceVisible, Is.True);

                // 境界値: フォルダ6件・ファイル6件を開いても種別ごと最大5件（合計10件）に制限される
                for (var i = 1; i <= RecentHistoryStore.MaximumItemsPerKind; i++)
                {
                    var dir = root.CreateSubdirectory($"folder-{i}").FullName;
                    await view.OpenFilesAsync([dir], OpenOrigin.Menu);
                    await view.PendingWork;
                }
                for (var i = 0; i <= RecentHistoryStore.MaximumItemsPerKind; i++)
                {
                    var file = Path.Combine(root.FullName, $"file-{i}.cs");
                    await File.WriteAllTextAsync(file, $"class C{i} {{}}");
                    await view.OpenFilesAsync([file], OpenOrigin.Menu);
                    await view.PendingWork;
                    view.CloseFile();
                }
                view.CloseWorkspace();
                Assert.That(view.IsWelcomeVisible, Is.True);
                Assert.That(view.RecentFolders, Has.Count.EqualTo(RecentHistoryStore.MaximumItemsPerKind));
                Assert.That(view.RecentFiles, Has.Count.EqualTo(RecentHistoryStore.MaximumItemsPerKind));
                Assert.That(view.RecentItems, Has.Count.EqualTo(RecentHistoryStore.MaximumItems));

                // 境界値: フォルダ履歴をすべて削除するとファイルのみになる
                foreach (var folder in view.RecentFolders.ToArray())
                    await view.RemoveRecentAsync(folder.FullPath);
                Assert.That(view.HasRecentFolders, Is.False);
                Assert.That(view.HasRecentFiles, Is.True);
                Assert.That(view.HasRecentItems, Is.True);

                // 異常系: 停止後は ReopenRecentAsync / RemoveRecentAsync を無視する
                var remainingFile = view.RecentFiles[0];
                view.Stop();
                await view.PendingWork;
                await view.ReopenRecentAsync(remainingFile);
                await view.RemoveRecentAsync(remainingFile.FullPath);
                Assert.That(view.HasDocument, Is.False);
                Assert.That(view.RecentFiles, Has.Count.EqualTo(RecentHistoryStore.MaximumItemsPerKind));
            }
            finally
            {
                view.Stop();
                await view.PendingWork;
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    });

    [Test]
    public void SavedExclusionsApplyOnNextStartupAndUnchangedSettingsDoNotWrite() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-save-restart-").FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        Directory.CreateDirectory(Path.Combine(workspace, "skip"));
        var locations = new SettingsLocations(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"));
        try
        {
            await UseViewAsync(async view =>
            {
                Assert.That(view.EditableSettings, Is.Not.Null);
                Assert.That(File.Exists(locations.UserFile), Is.False);
                await view.SaveExcludedNamesAsync(SettingsSnapshot.Default.ExcludedDirectoryNames.ToArray());
                Assert.That(File.Exists(locations.UserFile), Is.False);
                await view.SaveExcludedNamesAsync(["skip"]);
                Assert.That(view.Status, Does.Contain("再起動後"));
                Assert.That(view.FileTree.Rows.Select(row => row.Name), Does.Contain("skip"));
            });
            await UseViewAsync(view =>
            {
                Assert.That(view.FileTree.Rows.Select(row => row.Name), Does.Not.Contain("skip"));
                Assert.That(view.EditableSettings?.ExcludedDirectoryNames, Is.EqualTo(new[] { "skip" }));
                return Task.CompletedTask;
            });
        }
        finally { Directory.Delete(root, true); }

        async Task UseViewAsync(Func<MainWindowViewModel, Task> verify)
        {
            var access = new SourceAccess();
            using var operations = new AppOperations(new FileReader(access), new AvaloniaEditDocumentAdapter(), new DirectoryReader(access));
            var view = new MainWindowViewModel(operations, new SettingsStore(locations), YieldTreeAsync);
            try
            {
                await view.InitializeAsync([workspace]);
                await verify(view);
            }
            finally
            {
                view.Stop();
                await view.PendingWork;
            }
        }
    });
    [Test]
    public void ShutdownWaitsForManualRefreshAndCannotRestoreWorkspace() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-refresh-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "first");
        Directory.CreateDirectory(folder);
        using var source = new CodeView.Tests.Operations.WorkspaceTests.ControlledSource();
        using var operations = new AppOperations(new FileReader(source), new AvaloniaEditDocumentAdapter(), new DirectoryReader(source));
        var viewModel = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))), YieldTreeAsync);
        Task refresh = Task.CompletedTask;
        try
        {
            await viewModel.InitializeAsync([folder]);
            source.DelayResolution = true;
            refresh = viewModel.RefreshWorkspaceAsync();
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            viewModel.Stop();
            var pending = viewModel.PendingWork;
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(viewModel.HasWorkspace, Is.False);
            source.Release.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await refresh;
            Assert.That(viewModel.HasWorkspace, Is.False);
        }
        finally
        {
            source.Release.Set();
            viewModel.Stop();
            await refresh;
            await viewModel.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [Test]
    public void QueuedFolderWaitsForSettingsAndMixedInputUsesFirstFolder() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-folder-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "skip"));
        Directory.CreateDirectory(Path.Combine(root, "second"));
        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var portable = Path.Combine(root, "settings.json");
        var viewModel = new MainWindowViewModel(operations, new SettingsStore(new(portable, Path.Combine(root, "user.json"))), YieldTreeAsync);
        try
        {
            await File.WriteAllTextAsync(portable, "{\"schemaVersion\":1,\"excludedDirectoryNames\":[\"skip\"]}");
            var file = Path.Combine(root, "body.cs");
            await File.WriteAllTextAsync(file, "class Body { }");
            await viewModel.OpenFilesAsync([root, file, Path.Combine(root, "second")], OpenOrigin.Menu);
            Assert.That(operations.Workspace, Is.Null);
            Assert.That(viewModel.Document, Is.Null);
            await viewModel.InitializeAsync([]);
            Assert.That(viewModel.WorkspacePath, Is.EqualTo(root));
            Assert.That(viewModel.CanSearchWorkspace, Is.True);
            Assert.That(operations.Workspace!.RootListing!.Entries.Select(e => e.Name), Does.Not.Contain("skip"));
            Assert.That(viewModel.Document!.Text, Is.EqualTo("class Body { }"));
            Assert.That(viewModel.Status, Does.Contain("後続のフォルダ1件"));
            var row = viewModel.FileTree.Rows.First(row => row.Name == "body.cs");
            viewModel.CloseFile();
            await viewModel.ActivateTreeRowAsync(row);
            Assert.That(viewModel.Document!.Text, Is.EqualTo("class Body { }"));
            viewModel.IsTreeVisible = false;
            Assert.That(viewModel.IsTreeVisible, Is.False);
            Assert.That(viewModel.FileTree.Rows, Is.Not.Empty);
            viewModel.IsTreeVisible = true;
            var document = viewModel.Document;
            var before = operations.Workspace.RootListing.Entries.Count;
            await File.WriteAllTextAsync(Path.Combine(root, "added.cs"), "// added");
            await viewModel.RefreshWorkspaceAsync();
            Assert.That(operations.Workspace!.RootListing!.Entries, Has.Count.EqualTo(before + 1));
            Assert.That(viewModel.Document, Is.SameAs(document));
            await viewModel.OpenFilesAsync([Path.Combine(root, "second")], OpenOrigin.Menu);
            Assert.That(viewModel.WorkspacePath, Is.EqualTo(Path.Combine(root, "second")));
            Assert.That(viewModel.CanSearchWorkspace, Is.True);
            Assert.That(viewModel.FileTree.Rows, Is.Empty);
            Assert.That(viewModel.HasTabs, Is.False);
            Assert.That(viewModel.Document, Is.Null);
            Assert.That(viewModel.IsEmptyWorkspaceVisible, Is.True);
            viewModel.CloseWorkspace();
            Assert.That(viewModel.HasWorkspace, Is.False);
            Assert.That(viewModel.FileTree.Rows, Is.Empty);
            await viewModel.ActivateTreeRowAsync(row);
            Assert.That(viewModel.CanSearchWorkspace, Is.False);
            Assert.That(viewModel.Document, Is.Null);
            await viewModel.OpenFilesAsync([file], OpenOrigin.Menu);
            var reopenedDocument = viewModel.Document;
            Assert.That(reopenedDocument, Is.Not.Null);
            viewModel.CloseWorkspace();
            Assert.That(viewModel.Document, Is.SameAs(reopenedDocument));
            await viewModel.OpenFilesAsync([root], OpenOrigin.Menu);
            Assert.That(viewModel.Document, Is.SameAs(reopenedDocument));
            viewModel.CloseFile();
            Assert.That(viewModel.HasWorkspace, Is.True);
        }
        finally { viewModel.Stop(); await viewModel.PendingWork; Directory.Delete(root, true); }
    });

    [TestCase(false)]
    [TestCase(true)]
    public void BatchOpenPreservesFailureSummaryAfterSuccessfulFile(bool binaryFirst) => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-open-summary-").FullName;
        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var view = new MainWindowViewModel(operations, new SettingsStore(new(Path.Combine(root, "portable.json"),
            Path.Combine(root, "user.json"))), YieldTreeAsync);
        try
        {
            var secondFolder = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var binary = Path.Combine(root, "binary.dat");
            var missing = Path.Combine(root, "missing.txt");
            var valid = Path.Combine(root, "valid.txt");
            await File.WriteAllBytesAsync(binary, [0, 1, 0, 2]);
            await File.WriteAllTextAsync(valid, "valid body");
            string[] paths = binaryFirst ? [binary, missing, root, secondFolder, valid] : [missing, binary, root, secondFolder, valid];
            await view.InitializeAsync(paths);

            Assert.That(view.Document!.Text, Is.EqualTo("valid body"));
            Assert.That(view.WorkspacePath, Is.EqualTo(root));
            Assert.That(view.Status, Does.Contain("開けなかった項目 2件")
                .And.Contain(binaryFirst ? "バイナリのため表示できません" : "パスが見つかりません")
                .And.Contain("後続のフォルダ1件"));

            await view.OpenFilesAsync([valid], OpenOrigin.Menu);
            Assert.That(view.Status, Is.Empty);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
            Directory.Delete(root, true);
        }
    });

    [TestCase(EncodingChoice.Utf8)]
    [TestCase(EncodingChoice.Cp932)]
    [TestCase(EncodingChoice.Utf16Le)]
    [TestCase(EncodingChoice.Utf16Be)]
    [TestCase(EncodingChoice.Utf32Le)]
    [TestCase(EncodingChoice.Utf32Be)]
    public void ManualEncodingRetriesFailedOpenAndReloadPreservesChoice(EncodingChoice choice) => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-encoding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var viewModel = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))), YieldTreeAsync);
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = choice switch
            {
                EncodingChoice.Utf8 => new UTF8Encoding(false, true),
                EncodingChoice.Cp932 => Encoding.GetEncoding(932),
                EncodingChoice.Utf16Le => new UnicodeEncoding(false, false, true),
                EncodingChoice.Utf16Be => new UnicodeEncoding(true, false, true),
                EncodingChoice.Utf32Le => new UTF32Encoding(false, false, true),
                EncodingChoice.Utf32Be => new UTF32Encoding(true, false, true),
                _ => throw new ArgumentOutOfRangeException(nameof(choice))
            };
            var file = Path.Combine(root, "source.txt");
            var original = encoding.GetBytes("日本語\r\n末尾");
            await File.WriteAllBytesAsync(file, original);
            Assert.That(viewModel.CanReopenEncoding, Is.False);
            await viewModel.InitializeAsync([file]);
            Assert.That(viewModel.CanReopenEncoding, Is.True);
            await viewModel.ReopenEncodingAsync(choice);
            Assert.That(viewModel.Document!.Text, Is.EqualTo("日本語\r\n末尾"));
            Assert.That(viewModel.EncodingName, Is.EqualTo(choice switch
            {
                EncodingChoice.Cp932 => "Shift_JIS（CP932）",
                EncodingChoice.Utf16Le => "UTF-16 LE",
                EncodingChoice.Utf16Be => "UTF-16 BE",
                EncodingChoice.Utf32Le => "UTF-32 LE",
                EncodingChoice.Utf32Be => "UTF-32 BE",
                _ => "UTF-8"
            }));
            viewModel.SetPosition(2, 3);
            (int Line, int Column) restored = default;
            viewModel.RestoreCaret += (line, column) => restored = (line, column);
            await viewModel.ReloadAsync();
            Assert.That(viewModel.Document.Text, Is.EqualTo("日本語\r\n末尾"));
            Assert.That(restored, Is.EqualTo((2, 3)));
            Assert.That(await File.ReadAllBytesAsync(file), Is.EqualTo(original));
            await File.WriteAllBytesAsync(file, encoding.GetBytes("短"));
            await viewModel.ReloadAsync();
            Assert.That(viewModel.Document.Text, Is.EqualTo("短"));
            Assert.That(restored, Is.EqualTo((1, 2)));
            await File.WriteAllBytesAsync(file, []);
            await viewModel.ReloadAsync();
            Assert.That(viewModel.HasDocument, Is.True);
            Assert.That(viewModel.Document.Text, Is.Empty);
            Assert.That(restored, Is.EqualTo((1, 1)));
            viewModel.CloseFile();
            Assert.That(viewModel.CanReopenEncoding, Is.False);
            await viewModel.ReopenEncodingAsync(choice);
            Assert.That(viewModel.Document, Is.Null);
        }
        finally { viewModel.Stop(); Directory.Delete(root, true); }
    });

    [Test]
    public void FailedEncodingChangePreservesBodyPositionAndPreviousChoice() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-encoding-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var viewModel = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))), YieldTreeAsync);
        try
        {
            var file = Path.Combine(root, "source.txt");
            await File.WriteAllTextAsync(file, "abc\n日本語", new UTF8Encoding(true));
            await viewModel.InitializeAsync([file]);
            viewModel.SetPosition(int.MaxValue, int.MaxValue);
            var previous = viewModel.Document;
            await viewModel.ReopenEncodingAsync(EncodingChoice.Utf16Be);
            Assert.That(viewModel.Document, Is.SameAs(previous));
            Assert.That(viewModel.EncodingName, Is.EqualTo("UTF-8"));
            Assert.That(viewModel.Position, Is.EqualTo("行 2, 列 4"));
            Assert.That(viewModel.Status, Does.Contain("文字コード"));
            await viewModel.ReloadAsync();
            Assert.That(viewModel.Document, Is.Not.SameAs(previous));
            Assert.That(viewModel.Document!.Text, Is.EqualTo("abc\n日本語"));
            viewModel.SetPosition(int.MinValue, int.MinValue);
            Assert.That(viewModel.Position, Is.EqualTo("行 1, 列 1"));
            await viewModel.ReopenEncodingAsync(EncodingChoice.Auto);
            Assert.That(viewModel.EncodingName, Is.EqualTo("UTF-8"));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => viewModel.ReopenEncodingAsync((EncodingChoice)999));
        }
        finally { viewModel.Stop(); Directory.Delete(root, true); }
    });

    [Test]
    public void StartupPathsMenuOpenReloadAndCloseUseTheSameReadonlyPipeline() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-viewmodel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var operations = new AppOperations(new FileReader(new SourceAccess()), new AvaloniaEditDocumentAdapter(), new DirectoryReader(new SourceAccess()));
        var viewModel = new MainWindowViewModel(operations,
            new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))), YieldTreeAsync);
        try
        {
            var file = Path.Combine(root, "source.cs");
            await File.WriteAllTextAsync(file, "class Original { }");
            Assert.That(viewModel.HasDocument, Is.False);
            await viewModel.InitializeAsync([file]);
            Assert.That(viewModel.HasDocument, Is.True);
            Assert.That(viewModel.Document!.Text, Is.EqualTo("class Original { }"));
            Assert.That(viewModel.FilePath, Is.EqualTo(file));
            Assert.That(viewModel.EncodingName, Is.EqualTo("UTF-8"));
            await viewModel.InitializeAsync([Path.Combine(root, "ignored.cs")]);
            Assert.That(viewModel.Document.Text, Is.EqualTo("class Original { }"));
            await viewModel.OpenFilesAsync([Path.Combine(root, "missing.cs")], OpenOrigin.Menu);
            Assert.That(viewModel.Document.Text, Is.EqualTo("class Original { }"));
            Assert.That(viewModel.Status, Does.Contain("見つかりません"));
            await File.WriteAllTextAsync(file, "class Reloaded { }");
            await viewModel.ReloadAsync();
            Assert.That(viewModel.Document.Text, Is.EqualTo("class Reloaded { }"));
            viewModel.CloseFile();
            Assert.That(viewModel.HasDocument, Is.False);
            Assert.That(viewModel.Document, Is.Null);
            Assert.That(viewModel.FilePath, Is.Empty);
            Assert.That(operations.CurrentFile, Is.Null);
            viewModel.Stop();
            await viewModel.OpenFilesAsync([file], OpenOrigin.Menu);
            Assert.That(viewModel.Document, Is.Null);
            await viewModel.PendingWork;
        }
        finally
        {
            viewModel.Stop();
            Directory.Delete(root, true);
        }
    });
}
