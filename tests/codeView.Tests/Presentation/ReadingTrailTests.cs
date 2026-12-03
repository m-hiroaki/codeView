using System.Text;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Settings;

namespace CodeView.Tests.Presentation;

internal sealed class ReadingTrailTests
{
    [Test]
    public void ReturningAndJumpingAgainPreservesBothBranches()
    {
        var trail = new ReadingTrail();
        var a = Location("a.cs");
        var b = Location("b.cs");
        var c = Location("c.cs");
        trail.Start(a);
        _ = trail.Jump(a, b, TrailKind.Definition);
        var first = trail.Jump(b, c, TrailKind.Reference)!.Value;
        trail.SetCurrent(first.From);
        var second = trail.Jump(b, c with { Position = new(10, 3) }, TrailKind.Search)!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(first.From, Is.EqualTo(second.From));
            Assert.That(first.To, Is.Not.EqualTo(second.To));
            Assert.That(trail.Nodes.Select(node => node.Parent), Is.EqualTo(new[] { -1, 0, 1, 1 }));
        });
        trail.Stop();
        Assert.That(trail.Jump(c, a, TrailKind.Definition), Is.Null);
        Assert.That(trail.Nodes, Has.Count.EqualTo(4));
    }

    [Test]
    public void LimitStopsRecordingAndPreservesExistingNodes()
    {
        var trail = new ReadingTrail();
        trail.Start(Location("start.cs"));
        for (var i = 1; i <= ReadingTrail.NodeLimit; i++) trail.Open(Location($"file-{i}.cs"));
        Assert.Multiple(() =>
        {
            Assert.That(trail.AtLimit, Is.True);
            Assert.That(trail.IsRecording, Is.False);
            Assert.That(trail.Nodes, Has.Count.EqualTo(ReadingTrail.NodeLimit));
        });
    }

    [TestCase("../file.cs")]
    [TestCase("/file.cs")]
    [TestCase("a/../file.cs")]
    [TestCase("a\\file.cs")]
    [TestCase("C:/file.cs")]
    public void RejectsPathsThatCouldEscapeTheWorkspace(string path) =>
        Assert.That(ReadingTrail.ValidRelativePath(path), Is.False);

    [Test]
    public void SavesVersionedForksAndRejectsAStaleWriter() => WithFolder(async (workspace, storeDirectory) =>
    {
        var store = new ReadingTrailStore(storeDirectory);
        var secondStore = new ReadingTrailStore(storeDirectory);
        var trail = new ReadingTrail();
        trail.Start(Location("a.cs"));
        trail.Jump(Location("a.cs"), Location("b.cs"), TrailKind.Definition);
        trail.SetCurrent(0);
        trail.Jump(Location("a.cs"), Location("c.cs"), TrailKind.Search);
        Assert.That((await store.LoadAsync(workspace, default)).Nodes, Is.Empty);
        Assert.That(Directory.Exists(storeDirectory), Is.False);
        var version = await store.SaveAsync(workspace, trail.Nodes, null, [], default);
        var after = await secondStore.LoadAsync(workspace, default);
        Assert.That(after.Nodes, Is.EqualTo(trail.Nodes));
        Assert.That(after.Hash, Is.EqualTo(version));
        Assert.ThrowsAsync<IOException>(() => store.SaveAsync(workspace, trail.Nodes.Take(1).ToArray(), null, [], default));
        Assert.That((await secondStore.LoadAsync(workspace, default)).Nodes, Is.EqualTo(trail.Nodes));
        Assert.That((await store.LoadAsync(Path.Combine(workspace, "other"), default)).Nodes, Is.Empty);
    });

    [TestCase("{")]
    [TestCase("{\"version\":2,\"root\":\"id\",\"nodes\":[]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[0,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\"]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"../a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\"]]}")]
    public void RejectsCorruptUnknownOrUnsafeDocuments(string json) =>
        Assert.Throws<InvalidDataException>(() => ReadingTrailStore.Parse(Encoding.UTF8.GetBytes(json), "id"));

    [Test]
    public void RefusesToSaveInsideTheReadOnlyWorkspace() => WithFolder((workspace, _) =>
    {
        var store = new ReadingTrailStore(Path.Combine(workspace, "inside"));
        Assert.ThrowsAsync<IOException>(() => store.SaveAsync(workspace, [], null, [], default));
        Assert.That(Directory.Exists(Path.Combine(workspace, "inside")), Is.False);
        return Task.CompletedTask;
    });

    [Test]
    public void PreservesUnreadableStorageAndRejectsLinkedTargets() => WithFolder(async (workspace, storeDirectory) =>
    {
        var store = new ReadingTrailStore(storeDirectory);
        var nodes = new TrailNode[] { new(-1, TrailKind.Entry, Location("a.cs")) };
        var hash = await store.SaveAsync(workspace, nodes, null, [], default);
        var saved = Directory.GetFiles(storeDirectory, "*.json").Single();
        await File.WriteAllTextAsync(saved, "torn save");
        Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(workspace, nodes, hash, [], default));
        Assert.That(await File.ReadAllTextAsync(saved), Is.EqualTo("torn save"));
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(Path.Combine(workspace, "outside.cs"), saved);
        Assert.Throws<IOException>(() => ReadingTrail.ResolveTarget(workspace, "outside.cs"));
    });

    [Test]
    public void ModelRecordsSearchJumpsAndReopensBothBranchesFromSavedTrail() => WithFolder(async (workspace, storeDirectory) =>
    {
        var a = Path.Combine(workspace, "a.cs");
        var b = Path.Combine(workspace, "b.cs");
        var c = Path.Combine(workspace, "c.cs");
        var d = Path.Combine(workspace, "d.cs");
        await File.WriteAllTextAsync(a, "class A {}");
        await File.WriteAllTextAsync(b, "class Bravo {}");
        await File.WriteAllTextAsync(c, "class Charlie {}");
        await File.WriteAllTextAsync(d, "class Delta {}");
        var original = await File.ReadAllBytesAsync(a);
        await WithView(workspace, storeDirectory, a, async view =>
        {
            Assert.That(Directory.Exists(storeDirectory), Is.False);
            await view.ToggleTrailRecordingAsync();
            await SearchAndOpen(view, "Bravo");
            await SearchAndOpen(view, "Charlie");
            await view.JumpBackAsync();
            await SearchAndOpen(view, "Delta");
            Assert.That(view.TrailRows.Select(row => (row.FileName, row.Depth)), Is.EqualTo(
                new[] { ("a.cs", 0), ("b.cs", 1), ("c.cs", 2), ("d.cs", 2) }));
            Assert.That(view.TrailRows.Single(row => row.IsCurrent).FileName, Is.EqualTo("d.cs"));
            await view.ToggleTrailRecordingAsync();
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Cancel);
            Assert.That(await view.CanLeaveTrailAsync(), Is.False);
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Save);
            Assert.That(await view.CanLeaveTrailAsync(), Is.True);
        });
        await WithView(workspace, storeDirectory, a, async view =>
        {
            await view.ToggleTrailPanelAsync();
            Assert.That(view.TrailRows, Has.Count.EqualTo(4));
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "c.cs").Id);
            Assert.That(view.FilePath, Is.EqualTo(c));
            view.CloseFile();
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "d.cs").Id);
            Assert.That(view.FilePath, Is.EqualTo(d));
            view.CloseFile();
            File.Delete(c);
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "c.cs").Id);
            Assert.That(view.Status, Does.Contain("記録したファイルを開けません"));
            Assert.That(view.TrailRows, Has.Count.EqualTo(4));
            Assert.That(view.TrailRows.Single(row => row.FileName == "c.cs").Unavailable, Is.Not.Null);
            view.CloseFile();
            await File.WriteAllTextAsync(d, "class ChangedAndLonger {}");
            var confirmations = 0;
            view.ConfirmChangedTrailLocation = _ => Task.FromResult(++confirmations > 1);
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "d.cs").Id);
            Assert.That(view.FilePath, Is.Not.EqualTo(d));
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "d.cs").Id);
            Assert.That(view.FilePath, Is.EqualTo(d));
            view.CloseFile();
            view.ConfirmChangedTrailLocation = async _ =>
            {
                await File.WriteAllTextAsync(d, "class ChangedAgainWhileConfirming {}");
                return true;
            };
            await view.RevisitTrailAsync(view.TrailRows.Single(row => row.FileName == "d.cs").Id);
            Assert.That(view.FilePath, Is.Not.EqualTo(d));
        });
        Assert.That(await File.ReadAllBytesAsync(a), Is.EqualTo(original));
    });

    private static async Task SearchAndOpen(MainWindowViewModel view, string word)
    {
        view.SearchPanel.Query = word;
        await view.SearchPanel.StartAsync();
        await view.ActivateSearchResultAsync(view.SearchPanel.Rows.Single());
    }

    [Test]
    public void CancellingOrFailingToOpenAnotherWorkspaceKeepsTheCorrectTrail() => WithFolder(async (workspace, store) =>
    {
        var file = Path.Combine(workspace, "a.cs");
        await File.WriteAllTextAsync(file, "class A {}");
        await WithView(workspace, store, file, async view =>
        {
            await view.ToggleTrailRecordingAsync();
            var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(workspace)!, "other")).FullName;
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Cancel);
            await view.OpenFilesAsync([other], OpenOrigin.Menu);
            Assert.That(view.WorkspacePath, Is.EqualTo(workspace));
            Assert.That(view.TrailRows, Has.Count.EqualTo(1));
            view.ConfirmUnsavedTrail = () =>
            {
                Directory.Delete(other);
                return Task.FromResult(UnsavedTrailChoice.Discard);
            };
            await view.OpenFilesAsync([other], OpenOrigin.Menu);
            Assert.That(view.WorkspacePath, Is.EqualTo(other));
            Assert.That(view.TrailRows, Is.Empty);
            Assert.That(view.IsTrailRecording, Is.False);
        });
    });

    [Test]
    public void TimelineContinuesTheParentGuideThroughDescendantRows() => WithFolder(async (workspace, store) =>
    {
        var files = new[] { "Alpha", "Bravo", "Charlie", "Delta", "Echo" };
        foreach (var name in files) await File.WriteAllTextAsync(Path.Combine(workspace, name + ".cs"), $"class {name} {{}}");
        await WithView(workspace, store, Path.Combine(workspace, "Alpha.cs"), async view =>
        {
            await view.ToggleTrailRecordingAsync();
            await SearchAndOpen(view, "Bravo");
            await SearchAndOpen(view, "Charlie");
            await SearchAndOpen(view, "Delta");
            await view.JumpBackAsync();
            await view.JumpBackAsync();
            await SearchAndOpen(view, "Echo");
            Assert.That(view.TrailRows.Select(row => (row.FileName, row.Depth, row.ContinuingBranches)), Is.EqualTo(new[]
            {
                ("Alpha.cs", 0, 0), ("Bravo.cs", 1, 0), ("Charlie.cs", 2, 0), ("Delta.cs", 3, 2), ("Echo.cs", 2, 0)
            }));
        });
    });

    private static TrailLocation Location(string path) => new(path, new(1, 1), EncodingChoice.Auto,
        new SourceStamp(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

    private static void WithFolder(Func<string, string, Task> check) => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "reading-trail-" + Guid.NewGuid().ToString("N"))).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
        try { await check(LspFilePath.Resolve(workspace), Path.Combine(LspFilePath.Resolve(root), "trails")); }
        finally { Directory.Delete(root, true); }
    });

    private static async Task WithView(string workspace, string store, string file, Func<MainWindowViewModel, Task> check)
    {
        var source = new SourceAccess();
        using var operations = new AppOperations(new(source), new AvaloniaEditDocumentAdapter(), new(source));
        var settings = new SettingsStore(new(Path.Combine(store, "portable.json"), Path.Combine(store, "settings.json")));
        var view = new MainWindowViewModel(operations, settings, () => Task.CompletedTask, readingTrailStore: new ReadingTrailStore(store));
        try
        {
            await view.InitializeAsync([workspace, file]);
            await check(view);
        }
        finally
        {
            view.Stop();
            await view.PendingWork;
        }
    }
}
