using Avalonia;
using CodeView.Operations;

namespace CodeView.Presentation;

internal enum TabDragActionKind
{
    None,
    Reorder,
    SplitLeft,
    SplitRight,
    MoveToOtherPane
}

/// <summary>
/// VirtualizingStackPanel により実体化済みかつ可視範囲と交差するタブ 1 件の座標情報。
/// </summary>
internal readonly record struct VisibleTabSlot(int CollectionIndex, double Left, double Right);

/// <summary>
/// 同一ペイン内タブ入れ替えの算出結果。
/// </summary>
internal readonly record struct TabReorderTarget(int InsertSlot, int TargetIndex, double IndicatorX, bool IsNoOp);

/// <summary>
/// ポインタ位置に対するドロップ先の統合判定結果（排他）。
/// </summary>
internal readonly record struct TabDragResolution(
    TabDragActionKind Action,
    TabReorderTarget? Reorder = null,
    EditorPaneId? TargetPane = null)
{
    internal static TabDragResolution None => new(TabDragActionKind.None);
}

internal static class TabDragMath
{
    internal const double DragStartThresholdDip = 6.0;
    internal const double DragStartThresholdSquaredDip = DragStartThresholdDip * DragStartThresholdDip; // 36.0
    internal const double ChipOffsetX = 12.0;
    internal const double ChipOffsetY = 12.0;
    internal const double SplitEdgeZoneRatio = 0.40;
    internal const double TabBarVerticalToleranceDip = 6.0;
    internal const double InsertIndicatorWidthDip = 3.0;

    /// <summary>
    /// 押下原点から現在位置までのユークリッド距離が開始しきい値（6.0 DIP）以上か判定する。
    /// 非有限座標は安全側として未超過（false）を返す。
    /// </summary>
    internal static bool HasExceededDragThreshold(Point origin, Point current)
    {
        if (!IsFinite(origin) || !IsFinite(current))
            return false;

        var dx = current.X - origin.X;
        var dy = current.Y - origin.Y;
        return dx * dx + dy * dy >= DragStartThresholdSquaredDip;
    }

    /// <summary>
    /// 半開区間 [X, Right) × [Y, Bottom) による矩形内判定。
    /// 隣接ペインやスプリッタ境界での二重一致を防ぐ。
    /// </summary>
    internal static bool ContainsPointHalfOpen(Rect bounds, Point point)
    {
        if (!IsFinite(point) || !IsFiniteRect(bounds))
            return false;

        return point.X >= bounds.X && point.X < bounds.Right
            && point.Y >= bounds.Y && point.Y < bounds.Bottom;
    }

    /// <summary>
    /// 1 ペイン・2 ペイン共通で、タブバー下端を最大 TabBarVerticalToleranceDip（6.0 DIP）延長した
    /// 入れ替え判定領域を返す（下端は sourcePaneBounds.Bottom でクランプ）。
    /// バナー／検索欄／コード領域の上端 6.0 DIP と重なる部分は優先 1（タブバー入れ替え）が優先する。
    /// </summary>
    internal static Rect ComputeReorderTabBarZone(Rect tabBarBounds, Rect sourcePaneBounds)
    {
        if (!IsFiniteRect(tabBarBounds))
            return default;

        var bottom = tabBarBounds.Bottom + TabBarVerticalToleranceDip;
        if (double.IsFinite(sourcePaneBounds.Bottom) && sourcePaneBounds.Bottom >= tabBarBounds.Bottom)
            bottom = Math.Min(bottom, sourcePaneBounds.Bottom);

        return new Rect(tabBarBounds.X, tabBarBounds.Y, tabBarBounds.Width, Math.Max(0, bottom - tabBarBounds.Y));
    }

    /// <summary>
    /// 実体化済みコンテナのタブ座標をタブバー可視範囲 [tabBarBounds.X, tabBarBounds.Right] へ部分クリップする。
    /// 範囲外・非有限・幅 0 以下・非交差の項目は null を返す。
    /// 自動横スクロール非採用のため、部分クリップされた端タブの前後双方への到達性を保つ目的で
    /// <see cref="ResolveReorderTarget"/> はクリップ後の可視部分の中心（(Left + Right) / 2）で前後判定する。
    /// </summary>
    internal static VisibleTabSlot? ClipVisibleTabSlot(int collectionIndex, int totalCount, double left, double right, Rect tabBarBounds)
    {
        if (totalCount < 2 || collectionIndex < 0 || collectionIndex >= totalCount
            || !double.IsFinite(left) || !double.IsFinite(right) || right <= left
            || !double.IsFinite(tabBarBounds.X) || !double.IsFinite(tabBarBounds.Width)
            || tabBarBounds.Width <= 0)
        {
            return null;
        }

        var clippedLeft = Math.Max(left, tabBarBounds.X);
        var clippedRight = Math.Min(right, tabBarBounds.Right);
        return clippedRight > clippedLeft
            ? new VisibleTabSlot(collectionIndex, clippedLeft, clippedRight)
            : null;
    }

    /// <summary>
    /// 可視タブスロットから全タブコレクション上の挿入スロットおよび移動元削除補正後インデックスを算出する。
    /// 末尾可視タブの右半分は totalCount ではなく last.CollectionIndex + 1 を返す。
    /// 部分クリップされた端タブでも前／後ろ双方への挿入到達性を保つため、
    /// 元タブ全体ではなく可視部分 [slot.Left, slot.Right] の中心 midX で前後判定する（挿入バーは常時リアルタイム表示）。
    /// </summary>
    internal static TabReorderTarget? ResolveReorderTarget(
        int sourceIndex,
        int totalCount,
        IReadOnlyList<VisibleTabSlot> visibleSlots,
        Point pointerInWorkspace,
        Rect tabBarZoneBounds)
    {
        if (totalCount < 2 || sourceIndex < 0 || sourceIndex >= totalCount
            || visibleSlots.Count == 0 || !ContainsPointHalfOpen(tabBarZoneBounds, pointerInWorkspace))
        {
            return null;
        }

        var insertSlot = -1;
        var indicatorX = 0.0;
        for (var i = 0; i < visibleSlots.Count; i++)
        {
            var slot = visibleSlots[i];
            if (!double.IsFinite(slot.Left) || !double.IsFinite(slot.Right)
                || slot.Right <= slot.Left
                || slot.CollectionIndex < 0 || slot.CollectionIndex >= totalCount)
            {
                continue;
            }

            var midX = slot.Left + (slot.Right - slot.Left) * 0.5;
            if (pointerInWorkspace.X < midX)
            {
                insertSlot = slot.CollectionIndex;
                indicatorX = slot.Left;
                break;
            }

            insertSlot = slot.CollectionIndex + 1;
            indicatorX = slot.Right;
        }

        if (insertSlot < 0 || insertSlot > totalCount)
            return null;

        var isNoOp = insertSlot == sourceIndex || insertSlot == sourceIndex + 1;
        var targetIndex = isNoOp
            ? -1
            : (insertSlot < sourceIndex ? insertSlot : insertSlot - 1);

        var clampedX = Math.Clamp(
            indicatorX,
            tabBarZoneBounds.X,
            Math.Max(tabBarZoneBounds.X, tabBarZoneBounds.Right - InsertIndicatorWidthDip));
        return new TabReorderTarget(insertSlot, targetIndex, clampedX, isNoOp);
    }

    internal static Rect ComputeReorderBarRect(double indicatorX, Rect tabBarBounds)
    {
        if (!double.IsFinite(indicatorX) || !IsFiniteRect(tabBarBounds))
            return default;

        return new Rect(indicatorX, tabBarBounds.Y + 2, InsertIndicatorWidthDip, Math.Max(0, tabBarBounds.Height - 4));
    }

    /// <summary>
    /// 1 ペイン時のコード表示領域を横幅 40% / 中央 20%（キャンセル帯） / 40% の半開区間で判定する。
    /// </summary>
    internal static TabDragActionKind ResolveSinglePaneSplitZone(Rect contentBounds, Point pointerInWorkspace)
    {
        if (!ContainsPointHalfOpen(contentBounds, pointerInWorkspace))
            return TabDragActionKind.None;

        var leftLimit = contentBounds.X + contentBounds.Width * SplitEdgeZoneRatio;
        var rightStart = contentBounds.X + contentBounds.Width * (1.0 - SplitEdgeZoneRatio);

        if (pointerInWorkspace.X < leftLimit)
            return TabDragActionKind.SplitLeft;
        if (pointerInWorkspace.X >= rightStart)
            return TabDragActionKind.SplitRight;
        return TabDragActionKind.None;
    }

    /// <summary>
    /// 分割後レイアウト（50% / 50%）を予告する視覚プレビュー矩形を返す。
    /// 入力判定領域（40% / 20% / 40%）とは明確に分離する。
    /// </summary>
    internal static Rect ComputeSplitPreviewRect(Rect contentBounds, TabDragActionKind splitAction)
    {
        if (!IsFiniteRect(contentBounds))
            return default;

        var halfWidth = contentBounds.Width * 0.5;
        return splitAction switch
        {
            TabDragActionKind.SplitLeft => new Rect(contentBounds.X, contentBounds.Y, halfWidth, contentBounds.Height),
            TabDragActionKind.SplitRight => new Rect(contentBounds.X + halfWidth, contentBounds.Y, contentBounds.Width - halfWidth, contentBounds.Height),
            _ => default
        };
    }

    /// <summary>
    /// 優先順位（タブバー入れ替え > 1 ペイン左右分割 > 2 ペイン反対側移動）に従ってドロップ先を統合解決する。
    /// </summary>
    internal static TabDragResolution ResolveTabDragTarget(
        EditorPaneId sourcePane,
        int sourceIndex,
        int sourceTabCount,
        bool isSplit,
        Point pointerInWorkspace,
        Rect sourceTabBarBounds,
        IReadOnlyList<VisibleTabSlot> visibleSourceSlots,
        Rect leftPaneBounds,
        Rect rightPaneBounds,
        Rect singlePaneContentBounds)
    {
        if (!IsFinite(pointerInWorkspace))
            return TabDragResolution.None;

        // 優先 1: 移動元ペインのタブバー入れ替えゾーン（2 件以上・1/2 ペイン共通で最大 6.0 DIP 延長）
        if (sourceTabCount >= 2)
        {
            var sourcePaneBounds = sourcePane == EditorPaneId.Left ? leftPaneBounds : rightPaneBounds;
            var reorderZone = ComputeReorderTabBarZone(sourceTabBarBounds, sourcePaneBounds);
            if (ContainsPointHalfOpen(reorderZone, pointerInWorkspace))
            {
                var reorder = ResolveReorderTarget(sourceIndex, sourceTabCount, visibleSourceSlots, pointerInWorkspace, reorderZone);
                return reorder is { } target
                    ? new TabDragResolution(TabDragActionKind.Reorder, Reorder: target)
                    : TabDragResolution.None;
            }
        }

        // 優先 2: 1 ペイン複数タブ時のコード表示領域左右分割ゾーン
        if (!isSplit && sourceTabCount >= 2)
        {
            var splitAction = ResolveSinglePaneSplitZone(singlePaneContentBounds, pointerInWorkspace);
            return splitAction is TabDragActionKind.SplitLeft or TabDragActionKind.SplitRight
                ? new TabDragResolution(splitAction)
                : TabDragResolution.None;
        }

        // 優先 3: 2 ペイン時の反対側ペイン移動ゾーン（スプリッタ幅 6 DIP 上は null → None）
        if (isSplit)
        {
            var destPane = ResolveDropTargetPane(sourcePane, pointerInWorkspace, leftPaneBounds, rightPaneBounds, isSplit: true);
            return destPane is { } dest
                ? new TabDragResolution(TabDragActionKind.MoveToOtherPane, TargetPane: dest)
                : TabDragResolution.None;
        }

        return TabDragResolution.None;
    }

    /// <summary>
    /// SplitWorkspaceGrid 論理座標系上のポインタ位置からドロップ先ペインを解決する。
    /// 1 ペイン時・移動元ペイン上・スプリッタ領域上・領域外・非有限値は null を返す。
    /// </summary>
    internal static EditorPaneId? ResolveDropTargetPane(
        EditorPaneId sourcePane,
        Point pointerInWorkspace,
        Rect leftPaneBounds,
        Rect rightPaneBounds,
        bool isSplit)
    {
        if (!isSplit || !IsFinite(pointerInWorkspace))
            return null;

        return sourcePane switch
        {
            EditorPaneId.Left when ContainsPointHalfOpen(rightPaneBounds, pointerInWorkspace) => EditorPaneId.Right,
            EditorPaneId.Right when ContainsPointHalfOpen(leftPaneBounds, pointerInWorkspace) => EditorPaneId.Left,
            _ => null
        };
    }

    /// <summary>
    /// ポインタ追従タブチップの左上座標を SplitWorkspaceGrid 範囲内へクランプする。
    /// </summary>
    internal static Point ClampChipPosition(Point pointerInWorkspace, Size chipSize, Size workspaceSize)
    {
        if (!IsFinite(pointerInWorkspace))
            return default;

        var chipWidth = double.IsFinite(chipSize.Width) && chipSize.Width > 0 ? chipSize.Width : 0;
        var chipHeight = double.IsFinite(chipSize.Height) && chipSize.Height > 0 ? chipSize.Height : 0;
        var maxX = double.IsFinite(workspaceSize.Width) ? Math.Max(0, workspaceSize.Width - chipWidth) : 0;
        var maxY = double.IsFinite(workspaceSize.Height) ? Math.Max(0, workspaceSize.Height - chipHeight) : 0;

        return new Point(
            Math.Clamp(pointerInWorkspace.X + ChipOffsetX, 0, maxX),
            Math.Clamp(pointerInWorkspace.Y + ChipOffsetY, 0, maxY));
    }

    private static bool IsFinite(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y);

    private static bool IsFiniteRect(Rect bounds) =>
        double.IsFinite(bounds.X) && double.IsFinite(bounds.Y)
        && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height)
        && bounds.Width > 0 && bounds.Height > 0;
}
