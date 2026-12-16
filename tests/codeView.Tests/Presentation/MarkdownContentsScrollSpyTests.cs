using System.Xml.Linq;
using Avalonia.Controls;
using CodeView.Presentation;
using Markdig;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;

namespace CodeView.Tests.Presentation;

internal sealed class MarkdownContentsScrollSpyTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [TestCase(100.0, 48.0)]
    [TestCase(200.0, 60.0)]
    [TestCase(500.0, 150.0)]
    [TestCase(1000.0, 220.0)]
    [TestCase(0.0, 120.0)]
    [TestCase(-1.0, 120.0)]
    [TestCase(double.NaN, 120.0)]
    public void ComputeReadingZoneHeightScalesWithViewportAndClampsBounds(double viewportHeight, double expectedHeight)
    {
        Assert.That(MarkdownContentsScrollSpy.ComputeReadingZoneHeight(viewportHeight), Is.EqualTo(expectedHeight));
    }

    [Test]
    public void ResolveActiveHeadingIndexTracksVisibleUpperReadingZoneWithoutLag()
    {
        // Viewport = 800 -> reading zone = 220 DIP (clamped max)
        Assert.Multiple(() =>
        {
            // Initial top offset selects first heading
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [12.0, 400.0, 900.0, 1400.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            // Exact user screenshot scenario: heading 0 scrolled above (-180), heading 1 prominent at y=95 (< 150)
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-180.0, 95.0, 480.0], scrollOffsetY: 250, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(1));
            // Stacked short headings inside reading zone highlight the first visible one (index 0, not index 2)
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [12.0, 65.0, 115.0], scrollOffsetY: 5, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(0));
            // Subpixel top overshoot stays on index 0
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-2.0, 80.0], scrollOffsetY: 12, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(0));
            // Long section middle stays on heading scrolled above while next heading is still below reading zone
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-400.0, 350.0], scrollOffsetY: 450, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(0));
            // Boundary of readingZone (150.0 vs 150.01) for viewportHeight = 500
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-100.0, 150.0, 500.0], scrollOffsetY: 120, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(1));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-100.0, 150.01, 500.0], scrollOffsetY: 120, viewportHeight: 500, extentHeight: 2000), Is.EqualTo(0));
        });
    }

    [Test]
    public void ResolveActiveHeadingIndexAdvancesMonotonicallyAcrossContinuousScroll()
    {
        double[] documentTops = [20.0, 320.0, 740.0, 1180.0];
        const double viewportHeight = 500.0;
        const double extentHeight = 1680.0;
        var previous = -1;
        var seen = new List<int>();

        for (var offset = 0; offset <= 1180; offset += 25)
        {
            var viewportTops = documentTops.Select(y => (double?)(y - offset)).ToArray();
            var active = MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                viewportTops, offset, viewportHeight, extentHeight);
            Assert.That(active, Is.GreaterThanOrEqualTo(previous), $"Non-monotonic at offset {offset}");
            previous = active;
            if (seen.Count == 0 || seen[^1] != active)
                seen.Add(active);
        }

        Assert.That(seen, Is.EqualTo(new[] { 0, 1, 2, 3 }));
    }

    [Test]
    public void ResolveActiveHeadingIndexHandlesBoundariesEmptyFoldedAndLayoutShiftCases()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 800), Is.EqualTo(-1));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [null, double.NaN, double.PositiveInfinity], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 2000), Is.EqualTo(-1));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [180.0, 450.0, 900.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 2000), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [null, 180.0, 450.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 2000), Is.EqualTo(1));
            // Short non-scrollable or barely-scrollable docs at offset 0 must stay on first heading
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [40.0, 220.0, 380.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 500), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [40.0, 220.0, 760.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 803), Is.EqualTo(0));
            // Bottom snap selects final visible heading even before it reaches top reading zone
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-1400.0, -900.0, -400.0, 350.0], scrollOffsetY: 1597, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(3));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-1400.0, -900.0, 350.0, null], scrollOffsetY: 1597, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(2));
            // Font/window resize shifts heading layout without scrolling
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-50.0, 260.0, 600.0], scrollOffsetY: 300, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-20.0, 180.0, 500.0], scrollOffsetY: 300, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(1));
        });
    }

    [Test]
    public void StatePreventsJumpBounceRespectsTocFocusAndHonorsManualTocScrollCooldown()
    {
        var state = new MarkdownContentsScrollSpyState();

        // Long section where next heading is below reading zone (220), then advances when it enters
        state.BeginProgrammaticJump(2, nowMs: 1_000);
        var suppressed = state.Evaluate([10.0, 260.0, 600.0], 20, 800, 2400, isTocFocused: false, force: false, nowMs: 1_500);
        Assert.Multiple(() =>
        {
            Assert.That(suppressed.HasTarget, Is.False);
            Assert.That(state.ActiveIndex, Is.EqualTo(2));
        });

        // Manual user scroll on document cancels suppression immediately
        state.NotifyManualDocumentScroll();
        var manualAfterJump = state.Evaluate([-500.0, 15.0, 450.0], 550, 800, 2400, isTocFocused: false, force: false, nowMs: 1_510);
        Assert.Multiple(() =>
        {
            Assert.That(manualAfterJump.HasTarget, Is.True);
            Assert.That(manualAfterJump.ActiveIndex, Is.EqualTo(1));
            Assert.That(manualAfterJump.ActiveChanged, Is.True);
            Assert.That(manualAfterJump.ShouldSyncSelection, Is.True);
            Assert.That(manualAfterJump.ShouldScrollTocIntoView, Is.True);
        });

        // When TOC ListBox holds keyboard focus, ActiveIndex updates without overwriting ListBox selection/scroll
        var whileFocused = state.Evaluate([-900.0, -400.0, 10.0], 980, 800, 2400, isTocFocused: true, force: false, nowMs: 2_500);
        Assert.Multiple(() =>
        {
            Assert.That(whileFocused.HasTarget, Is.True);
            Assert.That(whileFocused.ActiveIndex, Is.EqualTo(2));
            Assert.That(whileFocused.ActiveChanged, Is.True);
            Assert.That(whileFocused.ShouldSyncSelection, Is.False);
            Assert.That(whileFocused.ShouldScrollTocIntoView, Is.False);
        });

        // Manual TOC scrolling suppresses ScrollIntoView temporarily while still syncing active state
        state.NotifyManualTocScroll(nowMs: 3_000);
        var duringTocScroll = state.Evaluate([10.0, 400.0, 900.0], 50, 800, 2400, isTocFocused: false, force: false, nowMs: 3_800);
        var afterTocCooldown = state.Evaluate([-400.0, 10.0, 500.0], 450, 800, 2400, isTocFocused: false, force: false, nowMs: 4_600);
        var forcedReopen = state.Evaluate([-400.0, 10.0, 500.0], 450, 800, 2400, isTocFocused: false, force: true, nowMs: 4_700);

        Assert.Multiple(() =>
        {
            Assert.That(duringTocScroll.ActiveIndex, Is.EqualTo(0));
            Assert.That(duringTocScroll.ShouldSyncSelection, Is.True);
            Assert.That(duringTocScroll.ShouldScrollTocIntoView, Is.False);
            Assert.That(afterTocCooldown.ActiveIndex, Is.EqualTo(1));
            Assert.That(afterTocCooldown.ShouldScrollTocIntoView, Is.True);
            Assert.That(forcedReopen.ActiveChanged, Is.False);
            Assert.That(forcedReopen.ShouldSyncSelection, Is.True);
            Assert.That(forcedReopen.ShouldScrollTocIntoView, Is.True);
        });

        state.Reset();
        Assert.That(state.ActiveIndex, Is.EqualTo(-1));
    }

    [Test]
    public void AnchorTrackerResolvesAllTocSlugsUnderLazyRenderingAndClearsCleanly()
    {
        const string markdown = """
            # はじめに

            ## 1. 概要 (`codeView`)

            ## 1. 概要 (`codeView`)

            ### A & B / テスト

            #### H4 深い見出し

            ##### H5

            ###### H6
            """;

        var tracker = new MarkdownHeadingAnchorTracker();
        var renderer = new AvaloniaRenderer { IsLazyRenderingEnabled = true };
        tracker.Register(renderer);

        var pipeline = new MarkdownPipelineBuilder().Build();
        renderer.Render(Markdown.Parse(markdown, pipeline));
        var flat = MainWindow.FlattenMarkdownContents(TocEntry.BuildTree(renderer.HeadingEntries, 6)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(flat, Has.Length.EqualTo(7));
            foreach (var entry in flat)
            {
                Assert.That(tracker.TryGetAnchor(entry.Slug, out var control), Is.True, $"Missing anchor for {entry.Slug}");
                Assert.That(control, Is.InstanceOf<Control>());
            }
            Assert.That(tracker.TryGetAnchor("", out _), Is.False);
            Assert.That(tracker.TryGetAnchor("missing-slug", out _), Is.False);
        });

        tracker.Clear();
        Assert.That(tracker.TryGetAnchor(flat[0].Slug, out var afterClear), Is.False);
        Assert.That(afterClear, Is.Null);
    }

    [Test]
    public void ContentsItemRaisesPropertyChangedOnlyWhenActiveStateChanges()
    {
        var item = new MarkdownContentsItem(new TocEntry { Level = 2, Text = "節タイトル", Slug = "section", Children = [] });
        var notifications = new List<string?>();
        item.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        item.IsActive = false;
        item.IsActive = true;
        item.IsActive = true;
        item.IsActive = false;

        Assert.Multiple(() =>
        {
            Assert.That(item.Level, Is.EqualTo(2));
            Assert.That(item.Text, Is.EqualTo("節タイトル"));
            Assert.That(item.Slug, Is.EqualTo("section"));
            Assert.That(item.ToString(), Is.EqualTo("節タイトル"));
            Assert.That(notifications, Is.EqualTo(new[] { nameof(MarkdownContentsItem.IsActive), nameof(MarkdownContentsItem.IsActive) }));
        });
    }

    [Test]
    public void MainWindowXamlUsesMarkdownContentsItemAndActiveHeadingStyle()
    {
        var repoRoot = FindRepoRoot();
        var windowDoc = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "Presentation", "MainWindow.axaml"));
        var list = windowDoc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == "MarkdownContentsList");
        var template = list.Descendants(AvaloniaNs + "DataTemplate").First();
        var styles = list.Descendants(AvaloniaNs + "Style")
            .Select(s => s.Attribute("Selector")?.Value)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(template.Attribute(XamlNs + "DataType")?.Value, Is.EqualTo("vm:MarkdownContentsItem"));
            Assert.That(styles, Does.Contain("TextBlock.active-heading"));
            Assert.That(list.ToString(), Does.Contain("IsActive"));
        });
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
