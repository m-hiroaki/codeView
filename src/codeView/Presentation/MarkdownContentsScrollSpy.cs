using System.ComponentModel;
using Avalonia.Controls;
using MarkView.Avalonia;
using MarkView.Avalonia.Extensions;
using MarkView.Avalonia.Rendering;

namespace CodeView.Presentation;

internal sealed class MarkdownContentsItem(TocEntry entry) : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs IsActiveChangedArgs = new(nameof(IsActive));
    private bool _isActive;

    public TocEntry Entry { get; } = entry;
    public int Level => Entry.Level;
    public string Text => Entry.Text;
    public string Slug => Entry.Slug;

    public bool IsActive
    {
        get => _isActive;
        internal set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, IsActiveChangedArgs);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Entry.Text;
}

internal sealed class MarkdownHeadingAnchorTracker : IMarkViewExtension
{
    private AvaloniaRenderer? _renderer;

    public void Register(AvaloniaRenderer renderer) => _renderer = renderer;

    public bool TryGetAnchor(string slug, out Control? control)
    {
        if (!string.IsNullOrEmpty(slug) && _renderer is { } renderer && renderer.Anchors.TryGetValue(slug, out var found))
        {
            control = found;
            return true;
        }
        control = null;
        return false;
    }

    public void Clear() => _renderer = null;
}

internal readonly record struct ScrollSpyUpdate(
    int ActiveIndex,
    bool ActiveChanged,
    bool ShouldSyncSelection,
    bool ShouldScrollTocIntoView)
{
    public bool HasTarget => ActiveIndex >= 0;
    public static ScrollSpyUpdate NoChange { get; } = new(-1, false, false, false);
}

internal static class MarkdownContentsScrollSpy
{
    internal const double MinReadingZoneHeight = 48.0;
    internal const double MaxReadingZoneHeight = 220.0;
    internal const double ReadingZoneRatio = 0.30;
    internal const double DefaultReadingZoneFallback = 120.0;
    internal const double TopEdgeTolerance = 4.0;
    internal const double DefaultBottomTolerance = 4.0;

    internal static double ComputeReadingZoneHeight(double viewportHeight)
    {
        if (!double.IsFinite(viewportHeight) || viewportHeight <= 0)
            return DefaultReadingZoneFallback;

        return Math.Clamp(viewportHeight * ReadingZoneRatio, MinReadingZoneHeight, MaxReadingZoneHeight);
    }

    internal static int ResolveActiveHeadingIndex(
        IReadOnlyList<double?> headingViewportTops,
        double scrollOffsetY,
        double viewportHeight,
        double extentHeight,
        double? activationThreshold = null,
        double bottomTolerance = DefaultBottomTolerance)
    {
        ArgumentNullException.ThrowIfNull(headingViewportTops);

        var readingZone = activationThreshold is { } explicitThreshold && double.IsFinite(explicitThreshold)
            ? Math.Max(0.0, explicitThreshold)
            : ComputeReadingZoneHeight(viewportHeight);

        var firstValidIndex = -1;
        var lastValidIndex = -1;
        var lastAboveIndex = -1;
        var firstInZoneIndex = -1;

        for (var i = 0; i < headingViewportTops.Count; i++)
        {
            if (headingViewportTops[i] is not { } top || !double.IsFinite(top))
                continue;

            if (firstValidIndex < 0)
                firstValidIndex = i;
            lastValidIndex = i;

            if (top < -TopEdgeTolerance)
                lastAboveIndex = i;
            else if (firstInZoneIndex < 0 && top <= readingZone)
                firstInZoneIndex = i;
        }

        if (firstValidIndex < 0)
            return -1;

        if (double.IsFinite(scrollOffsetY) && scrollOffsetY <= 1.0)
            return firstValidIndex;

        var maxOffset = double.IsFinite(extentHeight) && double.IsFinite(viewportHeight)
            ? Math.Max(0.0, extentHeight - viewportHeight)
            : 0.0;

        if (double.IsFinite(scrollOffsetY) && scrollOffsetY > 1.0 && maxOffset > 1.0
            && scrollOffsetY >= maxOffset - bottomTolerance)
        {
            return lastValidIndex;
        }

        if (firstInZoneIndex >= 0)
            return firstInZoneIndex;

        return lastAboveIndex >= 0 ? lastAboveIndex : firstValidIndex;
    }
}

internal sealed class MarkdownContentsScrollSpyState
{
    internal const long JumpSuppressionMs = 1000;
    internal const long TocManualScrollSuppressionMs = 1500;

    private long _jumpSuppressUntilMs;
    private long _tocScrollSuppressUntilMs;

    public int ActiveIndex { get; private set; } = -1;

    public void BeginProgrammaticJump(int targetIndex, long nowMs)
    {
        ActiveIndex = targetIndex;
        _jumpSuppressUntilMs = checked(nowMs + JumpSuppressionMs);
        _tocScrollSuppressUntilMs = 0;
    }

    public void NotifyManualDocumentScroll() => _jumpSuppressUntilMs = 0;

    public void NotifyManualTocScroll(long nowMs) =>
        _tocScrollSuppressUntilMs = checked(nowMs + TocManualScrollSuppressionMs);

    public bool IsJumpSuppressed(long nowMs) => nowMs < _jumpSuppressUntilMs;

    public bool IsTocAutoScrollSuppressed(long nowMs) => nowMs < _tocScrollSuppressUntilMs;

    public void Reset()
    {
        ActiveIndex = -1;
        _jumpSuppressUntilMs = 0;
        _tocScrollSuppressUntilMs = 0;
    }

    public ScrollSpyUpdate Evaluate(
        IReadOnlyList<double?> headingViewportTops,
        double scrollOffsetY,
        double viewportHeight,
        double extentHeight,
        bool isTocFocused,
        bool force,
        long nowMs)
    {
        if (!force && IsJumpSuppressed(nowMs))
            return ScrollSpyUpdate.NoChange;

        var nextIndex = MarkdownContentsScrollSpy.ResolveActiveHeadingIndex(
            headingViewportTops, scrollOffsetY, viewportHeight, extentHeight);
        if (nextIndex < 0)
            return ScrollSpyUpdate.NoChange;

        var activeChanged = nextIndex != ActiveIndex;
        ActiveIndex = nextIndex;

        var shouldSyncSelection = !isTocFocused && (activeChanged || force);
        var shouldScrollTocIntoView = !isTocFocused && !IsTocAutoScrollSuppressed(nowMs) && (activeChanged || force);
        return new ScrollSpyUpdate(nextIndex, activeChanged, shouldSyncSelection, shouldScrollTocIntoView);
    }
}
