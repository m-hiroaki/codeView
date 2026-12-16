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

    [Test]
    public void ResolveActiveHeadingIndexTracksNearestPassedHeadingAcrossScrollPositions()
    {
        var threshold = MarkdownContentsScrollSpy.DefaultActivationThreshold;

        Assert.Multiple(() =>
        {
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [50.0, 400.0, 900.0, 1400.0], scrollOffsetY: 0, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [threshold, 200.0, 700.0, 1200.0], scrollOffsetY: 80, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-500.0, threshold, 420.0, 920.0], scrollOffsetY: 600, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(1));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-500.0, threshold + 0.01, 420.0, 920.0], scrollOffsetY: 599, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-900.0, -400.0, 10.0, 480.0], scrollOffsetY: 1000, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(2));
        });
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
            // Bottom snap selects final visible heading even before it reaches top threshold
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-1400.0, -900.0, -400.0, 150.0], scrollOffsetY: 1597, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(3));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-1400.0, -900.0, 150.0, null], scrollOffsetY: 1597, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(2));
            // Font/window resize shifts heading layout without scrolling
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-50.0, 120.0, 600.0], scrollOffsetY: 300, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(0));
            Assert.That(MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
                [-20.0, 18.0, 400.0], scrollOffsetY: 300, viewportHeight: 800, extentHeight: 2400), Is.EqualTo(1));
        });
    }

    [Test]
    public void StatePreventsJumpBounceRespectsTocFocusAndHonorsManualTocScrollCooldown()
    {
        var state = new MarkdownContentsScrollSpyState();

        // Programmatic jump suppresses bounce inside suppression window
        state.BeginProgrammaticJump(2, nowMs: 1_000);
        var suppressed = state.Evaluate([10.0, 200.0, 600.0], 20, 800, 2400, isTocFocused: false, force: false, nowMs: 1_500);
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
