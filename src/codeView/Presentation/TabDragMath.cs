using Avalonia;
using CodeView.Operations;

namespace CodeView.Presentation;

internal static class TabDragMath
{
    internal const double DragStartThresholdDip = 6.0;
    internal const double DragStartThresholdSquaredDip = DragStartThresholdDip * DragStartThresholdDip; // 36.0
    internal const double ChipOffsetX = 12.0;
    internal const double ChipOffsetY = 12.0;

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
        if (!IsFinite(point) || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y)
            || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
            || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        return point.X >= bounds.X && point.X < bounds.Right
            && point.Y >= bounds.Y && point.Y < bounds.Bottom;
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
}
