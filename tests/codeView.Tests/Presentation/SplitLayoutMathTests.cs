using Avalonia.Input;
using CodeView.Git;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class SplitLayoutMathTests
{
    // SV-06: 通常幅・狭幅・極端狭幅の有効最小幅、既存サイドバー最小幅保護、比率復元、狭幅 Diff 判定
    [Test]
    public void SV06_EffectiveMinPaneWidthNeverOverflowsCenterWidth()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(900), Is.EqualTo(240));
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(486), Is.EqualTo(240));
            // 680 DIP ウィンドウ + 左ツリー 160 + 右サイドバー 252 = 中央 268 DIP
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(268), Is.EqualTo(131));
            Assert.That(2 * SplitLayoutMath.ComputeEffectiveMinPaneWidth(268) + SplitLayoutLimits.SplitSplitterWidth, Is.LessThanOrEqualTo(268));
            // 246 DIP 未満の極端狭幅でもオーバーフローしない
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(200), Is.EqualTo(97));
            Assert.That(2 * SplitLayoutMath.ComputeEffectiveMinPaneWidth(200) + SplitLayoutLimits.SplitSplitterWidth, Is.LessThanOrEqualTo(200));
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(6), Is.EqualTo(0));
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(0), Is.EqualTo(0));
            Assert.That(SplitLayoutMath.ComputeEffectiveMinPaneWidth(double.NaN), Is.EqualTo(0));
        });
    }

    [Test]
    public void SV06_SidebarMaxWidthsPreserveExistingMinimums()
    {
        var (treeNarrow, sidebarNarrow) = SplitLayoutMath.ComputeSidebarMaxWidths(680, treeVisible: true, sidebarVisible: true, isSplit: true);
        var (treeWide, sidebarWide) = SplitLayoutMath.ComputeSidebarMaxWidths(1400, treeVisible: true, sidebarVisible: true, isSplit: true);
        var (treeSingle, sidebarSingle) = SplitLayoutMath.ComputeSidebarMaxWidths(1180, treeVisible: true, sidebarVisible: false, isSplit: false);

        Assert.Multiple(() =>
        {
            Assert.That(treeNarrow, Is.EqualTo(SplitLayoutLimits.MinimumTreeWidth));
            Assert.That(sidebarNarrow, Is.EqualTo(SplitLayoutLimits.MinimumSidebarWidth));
            Assert.That(treeWide, Is.GreaterThanOrEqualTo(SplitLayoutLimits.MinimumTreeWidth));
            Assert.That(sidebarWide, Is.GreaterThanOrEqualTo(SplitLayoutLimits.MinimumSidebarWidth));
            Assert.That(treeSingle, Is.GreaterThanOrEqualTo(SplitLayoutLimits.MinimumTreeWidth));
            Assert.That(sidebarSingle, Is.GreaterThanOrEqualTo(SplitLayoutLimits.MinimumSidebarWidth));
        });
    }

    [Test]
    public void SV06_SavedRatioPreservedAcrossNarrowResizeAndClampedOnDrag()
    {
        // 通常幅（900 DIP）で 70:30 比率へドラッグ確定
        var updated = SplitLayoutMath.UpdateSavedRatio(centerWidth: 900, actualLeftWidth: 625.8, currentRatio: 0.5);
        Assert.That(updated, Is.EqualTo(0.7).Within(0.01));

        // 狭幅（268 DIP）へ縮退しても保存比率は上書きされない
        var keptDuringNarrow = SplitLayoutMath.UpdateSavedRatio(centerWidth: 268, actualLeftWidth: 131, currentRatio: updated);
        Assert.That(keptDuringNarrow, Is.EqualTo(updated));

        var narrowResolved = SplitLayoutMath.ResolvePaneWidths(centerWidth: 268, savedLeftRatio: keptDuringNarrow);
        Assert.Multiple(() =>
        {
            Assert.That(narrowResolved.IsNarrowMode, Is.True);
            Assert.That(narrowResolved.EffectiveMinPaneWidth, Is.EqualTo(131));
            Assert.That(narrowResolved.LeftWidth, Is.GreaterThanOrEqualTo(131));
            Assert.That(narrowResolved.RightWidth, Is.GreaterThanOrEqualTo(131));
            Assert.That(narrowResolved.LeftWidth + narrowResolved.RightWidth + SplitLayoutLimits.SplitSplitterWidth, Is.LessThanOrEqualTo(268.001));
        });

        // ウィンドウ再拡大で元の 70:30 比率が復元される
        var wideRestored = SplitLayoutMath.ResolvePaneWidths(centerWidth: 1006, savedLeftRatio: keptDuringNarrow);
        Assert.Multiple(() =>
        {
            Assert.That(wideRestored.IsNarrowMode, Is.False);
            Assert.That(wideRestored.LeftWidth, Is.EqualTo(700).Within(10));
            Assert.That(wideRestored.RightWidth, Is.EqualTo(300).Within(10));
        });
    }

    [Test]
    public void SV06_NarrowDiffInitialModeDefaultsToUnifiedUnlessUserOverrode()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SplitLayoutMath.ResolveInitialDiffViewMode(519, GitDiffViewMode.SideBySide, overriddenByUser: false),
                Is.EqualTo(GitDiffViewMode.Unified));
            Assert.That(SplitLayoutMath.ResolveInitialDiffViewMode(520, GitDiffViewMode.SideBySide, overriddenByUser: false),
                Is.EqualTo(GitDiffViewMode.SideBySide));
            Assert.That(SplitLayoutMath.ResolveInitialDiffViewMode(300, GitDiffViewMode.SideBySide, overriddenByUser: true),
                Is.EqualTo(GitDiffViewMode.SideBySide));
            Assert.That(SplitLayoutMath.ResolveInitialDiffViewMode(800, GitDiffViewMode.Unified, overriddenByUser: false),
                Is.EqualTo(GitDiffViewMode.Unified));
        });
    }

    // SV-09 (キー判定部): US / JIS / ISO 配列の Ctrl+\ / Cmd+\ 吸収と修飾キー厳格判定
    [Test]
    public void SV09_SplitToggleKeyHandlesUsJisIsoBackslashVariants()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.OemPipe, PhysicalKey.Backslash, KeyModifiers.Control, KeyModifiers.Control), Is.True);
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.OemBackslash, PhysicalKey.IntlBackslash, KeyModifiers.Meta, KeyModifiers.Meta), Is.True);
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.None, PhysicalKey.IntlYen, KeyModifiers.Meta, KeyModifiers.Meta), Is.True);
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.None, PhysicalKey.IntlRo, KeyModifiers.Control, KeyModifiers.Control), Is.True);
            // 修飾キー不一致（Shift/Alt 併用や修飾なし）は拒否
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.OemPipe, PhysicalKey.Backslash, KeyModifiers.Control | KeyModifiers.Shift, KeyModifiers.Control), Is.False);
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.OemPipe, PhysicalKey.Backslash, KeyModifiers.None, KeyModifiers.Control), Is.False);
            Assert.That(SplitLayoutMath.IsSplitToggleKey(Key.D1, PhysicalKey.Digit1, KeyModifiers.Control, KeyModifiers.Control), Is.False);
        });
    }
}
