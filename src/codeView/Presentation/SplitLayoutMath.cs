using Avalonia.Input;
using CodeView.Git;

namespace CodeView.Presentation;

internal static class SplitLayoutLimits
{
    internal const double MinimumTreeWidth = 160.0;
    internal const double MinimumSidebarWidth = 252.0;
    internal const double MinimumSingleDocumentWidth = 224.0;
    internal const double PreferredSplitPaneWidth = 240.0;
    internal const double SplitSplitterWidth = 6.0;
    internal const double PreferredSplitCenterWidth = PreferredSplitPaneWidth * 2 + SplitSplitterWidth; // 486.0
    internal const double NarrowSplitPaneFloor = 120.0;
    internal const double NarrowDiffWidthThreshold = 520.0;
    internal const double DefaultLeftRatio = 0.5;
    internal const double MinSavedRatio = 0.1;
    internal const double MaxSavedRatio = 0.9;
}

internal readonly record struct SplitPaneWidthConstraints(
    double EffectiveMinPaneWidth,
    bool IsNarrowMode,
    double LeftWidth,
    double RightWidth);

internal static class SplitLayoutMath
{
    /// <summary>
    /// 中央領域実幅から各ペインの有効最小幅を算出する。
    /// 常に 2 * EffectiveMinPaneWidth + SplitSplitterWidth &lt;= centerWidth を満たす。
    /// </summary>
    internal static double ComputeEffectiveMinPaneWidth(double centerWidth)
    {
        if (!double.IsFinite(centerWidth) || centerWidth <= SplitLayoutLimits.SplitSplitterWidth)
            return 0;

        var halfAvailable = Math.Floor((centerWidth - SplitLayoutLimits.SplitSplitterWidth) / 2.0);
        if (centerWidth >= SplitLayoutLimits.PreferredSplitCenterWidth)
            return SplitLayoutLimits.PreferredSplitPaneWidth;

        return Math.Max(0, Math.Min(SplitLayoutLimits.PreferredSplitPaneWidth, halfAvailable));
    }

    /// <summary>
    /// ウィンドウ幅・サイドバー表示状態・2 ペイン有無からツリーおよび右サイドバーの MaxWidth を算出する。
    /// 既存サイドバー最小幅（160 / 252 DIP）は常に保護する。
    /// </summary>
    internal static (double TreeMaxWidth, double SidebarMaxWidth) ComputeSidebarMaxWidths(
        double windowWidth, bool treeVisible, bool sidebarVisible, bool isSplit)
    {
        if (!double.IsFinite(windowWidth) || windowWidth <= 0)
            return (SplitLayoutLimits.MinimumTreeWidth, SplitLayoutLimits.MinimumSidebarWidth);

        var targetCenter = isSplit
            ? SplitLayoutLimits.PreferredSplitCenterWidth
            : SplitLayoutLimits.MinimumSingleDocumentWidth;

        if (treeVisible && sidebarVisible)
        {
            var treeMax = Math.Max(SplitLayoutLimits.MinimumTreeWidth,
                Math.Min(windowWidth * 0.30, windowWidth - SplitLayoutLimits.MinimumSidebarWidth - targetCenter));
            var sidebarMax = Math.Max(SplitLayoutLimits.MinimumSidebarWidth,
                Math.Min(windowWidth * 0.40, windowWidth - treeMax - targetCenter));
            return (treeMax, sidebarMax);
        }

        if (isSplit)
        {
            var splitTreeMax = Math.Max(SplitLayoutLimits.MinimumTreeWidth,
                Math.Min(windowWidth * 0.48, windowWidth - targetCenter));
            var splitSidebarMax = Math.Max(SplitLayoutLimits.MinimumSidebarWidth,
                Math.Min(windowWidth * 0.55, windowWidth - targetCenter));
            return (splitTreeMax, splitSidebarMax);
        }

        return (
            Math.Max(SplitLayoutLimits.MinimumTreeWidth, windowWidth * 0.48),
            Math.Max(SplitLayoutLimits.MinimumSidebarWidth, windowWidth * 0.55));
    }

    /// <summary>
    /// 保持比率（0..1）と中央領域幅から左右幅（有効最小幅クランプ済み）を算出する。
    /// </summary>
    internal static SplitPaneWidthConstraints ResolvePaneWidths(double centerWidth, double savedLeftRatio)
    {
        if (!double.IsFinite(centerWidth) || centerWidth <= SplitLayoutLimits.SplitSplitterWidth)
            return new(0, IsNarrowMode: true, LeftWidth: 0, RightWidth: 0);

        var effectiveMin = ComputeEffectiveMinPaneWidth(centerWidth);
        var isNarrow = centerWidth < SplitLayoutLimits.PreferredSplitCenterWidth;
        var available = centerWidth - SplitLayoutLimits.SplitSplitterWidth;
        var ratio = double.IsFinite(savedLeftRatio)
            ? Math.Clamp(savedLeftRatio, SplitLayoutLimits.MinSavedRatio, SplitLayoutLimits.MaxSavedRatio)
            : SplitLayoutLimits.DefaultLeftRatio;

        var maxLeft = Math.Max(effectiveMin, available - effectiveMin);
        var left = Math.Clamp(available * ratio, effectiveMin, maxLeft);
        var right = Math.Max(effectiveMin, available - left);
        return new(effectiveMin, isNarrow, left, right);
    }

    /// <summary>
    /// ドラッグ確定後の実幅から新しい保存比率を算出する。
    /// 狭幅で調整余地がない場合は既存比率を上書きせず保持する。
    /// </summary>
    internal static double UpdateSavedRatio(double centerWidth, double actualLeftWidth, double currentRatio)
    {
        var fallback = double.IsFinite(currentRatio)
            ? Math.Clamp(currentRatio, SplitLayoutLimits.MinSavedRatio, SplitLayoutLimits.MaxSavedRatio)
            : SplitLayoutLimits.DefaultLeftRatio;

        if (!double.IsFinite(centerWidth) || !double.IsFinite(actualLeftWidth)
            || centerWidth < SplitLayoutLimits.PreferredSplitCenterWidth)
        {
            return fallback;
        }

        var available = centerWidth - SplitLayoutLimits.SplitSplitterWidth;
        if (available <= SplitLayoutLimits.PreferredSplitPaneWidth * 2)
            return fallback;

        return Math.Clamp(actualLeftWidth / available, SplitLayoutLimits.MinSavedRatio, SplitLayoutLimits.MaxSavedRatio);
    }

    /// <summary>
    /// 狭幅ペインで Diff タブを開く際の初期表示モードを決定する。
    /// </summary>
    internal static GitDiffViewMode ResolveInitialDiffViewMode(double paneWidth, GitDiffViewMode requested, bool overriddenByUser)
    {
        if (overriddenByUser || requested == GitDiffViewMode.Unified)
            return requested;

        if (double.IsFinite(paneWidth) && paneWidth > 0 && paneWidth < SplitLayoutLimits.NarrowDiffWidthThreshold)
            return GitDiffViewMode.Unified;

        return requested;
    }

    /// <summary>
    /// 分割トグルショートカット（Windows: Ctrl+\ / macOS: Cmd+\）の US / JIS / ISO 配列差吸収判定。
    /// </summary>
    internal static bool IsSplitToggleKey(Key key, PhysicalKey physicalKey, KeyModifiers modifiers, KeyModifiers primaryModifier)
    {
        if (modifiers != primaryModifier)
            return false;

        if (key is Key.OemPipe or Key.OemBackslash)
            return true;

        return physicalKey is PhysicalKey.Backslash
            or PhysicalKey.IntlYen
            or PhysicalKey.IntlBackslash
            or PhysicalKey.IntlRo;
    }
}
