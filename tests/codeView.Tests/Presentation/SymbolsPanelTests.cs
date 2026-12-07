using Avalonia;
using Avalonia.Input;
using CodeView.Contracts;
using CodeView.Navigation;
using CodeView.Presentation;
using CodeView.Resources;

namespace CodeView.Tests.Presentation;

internal sealed class SymbolsPanelTests
{
    [TestCase(KeyModifiers.Control)]
    [TestCase(KeyModifiers.Meta)]
    public void ShortcutRequiresExactlyThePlatformModifierAndL(KeyModifiers modifier)
    {
        var gesture = MainWindow.CreateSymbolsGesture(modifier);
        var otherModifier = modifier == KeyModifiers.Control ? KeyModifiers.Meta : KeyModifiers.Control;

        Assert.Multiple(() =>
        {
            Assert.That(Matches(Key.L, modifier), Is.True);
            Assert.That(Matches(Key.L, KeyModifiers.None), Is.False);
            Assert.That(Matches(Key.L, otherModifier), Is.False);
            Assert.That(Matches(Key.L, modifier | KeyModifiers.Shift), Is.False);
            Assert.That(Matches(Key.L, modifier | KeyModifiers.Alt), Is.False);
            Assert.That(Matches(Key.T, modifier), Is.False);
        });

        bool Matches(Key key, KeyModifiers modifiers) =>
            gesture.Matches(new KeyEventArgs { Key = key, KeyModifiers = modifiers });
    }

    [Test]
    public void DefaultsToRequestedAndHidesForUnsupportedOrMarkdownPreview()
    {
        var panel = new SymbolsPanelViewModel();
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsRequested, Is.True);
            Assert.That(panel.IsVisible, Is.False);
            Assert.That(panel.CanToggle, Is.False);
        });

        panel.BeginDocument("Program.cs", supported: true, isLoading: true, clearFilter: true);
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsVisible, Is.True);
            Assert.That(panel.CanToggle, Is.True);
            Assert.That(panel.IsLoading, Is.True);
            Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsLoading));
        });

        panel.SetMarkdownPreview(true);
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsVisible, Is.False);
            Assert.That(panel.CanToggle, Is.False);
            Assert.That(panel.IsRequested, Is.True);
        });

        panel.SetMarkdownPreview(false);
        Assert.That(panel.IsVisible, Is.True);

        panel.IsRequested = false;
        Assert.That(panel.IsVisible, Is.False);

        panel.BeginDocument("notes.txt", supported: false, isLoading: false, clearFilter: true);
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsVisible, Is.False);
            Assert.That(panel.CanToggle, Is.False);
            Assert.That(panel.IsRequested, Is.False);
        });

        panel.BeginDocument("Other.cs", supported: true, isLoading: false, clearFilter: true);
        Assert.Multiple(() =>
        {
            Assert.That(panel.IsSupported, Is.True);
            Assert.That(panel.IsRequested, Is.False);
            Assert.That(panel.IsVisible, Is.False);
        });
    }

    [Test]
    public void ProjectsHierarchyAndFlattensWithQualificationDuringFilter()
    {
        var panel = new SymbolsPanelViewModel();
        panel.BeginDocument("Sample.cs", supported: true, isLoading: true, clearFilter: true);
        panel.ApplyResult(new(DocumentSymbolStatus.Success,
        [
            new("Outer", DocumentSymbolKind.Class, 0, null, new(0, 5, new(1, 7))),
            new("Inner", DocumentSymbolKind.Struct, 1, "Outer", new(20, 5, new(3, 12))),
            new("Run", DocumentSymbolKind.Method, 2, "Outer.Inner", new(40, 3, new(5, 14))),
            new("Deep", DocumentSymbolKind.Method, 8, "A.B.C", new(60, 4, new(7, 1)))
        ]));

        Assert.Multiple(() =>
        {
            Assert.That(panel.StatusMessage, Is.Empty);
            Assert.That(panel.Rows, Has.Count.EqualTo(4));
            Assert.That(panel.Rows[0].Indent, Is.EqualTo(new Thickness(0)));
            Assert.That(panel.Rows[1].Indent, Is.EqualTo(new Thickness(14, 0, 0, 0)));
            Assert.That(panel.Rows[2].Indent, Is.EqualTo(new Thickness(28, 0, 0, 0)));
            Assert.That(panel.Rows[3].Indent, Is.EqualTo(new Thickness(84, 0, 0, 0)));
            Assert.That(panel.Rows[2].DisplayName, Is.EqualTo("Run"));
            Assert.That(panel.Rows[2].KindLabel, Is.EqualTo("method"));
            Assert.That(panel.Rows[2].LineLabel, Is.EqualTo("5"));
            Assert.That(panel.SelectedRow, Is.SameAs(panel.Rows[0]));
        });

        panel.Filter = "inner.run";
        Assert.Multiple(() =>
        {
            Assert.That(panel.Rows, Has.Count.EqualTo(1));
            Assert.That(panel.Rows[0].DisplayName, Is.EqualTo("Outer.Inner.Run"));
            Assert.That(panel.Rows[0].Indent, Is.EqualTo(default(Thickness)));
        });

        panel.Filter = "missing";
        Assert.Multiple(() =>
        {
            Assert.That(panel.Rows, Is.Empty);
            Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsNoMatches));
            Assert.That(panel.SelectedRow, Is.Null);
        });

        panel.Filter = "";
        Assert.That(panel.Rows, Has.Count.EqualTo(4));

        panel.BeginDocument("Next.cpp", supported: true, isLoading: true, clearFilter: true);
        Assert.That(panel.Filter, Is.Empty);
    }

    [Test]
    public void ReportsStatusMessagesForEmptyTooLargeLimitAndIncomplete()
    {
        var panel = new SymbolsPanelViewModel();
        panel.BeginDocument("A.cs", supported: true, isLoading: true, clearFilter: true);

        panel.ApplyResult(new(DocumentSymbolStatus.Success, []));
        Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsEmpty));

        panel.ApplyResult(new(DocumentSymbolStatus.TooLarge, []));
        Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsTooLarge));

        panel.ApplyResult(new(DocumentSymbolStatus.LimitReached,
            [new("F", DocumentSymbolKind.Function, 0, null, new(0, 1, new(1, 1)))]));
        Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsLimitReached));

        panel.ApplyResult(new(DocumentSymbolStatus.Incomplete,
            [new("F", DocumentSymbolKind.Function, 0, null, new(0, 1, new(1, 1)))]));
        Assert.That(panel.StatusMessage, Is.EqualTo(UiStrings.SymbolsIncomplete));
    }

    [Test]
    public async Task ReadSymbolsSkipsAcquireReadViewWhenDeactivatedAsDelayCompletes()
    {
        var active = true;
        var acquired = false;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var work = MainWindow.ReadSymbolsCoreAsync<DisposableStub>(
            Task.CompletedTask,
            _ => gate.Task,
            () => active && !cts.IsCancellationRequested,
            () =>
            {
                acquired = true;
                throw new ObjectDisposedException("DocumentHandle");
            },
            (_, _) => default,
            cts.Token);

        active = false;
        cts.Cancel();
        gate.SetResult();

        var (completed, result) = await work;
        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Unsupported));
            Assert.That(acquired, Is.False);
        });
    }

    [Test]
    public async Task ReadSymbolsDiscardsResultAndDisposesLeaseWhenDeactivatedMidRead()
    {
        var active = true;
        var disposed = false;

        var (completed, result) = await MainWindow.ReadSymbolsCoreAsync(
            Task.CompletedTask,
            _ => Task.CompletedTask,
            () => active,
            () => new DisposableStub(() => disposed = true),
            (_, _) =>
            {
                active = false;
                return new(DocumentSymbolStatus.Success,
                    [new("Demo", DocumentSymbolKind.Class, 0, null, new(0, 4, new(1, 1)))]);
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(result.Symbols, Is.Null.Or.Empty);
            Assert.That(disposed, Is.True);
        });
    }

    [Test]
    public void PointerReleaseGuardRejectsRightClickDragOutAndFileSwitch()
    {
        var row = new SymbolRow(new("Run", DocumentSymbolKind.Method, 1, "Demo", new(0, 3, new(1, 1))),
            "method", "Run", "1", default, "tip", "acc");
        var otherRow = new SymbolRow(new("Stop", DocumentSymbolKind.Method, 1, "Demo", new(10, 4, new(2, 1))),
            "method", "Stop", "2", default, "tip", "acc");
        var file = new object();
        var otherFile = new object();
        var bounds = new Rect(0, 0, 200, 24);

        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ResolveSymbolPointerPress(true, KeyModifiers.None, row), Is.SameAs(row));
            Assert.That(MainWindow.ResolveSymbolPointerPress(false, KeyModifiers.None, row), Is.Null);
            Assert.That(MainWindow.ResolveSymbolPointerPress(true, KeyModifiers.Control, row), Is.Null);
            Assert.That(MainWindow.ShouldActivateSymbolPointerRelease(
                MouseButton.Left, KeyModifiers.None, row, row, file, file, bounds, new Point(10, 12)), Is.True);
            Assert.That(MainWindow.ShouldActivateSymbolPointerRelease(
                MouseButton.Right, KeyModifiers.None, row, row, file, file, bounds, new Point(10, 12)), Is.False);
            Assert.That(MainWindow.ShouldActivateSymbolPointerRelease(
                MouseButton.Left, KeyModifiers.None, row, otherRow, file, file, bounds, new Point(10, 12)), Is.False);
            Assert.That(MainWindow.ShouldActivateSymbolPointerRelease(
                MouseButton.Left, KeyModifiers.None, row, row, file, otherFile, bounds, new Point(10, 12)), Is.False);
            Assert.That(MainWindow.ShouldActivateSymbolPointerRelease(
                MouseButton.Left, KeyModifiers.None, row, row, file, file, bounds, new Point(-5, 12)), Is.False);
        });
    }

    [Test]
    public void ProjectsLineCountBadgesForSizedCallablesAndPreservesAcrossFiltering()
    {
        var panel = new SymbolsPanelViewModel();
        panel.BeginDocument("Sample.cs", supported: true, isLoading: true, clearFilter: true);
        panel.ApplyResult(new(DocumentSymbolStatus.Success,
        [
            new("Demo", DocumentSymbolKind.Class, 0, null, new(0, 4, new(1, 1)), 10),
            new("Zero", DocumentSymbolKind.Method, 1, "Demo", new(10, 4, new(2, 5)), 0),
            new("One", DocumentSymbolKind.Constructor, 1, "Demo", new(20, 3, new(3, 5)), 1),
            new("Large", DocumentSymbolKind.Method, 1, "Demo", new(40, 5, new(10, 5)), 1200)
        ]));

        Assert.Multiple(() =>
        {
            Assert.That(panel.Rows[0].HasLineCount, Is.False);
            Assert.That(panel.Rows[0].LineCountLabel, Is.EqualTo(""));
            Assert.That(panel.Rows[0].Tooltip, Is.EqualTo("class Demo (行 1)"));

            Assert.That(panel.Rows[1].HasLineCount, Is.False);
            Assert.That(panel.Rows[1].LineCountLabel, Is.EqualTo(""));

            Assert.That(panel.Rows[2].HasLineCount, Is.True);
            Assert.That(panel.Rows[2].LineCountLabel, Is.EqualTo("1行"));
            Assert.That(panel.Rows[2].Tooltip, Is.EqualTo("ctor Demo.One (行 3・1行)"));
            Assert.That(panel.Rows[2].AccessibleName, Is.EqualTo("ctor One 1行 行 3"));

            Assert.That(panel.Rows[3].HasLineCount, Is.True);
            Assert.That(panel.Rows[3].LineCountLabel, Is.EqualTo("1,200行"));
            Assert.That(panel.Rows[3].Tooltip, Is.EqualTo("method Demo.Large (行 10・1,200行)"));
            Assert.That(panel.Rows[3].AccessibleName, Is.EqualTo("method Large 1,200行 行 10"));
        });

        panel.Filter = "Large";
        Assert.Multiple(() =>
        {
            Assert.That(panel.Rows, Has.Count.EqualTo(1));
            Assert.That(panel.Rows[0].HasLineCount, Is.True);
            Assert.That(panel.Rows[0].LineCountLabel, Is.EqualTo("1,200行"));
        });
    }

    private sealed class DisposableStub(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
