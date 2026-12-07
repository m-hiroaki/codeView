using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class SymbolJumpTreeSyncTests
{
    private static async Task YieldTreeAsync() => await Task.Yield();

    [Test]
    public void TryGetRelativeSegmentsHandlesNestedPathsInvalidInputsAndBoundaries()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tree-sync-seg-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var nestedFile = Path.Combine(root, "src", "nested", "Target.cs");
            var directFile = Path.Combine(root, "Program.cs");
            var siblingFile = Path.Combine(Path.GetDirectoryName(root)!, "other", "Outside.cs");
            var parentDir = Path.GetDirectoryName(root)!;

            Assert.Multiple(() =>
            {
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, nestedFile, out var nestedSegments), Is.True);
                Assert.That(nestedSegments, Is.EqualTo(new[] { "src", "nested", "Target.cs" }));

                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root + Path.DirectorySeparatorChar, directFile, out var directSegments), Is.True);
                Assert.That(directSegments, Is.EqualTo(new[] { "Program.cs" }));

                Assert.That(FileTreeViewModel.TryGetRelativeSegments(null, nestedFile, out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments("", nestedFile, out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, "   ", out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, root, out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, parentDir, out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, siblingFile, out _), Is.False);
                Assert.That(FileTreeViewModel.TryGetRelativeSegments(root, "bad\0path", out _), Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void DefinitionAndReferenceJumpsRevealNestedFilesWhilePlainSearchAndHiddenTreeSkipSync() =>
        SingleThreadTestContext.Run(async () =>
        {
            var tempRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tree-sync-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var workspace = LspFilePath.Resolve(Directory.CreateDirectory(Path.Combine(tempRoot, "repo")).FullName);
                var subDir = Directory.CreateDirectory(Path.Combine(workspace, "src", "nested")).FullName;
                var excludedDir = Directory.CreateDirectory(Path.Combine(workspace, ".git", "hidden")).FullName;
                var entryPath = Path.Combine(workspace, "Entry.cs");
                var targetPath = Path.Combine(subDir, "Target.cs");
                var excludedPath = Path.Combine(excludedDir, "Ignored.cs");
                var outsidePath = Path.Combine(LspFilePath.Resolve(tempRoot), "Outside.cs");

                await File.WriteAllTextAsync(entryPath, "class Entry { void Call() { Target t; PlainMarker(); } }");
                await File.WriteAllTextAsync(targetPath, "class Target { void CallFromTarget() { Entry e; } }");
                await File.WriteAllTextAsync(excludedPath, "// Target ignored");
                await File.WriteAllTextAsync(outsidePath, "class Outside { /* Target */ }");

                var source = new SourceAccess();
                using var operations = new AppOperations(new(source), new AvaloniaEditDocumentAdapter(), new(source));
                var settings = new SettingsStore(new(
                    Path.Combine(tempRoot, "portable.json"),
                    Path.Combine(tempRoot, "settings.json")));
                var trailStore = new ReadingTrailStore(Path.Combine(tempRoot, "trail"));
                var view = new MainWindowViewModel(operations, settings, YieldTreeAsync, readingTrailStore: trailStore);
                var revealedRows = new List<FileTreeRow>();
                view.TreeRowRevealed += row => revealedRows.Add(row);

                try
                {
                    await view.InitializeAsync([workspace, entryPath]);
                    Assert.That(view.FileTree.Rows.Select(r => r.Name), Does.Contain("src"));
                    Assert.That(view.FileTree.Rows.Any(r => r.Name == "Target.cs"), Is.False);

                    // 1. F12 single definition auto-jump reveals nested file in expanded FileTree.
                    var entryText = await File.ReadAllTextAsync(entryPath);
                    var targetCaret = entryText.IndexOf("Target", StringComparison.Ordinal);
                    await view.FindDefinitionsAsync(targetCaret, targetCaret, 0);
                    await view.PendingWork;

                    Assert.Multiple(() =>
                    {
                        Assert.That(view.FilePath, Is.EqualTo(targetPath));
                        Assert.That(view.FileTree.SelectedRow?.Node.Entry.Path.FullPath, Is.EqualTo(targetPath));
                        Assert.That(view.FileTree.Rows.Any(r => r.Name == "nested" && r.Node.IsExpanded), Is.True);
                        Assert.That(revealedRows.LastOrDefault()?.Node.Entry.Path.FullPath, Is.EqualTo(targetPath));
                    });

                    // Collapse 'src' and open a different tab, then run F1 reference search jump back to Entry.cs / Target.cs.
                    var srcRow = view.FileTree.Rows.Single(r => r.Name == "src");
                    view.CollapseTreeRow(srcRow);
                    Assert.That(view.FileTree.Rows.Any(r => r.Name == "Target.cs"), Is.False);

                    await view.FindReferencesAsync(targetCaret, targetCaret, 0);
                    await view.SearchPanel.PendingWork;
                    var nestedRefRow = view.SearchPanel.Rows.Single(r => r.FullPath == targetPath);
                    await view.ActivateSearchResultAsync(nestedRefRow);
                    await view.PendingWork;

                    Assert.Multiple(() =>
                    {
                        Assert.That(view.FileTree.SelectedRow?.Node.Entry.Path.FullPath, Is.EqualTo(targetPath));
                        Assert.That(view.FileTree.Rows.Any(r => r.Name == "Target.cs"), Is.True);
                    });

                    // 2. Plain workspace text search jump must NOT alter FileTree selection or expand directories.
                    view.CollapseTreeRow(view.FileTree.Rows.Single(r => r.Name == "src"));
                    var entryRow = view.FileTree.Rows.Single(r => r.Name == "Entry.cs");
                    view.FileTree.SelectedRow = entryRow;
                    revealedRows.Clear();

                    view.SearchPanel.Query = "CallFromTarget";
                    await view.SearchPanel.StartAsync();
                    var plainRow = view.SearchPanel.Rows.Single(r => r.FullPath == targetPath);
                    await view.ActivateSearchResultAsync(plainRow);
                    await view.PendingWork;

                    Assert.Multiple(() =>
                    {
                        Assert.That(view.FilePath, Is.EqualTo(targetPath));
                        Assert.That(view.FileTree.SelectedRow, Is.SameAs(entryRow));
                        Assert.That(view.FileTree.Rows.Any(r => r.Name == "Target.cs"), Is.False);
                        Assert.That(revealedRows, Is.Empty);
                    });

                    // 3. When FileTree is hidden (IsTreeVisible == false), F12 must NOT expand hidden folders.
                    view.IsTreeVisible = false;
                    await view.OpenFilesAsync([entryPath], OpenOrigin.Menu);
                    await view.FindDefinitionsAsync(targetCaret, targetCaret, 0);
                    await view.PendingWork;

                    Assert.Multiple(() =>
                    {
                        Assert.That(view.FilePath, Is.EqualTo(targetPath));
                        Assert.That(view.FileTree.SelectedRow, Is.SameAs(entryRow));
                        Assert.That(view.FileTree.Rows.Any(r => r.Name == "Target.cs"), Is.False);
                        Assert.That(revealedRows, Is.Empty);
                    });
                    view.IsTreeVisible = true;

                    // 4. Excluded or outside paths fail gracefully without errors or partial selection.
                    var outsideSegmentsResult = await view.FileTree.RevealPathAsync(["Outside.cs"], () => true);
                    Assert.That(outsideSegmentsResult, Is.Null);
                    var excludedSegmentsResult = await view.FileTree.RevealPathAsync([".git", "hidden", "Ignored.cs"], () => true);
                    Assert.That(excludedSegmentsResult, Is.Null);
                }
                finally
                {
                    view.Stop();
                    await view.PendingWork;
                }
            }
            finally
            {
                Directory.Delete(tempRoot, true);
            }
        });
}
