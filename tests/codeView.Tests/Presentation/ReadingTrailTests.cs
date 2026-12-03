using System.Text;
using Avalonia;
using Avalonia.Input;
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
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",\"\"]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",\"   \"]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",\"A\\nB\"]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",123]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",null]]}")]
    [TestCase("{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,0,\"2026-01-01T00:00:00Z\",\"A.Run\",\"extra\"]]}")]
    public void RejectsCorruptUnknownOrUnsafeDocuments(string json) =>
        Assert.Throws<InvalidDataException>(() => ReadingTrailStore.Parse(Encoding.UTF8.GetBytes(json), "id"));

    [Test]
    public void ParsesLegacyEightFieldNodesAndValidatesSymbolBoundaries()
    {
        var legacy = "{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,10,\"2026-01-01T00:00:00Z\"]]}";
        var parsedLegacy = ReadingTrailStore.Parse(Encoding.UTF8.GetBytes(legacy), "id");
        Assert.That(parsedLegacy.Single().Location.Symbol, Is.Null);

        var maxSymbol = new string('A', ReadingTrail.SymbolLimit);
        var atLimit = $"{{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,10,\"2026-01-01T00:00:00Z\",\"{maxSymbol}\"]]}}";
        var parsedMax = ReadingTrailStore.Parse(Encoding.UTF8.GetBytes(atLimit), "id");
        Assert.That(parsedMax.Single().Location.Symbol, Is.EqualTo(maxSymbol));

        var overLimit = $"{{\"version\":1,\"root\":\"id\",\"nodes\":[[-1,0,\"a.cs\",1,1,0,10,\"2026-01-01T00:00:00Z\",\"{maxSymbol}X\"]]}}";
        Assert.Throws<InvalidDataException>(() => ReadingTrailStore.Parse(Encoding.UTF8.GetBytes(overLimit), "id"));

        var surrogateBoundary = new string('a', ReadingTrail.SymbolLimit - 1) + "😀";
        var normalized = ReadingTrail.NormalizeSymbol(surrogateBoundary);
        Assert.Multiple(() =>
        {
            Assert.That(normalized, Has.Length.EqualTo(ReadingTrail.SymbolLimit - 1));
            Assert.That(ReadingTrail.ValidSymbol(normalized), Is.True);
            Assert.That(ReadingTrail.NormalizeSymbol("  \t  "), Is.Null);
            Assert.That(ReadingTrail.NormalizeSymbol("A\rB"), Is.Null);
        });
    }

    [Test]
    public void FormatsCSharpAndCppSymbolsAcrossDeclarationAndBodyLines()
    {
        const string csharp = """
            using System;
            class Outer
            {
                int _field;
                class Inner
                {
                    Inner() {}
                    void Run()
                    {
                        var x = 1;
                    }
                    int Compute() => 42;
                }
            }
            """;
        using var csLease = new DocumentReadLease(new AvaloniaEdit.Document.StringTextSource(csharp), static () => { });
        var csScopes = StickyScopeRanges.ReadCSharp(csLease, default)!;
        Assert.Multiple(() =>
        {
            Assert.That(csScopes.FormatSymbol(1, "."), Is.Null);
            Assert.That(csScopes.FormatSymbol(2, "."), Is.EqualTo("Outer"));
            Assert.That(csScopes.FormatSymbol(4, "."), Is.EqualTo("Outer"));
            Assert.That(csScopes.FormatSymbol(5, "."), Is.EqualTo("Outer.Inner"));
            Assert.That(csScopes.FormatSymbol(7, "."), Is.EqualTo("Outer.Inner.Inner"));
            Assert.That(csScopes.FormatSymbol(8, "."), Is.EqualTo("Outer.Inner.Run"));
            Assert.That(csScopes.FormatSymbol(10, "."), Is.EqualTo("Outer.Inner.Run"));
            Assert.That(csScopes.FormatSymbol(12, "."), Is.EqualTo("Outer.Inner.Compute"));
            Assert.That(csScopes.FormatSymbol(0, "."), Is.Null);
            Assert.That(csScopes.FormatSymbol(99, "."), Is.Null);
        });

        const string cpp = """
            int globalValue = 0;
            int free_func(int x) {
                return x + 1;
            }
            class Worker {
                int field;
                void Execute() {
                    free_func(1);
                }
            };
            template <typename T>
            T Reader<T>::read() {
                return {};
            }
            Reader::~Reader() {
            }
            """;
        using var cppLease = new DocumentReadLease(new AvaloniaEdit.Document.StringTextSource(cpp), static () => { });
        var cppScopes = CppDeclarationScanner.ReadScopes(cppLease, default)!;
        Assert.Multiple(() =>
        {
            Assert.That(cppScopes.FormatSymbol(1, "::"), Is.Null);
            Assert.That(cppScopes.FormatSymbol(2, "::"), Is.EqualTo("free_func"));
            Assert.That(cppScopes.FormatSymbol(3, "::"), Is.EqualTo("free_func"));
            Assert.That(cppScopes.FormatSymbol(5, "::"), Is.EqualTo("Worker"));
            Assert.That(cppScopes.FormatSymbol(6, "::"), Is.EqualTo("Worker"));
            Assert.That(cppScopes.FormatSymbol(7, "::"), Is.EqualTo("Worker::Execute"));
            Assert.That(cppScopes.FormatSymbol(8, "::"), Is.EqualTo("Worker::Execute"));
            Assert.That(cppScopes.FormatSymbol(12, "::"), Is.EqualTo("Reader::read"));
            Assert.That(cppScopes.FormatSymbol(13, "::"), Is.EqualTo("Reader::read"));
            Assert.That(cppScopes.FormatSymbol(15, "::"), Is.EqualTo("Reader::~Reader"));
        });
    }

    [Test]
    public void ModelRecordsAndPersistsSymbolTitlesWithRelativePathsAndFallbacks() => WithFolder(async (workspace, storeDirectory) =>
    {
        var cs = Path.Combine(workspace, "src", "App.cs");
        var cpp = Path.Combine(workspace, "native", "engine.cpp");
        var note = Path.Combine(workspace, "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(cs)!);
        Directory.CreateDirectory(Path.GetDirectoryName(cpp)!);
        await File.WriteAllTextAsync(cs, "#if DEBUG\n// debug\n#endif\nclass Alpha\n{\n    void Start()\n    {\n        // target\n    }\n}\n");
        await File.WriteAllTextAsync(cpp, "int compute_sum(int n)\n{\n    return n;\n}\n");
        await File.WriteAllTextAsync(note, "plain text line\n");

        await WithView(workspace, storeDirectory, cs, async view =>
        {
            view.SetPosition(6, 10);
            await view.ToggleTrailRecordingAsync();
            await SearchAndOpen(view, "compute_sum");
            await SearchAndOpen(view, "plain text");
            Assert.That(view.TrailRows.Select(row => (row.Title, row.Path)), Is.EqualTo(new[]
            {
                ("Alpha.Start", "src/App.cs"),
                ("compute_sum", "native/engine.cpp"),
                ("notes.txt", "notes.txt")
            }));
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows[0].Tooltip, Is.EqualTo("Alpha.Start\nsrc/App.cs"));
                Assert.That(view.TrailRows[2].Tooltip, Is.EqualTo("notes.txt"));
            });
            await view.SaveTrailAsync();
        });

        await WithView(workspace, storeDirectory, cs, async view =>
        {
            await view.ToggleTrailPanelAsync();
            Assert.That(view.TrailRows.Select(row => (row.Title, row.Path)), Is.EqualTo(new[]
            {
                ("Alpha.Start", "src/App.cs"),
                ("compute_sum", "native/engine.cpp"),
                ("notes.txt", "notes.txt")
            }));
        });
    });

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

    [Test]
    public void TrailPointerPressAcceptsOnlyUnmodifiedLeftClickOnValidRow()
    {
        var first = Row(0);
        var last = Row(ReadingTrail.NodeLimit - 1);
        var invalid = Row(-1);
        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.None, first), Is.SameAs(first));
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.None, last), Is.SameAs(last));
            Assert.That(MainWindow.ResolveTrailPointerPress(false, KeyModifiers.None, first), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.Shift, first), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.Control, first), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.Meta, first), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.Alt, first), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.None, null), Is.Null);
            Assert.That(MainWindow.ResolveTrailPointerPress(true, KeyModifiers.None, invalid), Is.Null);
        });
    }

    [Test]
    public void TrailPointerReleaseRequiresMatchingRowInsideBounds()
    {
        var bounds = new Rect(0, 0, 120, 36);
        var row0 = Row(0);
        var row1 = Row(1);
        var row2 = Row(2);
        var rebuiltRow2 = Row(2);
        var invalid = Row(-1);
        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(60, 18)), Is.True);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row0, row0, 5, 5, bounds, new Point(0, 0)), Is.True);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row0, row0, 5, 5, bounds, new Point(120, 36)), Is.True);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row1, row2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, rebuiltRow2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 6, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, null, row2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, invalid, invalid, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Right, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Middle, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.Control, row2, row2, 5, 5, bounds, new Point(60, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(-0.1, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(120.1, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(60, -0.1)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, bounds, new Point(60, 36.1)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, new Rect(0, 0, 0, 36), new Point(0, 18)), Is.False);
            Assert.That(MainWindow.ShouldRevisitTrailPointerRelease(MouseButton.Left, KeyModifiers.None, row2, row2, 5, 5, new Rect(0, 0, 120, 0), new Point(60, 0)), Is.False);
        });
    }

    private static TrailRow Row(int id) => new(id, "a.cs", "a.cs", "a.cs", "入口 · 1:1", "", 0, 0, false, 0, false, null);

    [Test]
    public void RevisitingSelectedNodeRestoresPositionAndPreservesSelectionWithoutAddingNodes() => WithFolder(async (workspace, store) =>
    {
        var a = Path.Combine(workspace, "a.cs");
        await File.WriteAllTextAsync(a, "class A\n{\n    void First() {}\n    void Second() {}\n}\n");
        await WithView(workspace, store, a, async view =>
        {
            var restored = new List<(int Line, int Column)>();
            view.RestoreCaret += (line, column) => restored.Add((line, column));
            await view.ToggleTrailRecordingAsync();
            await SearchAndOpen(view, "Second");
            var target = view.TrailRows.Single(row => row.Details.Contains("4:"));
            view.SelectedTrailRow = target;
            view.SetPosition(1, 1);
            restored.Clear();

            await view.RevisitTrailAsync(target.Id);
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows, Has.Count.EqualTo(2));
                Assert.That(view.SelectedTrailRow?.Id, Is.EqualTo(target.Id));
                Assert.That(view.TrailRows.Single(row => row.IsCurrent).Id, Is.EqualTo(target.Id));
                Assert.That(restored, Is.Not.Empty);
                Assert.That(restored[^1].Line, Is.EqualTo(4));
            });
        });
    });

    [Test]
    public void RemoveSubtreeAndClearCompactIndicesHandleBoundariesAndRecoverFromLimit()
    {
        var trail = new ReadingTrail();
        Assert.Multiple(() =>
        {
            Assert.That(trail.RemoveSubtree(-1), Is.Null);
            Assert.That(trail.RemoveSubtree(0), Is.Null);
            Assert.That(trail.Clear(), Is.False);
            Assert.That(trail.Version, Is.Zero);
        });

        var a = Location("a.cs");
        var b = Location("b.cs");
        var c = Location("c.cs");
        var d = Location("d.cs");
        var e = Location("e.cs");
        trail.Start(a); // 0
        trail.Jump(a, b, TrailKind.Definition); // 1 -> parent 0
        trail.Jump(b, c, TrailKind.Reference); // 2 -> parent 1
        trail.SetCurrent(0);
        trail.Jump(a, d, TrailKind.Search); // 3 -> parent 0
        trail.Jump(d, e, TrailKind.Definition); // 4 -> parent 3

        // Out-of-range index does not mutate state or version.
        var versionBeforeInvalid = trail.Version;
        Assert.Multiple(() =>
        {
            Assert.That(trail.RemoveSubtree(-1), Is.Null);
            Assert.That(trail.RemoveSubtree(5), Is.Null);
            Assert.That(trail.Version, Is.EqualTo(versionBeforeInvalid));
        });

        // Remove branch 1 (b.cs) and its descendant 2 (c.cs); keep 0, 3, 4 remapped to 0, 1, 2.
        var remap = trail.RemoveSubtree(1);
        Assert.Multiple(() =>
        {
            Assert.That(remap, Is.EqualTo(new[] { 0, -1, -1, 1, 2 }));
            Assert.That(trail.Nodes.Select(n => (n.Location.Path, n.Parent)), Is.EqualTo(new[]
            {
                ("a.cs", -1), ("d.cs", 0), ("e.cs", 1)
            }));
            Assert.That(trail.Current, Is.EqualTo(2));
        });

        // Deleting Current resets Current to -1.
        var leafRemap = trail.RemoveSubtree(2);
        Assert.Multiple(() =>
        {
            Assert.That(leafRemap, Is.EqualTo(new[] { 0, 1, -1 }));
            Assert.That(trail.Current, Is.EqualTo(-1));
            Assert.That(trail.Nodes, Has.Count.EqualTo(2));
        });

        // Deleting root removes its entire tree.
        var rootRemap = trail.RemoveSubtree(0);
        Assert.Multiple(() =>
        {
            Assert.That(rootRemap, Is.EqualTo(new[] { -1, -1 }));
            Assert.That(trail.Nodes, Is.Empty);
            Assert.That(trail.Current, Is.EqualTo(-1));
        });

        // Reach NodeLimit, then delete 1 node to clear AtLimit and allow recording again.
        trail.Stop();
        trail.Start(Location("start.cs"));
        for (var i = 1; i <= ReadingTrail.NodeLimit; i++) trail.Open(Location($"file-{i}.cs"));
        Assert.That(trail.AtLimit, Is.True);
        Assert.That(trail.RemoveSubtree(ReadingTrail.NodeLimit - 1), Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(trail.AtLimit, Is.False);
            Assert.That(trail.Nodes, Has.Count.EqualTo(ReadingTrail.NodeLimit - 1));
        });
        trail.Start(Location("after-delete.cs"));
        Assert.That(trail.Nodes, Has.Count.EqualTo(ReadingTrail.NodeLimit));

        // Clear removes all nodes and resets Current and AtLimit.
        Assert.That(trail.Clear(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(trail.Nodes, Is.Empty);
            Assert.That(trail.Current, Is.EqualTo(-1));
            Assert.That(trail.AtLimit, Is.False);
            Assert.That(trail.Clear(), Is.False);
        });
    }

    [Test]
    public void ModelDeletesSubtreeAndClearsAsUnsavedUntilExplicitSave() => WithFolder(async (workspace, storeDirectory) =>
    {
        var a = Path.Combine(workspace, "a.cs");
        var b = Path.Combine(workspace, "b.cs");
        var c = Path.Combine(workspace, "c.cs");
        var d = Path.Combine(workspace, "d.cs");
        var e = Path.Combine(workspace, "e.cs");
        await File.WriteAllTextAsync(a, "class A {}");
        await File.WriteAllTextAsync(b, "class Bravo {}");
        await File.WriteAllTextAsync(c, "class Charlie {}");
        await File.WriteAllTextAsync(d, "class Delta {}");
        await File.WriteAllTextAsync(e, "class Echo {}");

        await WithView(workspace, storeDirectory, a, async view =>
        {
            // Unloaded trail rejects delete/clear.
            Assert.That(view.DeleteTrailNode(0), Is.False);
            Assert.That(view.ClearTrail(), Is.False);

            await view.ToggleTrailRecordingAsync();
            Assert.That(view.CanSaveTrail, Is.True);
            Assert.That(view.CanClearTrail, Is.True);

            // Deleting the only unsaved node when no file exists leaves trail clean (no spurious save).
            Assert.That(view.DeleteTrailNode(0), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows, Is.Empty);
                Assert.That(view.CanSaveTrail, Is.False);
                Assert.That(view.CanClearTrail, Is.False);
                Assert.That(Directory.Exists(storeDirectory), Is.False);
            });

            // Build A -> B -> C and A -> D, then save.
            await view.ToggleTrailRecordingAsync(); // stop
            await view.ToggleTrailRecordingAsync(); // start at a.cs
            await SearchAndOpen(view, "Bravo");
            await SearchAndOpen(view, "Charlie");
            await view.JumpBackAsync();
            await view.JumpBackAsync();
            await SearchAndOpen(view, "Delta");
            await view.ToggleTrailRecordingAsync(); // stop
            await view.SaveTrailAsync();
            Assert.Multiple(() =>
            {
                Assert.That(view.CanSaveTrail, Is.False);
                Assert.That(view.CanClearTrail, Is.True);
                Assert.That(view.TrailRows.Select(r => r.FileName), Is.EqualTo(new[] { "a.cs", "b.cs", "c.cs", "d.cs" }));
            });

            // Delete B (and its child C) without saving yet; file on disk still has 4 nodes.
            var bravoId = view.TrailRows.Single(r => r.FileName == "b.cs").Id;
            var deltaRow = view.TrailRows.Single(r => r.FileName == "d.cs");
            view.SelectedTrailRow = deltaRow;
            Assert.That(view.DeleteTrailNode(bravoId), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows.Select(r => r.FileName), Is.EqualTo(new[] { "a.cs", "d.cs" }));
                Assert.That(view.SelectedTrailRow?.FileName, Is.EqualTo("d.cs"));
                Assert.That(view.TrailRows.Single(r => r.IsCurrent).FileName, Is.EqualTo("d.cs"));
                Assert.That(view.CanSaveTrail, Is.True);
            });

            // Jump back should still point to remapped a.cs (id 0).
            await view.JumpBackAsync();
            Assert.That(view.TrailRows.Single(r => r.IsCurrent).FileName, Is.EqualTo("a.cs"));

            // Adding two nodes back to count 4 still keeps CanSaveTrail true (version-based dirty tracking).
            await view.ToggleTrailRecordingAsync();
            await SearchAndOpen(view, "Echo");
            await SearchAndOpen(view, "Charlie");
            await view.ToggleTrailRecordingAsync();
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows, Has.Count.EqualTo(4));
                Assert.That(view.CanSaveTrail, Is.True);
            });

            // Save persisted state (a, d, e, c).
            await view.SaveTrailAsync();
            Assert.That(view.CanSaveTrail, Is.False);

            // Clear all marks dirty without touching disk until Save.
            Assert.That(view.ClearTrail(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows, Is.Empty);
                Assert.That(view.CanClearTrail, Is.False);
                Assert.That(view.CanSaveTrail, Is.True);
            });
            view.ConfirmUnsavedTrail = () => Task.FromResult(UnsavedTrailChoice.Discard);
            Assert.That(await view.CanLeaveTrailAsync(), Is.True);
        });

        // After discarding ClearTrail, saved 4 nodes (a, d, e, c) reload intact.
        await WithView(workspace, storeDirectory, a, async view =>
        {
            await view.ToggleTrailPanelAsync();
            Assert.That(view.TrailRows.Select(r => r.FileName), Is.EqualTo(new[] { "a.cs", "d.cs", "e.cs", "c.cs" }));

            // Mark c.cs unavailable, delete d.cs, and verify unavailable marker remaps to c.cs.
            File.Delete(c);
            await view.RevisitTrailAsync(view.TrailRows.Single(r => r.FileName == "c.cs").Id);
            Assert.That(view.TrailRows.Single(r => r.FileName == "c.cs").Unavailable, Is.Not.Null);
            Assert.That(view.DeleteTrailNode(view.TrailRows.Single(r => r.FileName == "d.cs").Id), Is.True);
            Assert.That(view.TrailRows.Single(r => r.FileName == "c.cs").Unavailable, Is.Not.Null);

            // Clear all and explicitly save -> persists empty trail.
            Assert.That(view.ClearTrail(), Is.True);
            await view.SaveTrailAsync();
            Assert.That(view.CanSaveTrail, Is.False);
        });

        await WithView(workspace, storeDirectory, a, async view =>
        {
            await view.ToggleTrailPanelAsync();
            Assert.Multiple(() =>
            {
                Assert.That(view.TrailRows, Is.Empty);
                Assert.That(view.CanSaveTrail, Is.False);
                Assert.That(view.CanClearTrail, Is.False);
            });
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
