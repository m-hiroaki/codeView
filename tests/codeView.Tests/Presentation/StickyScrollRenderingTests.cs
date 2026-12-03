using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using AvaloniaEdit.Document;
using CodeView.Documents;
using CodeView.Navigation;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class StickyScrollRenderingTests
{
    [Test]
    public void ShowsTheOriginalDeclarationWithItsBodyPalette()
    {
        var document = new TextDocument("    void Read(\n        int count)\n    {");
        var second = document.GetLineByNumber(2).Offset;
        var colors = new SyntaxColorizer(document, new SyntaxHighlighting(
            [new(4, 4, 1), new(second + 8, 3, 1)], new Dictionary<int, string> { [1] = "#80BBEE" }));
        var label = new TextBlock { Foreground = Brushes.Gold };
        MainWindow.SetStickyDeclaration(label, document, new(DeclarationKind.Method, "Read", 1, 2, 3, 0), colors);
        var runs = label.Inlines!.OfType<Run>().ToArray();

        Assert.That(string.Concat(runs.Select(run => run.Text)), Is.EqualTo("    void Read( int count)"));
        Assert.That(runs.Where(run => run.Foreground is ISolidColorBrush brush && brush.Color == Color.Parse("#80BBEE"))
            .Select(run => run.Text), Is.EqualTo(new[] { "void", "int" }));
    }

    [Test]
    public void TruncatesLongDeclarationsWithoutSplittingUnicodeAndUsesUncoloredFallback()
    {
        var document = new TextDocument(new string('a', 511) + "😀z");
        var label = new TextBlock { Foreground = Brushes.Gold };
        MainWindow.SetStickyDeclaration(label, document, new(DeclarationKind.Type, "name", 1, 1, 1, -1), null);
        var runs = label.Inlines!.OfType<Run>().ToArray();

        Assert.That(string.Concat(runs.Select(run => run.Text)), Is.EqualTo(new string('a', 511) + "…"));
        Assert.That(runs.All(run => run.Foreground is ISolidColorBrush brush && brush.Color == Colors.Gold), Is.True);
    }

    [Test]
    public async Task ReadStickyScopesSkipsAcquireReadViewWhenWindowClosesAsDelayCompletes()
    {
        var active = true;
        var acquired = false;
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var work = MainWindow.ReadStickyScopesCoreAsync<DisposableStub>(
            Task.CompletedTask,
            _ => delayGate.Task,
            () => active && !cts.IsCancellationRequested,
            () =>
            {
                acquired = true;
                throw new ObjectDisposedException("DocumentHandle");
            },
            (_, _) => null,
            cts.Token);

        // Simulate Task.Delay completing to RanToCompletion right before the UI continuation runs after Closing.
        active = false;
        cts.Cancel();
        delayGate.SetResult();

        var (completed, ranges) = await work;
        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(ranges, Is.Null);
            Assert.That(acquired, Is.False);
        });
    }

    [Test]
    public async Task ReadStickyScopesDiscardsResultAndDisposesLeaseWhenDeactivatedMidRead()
    {
        var active = true;
        var disposed = false;

        var (completed, ranges) = await MainWindow.ReadStickyScopesCoreAsync(
            Task.CompletedTask,
            _ => Task.CompletedTask,
            () => active,
            () => new DisposableStub(() => disposed = true),
            (_, _) =>
            {
                active = false;
                return new StickyScopeRanges([new(DeclarationKind.Type, "Demo", 1, 1, 5, -1)]);
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(ranges, Is.Null);
            Assert.That(disposed, Is.True);
        });
    }

    [Test]
    public async Task ReadStickyScopesReturnsParsedRangesWhenActive()
    {
        var disposed = false;
        var expected = new StickyScopeRanges([new(DeclarationKind.Type, "Demo", 1, 1, 5, -1)]);

        var (completed, ranges) = await MainWindow.ReadStickyScopesCoreAsync(
            Task.CompletedTask,
            _ => Task.CompletedTask,
            () => true,
            () => new DisposableStub(() => disposed = true),
            (_, _) => expected,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.True);
            Assert.That(ranges, Is.SameAs(expected));
            Assert.That(disposed, Is.True);
        });
    }

    private sealed class DisposableStub(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
