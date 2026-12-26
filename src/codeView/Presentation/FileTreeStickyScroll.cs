namespace CodeView.Presentation;

internal static class FileTreeStickyScroll
{
    internal const double DefaultRowHeight = 22.0;
    internal const int MaxStickyLines = 5;
    internal const double MaxViewportRatio = 0.4;
    internal const double WheelStepLines = 3.0;
    private const double Epsilon = 1e-6;

    internal static int ComputeMaxStickyLines(double viewportHeight, double rowHeight)
    {
        if (!double.IsFinite(viewportHeight) || !double.IsFinite(rowHeight)
            || viewportHeight <= 0 || rowHeight <= 0)
        {
            return 0;
        }

        var lines = Math.Floor(viewportHeight * MaxViewportRatio / rowHeight);
        if (!double.IsFinite(lines) || lines >= MaxStickyLines)
            return MaxStickyLines;
        return lines <= 0 ? 0 : (int)lines;
    }

    internal static IReadOnlyList<FileTreeRow> ComputeStickyRows(
        IReadOnlyList<FileTreeRow> rows,
        double scrollOffsetY,
        double viewportHeight,
        double rowHeight)
    {
        if (rows.Count == 0 || !double.IsFinite(scrollOffsetY) || scrollOffsetY <= Epsilon)
            return [];

        var maxLines = ComputeMaxStickyLines(viewportHeight, rowHeight);
        if (maxLines <= 0)
            return [];

        List<FileTreeRow>? result = null;
        for (var slot = 0; slot < maxLines; slot++)
        {
            var slotTopY = scrollOffsetY + slot * rowHeight;
            var slotBottomY = slotTopY + rowHeight;
            var topIndex = (int)Math.Floor(slotTopY / rowHeight + Epsilon);
            var bottomIndex = (int)Math.Floor(slotBottomY / rowHeight + Epsilon);
            if (topIndex < 0 || bottomIndex >= rows.Count)
                break;

            var hasPartialTop = slotTopY - topIndex * rowHeight > Epsilon;
            var topAncestor = FindAncestorAtDepth(rows[topIndex], slot, includeSelf: hasPartialTop);
            if (topAncestor is null || !topAncestor.CanExpand || !topAncestor.Node.IsExpanded)
                break;

            var bottomAncestor = FindAncestorAtDepth(rows[bottomIndex], slot, includeSelf: false);
            if (!ReferenceEquals(topAncestor, bottomAncestor))
                break;

            if (slot == 0 ? topAncestor.Parent is not null : !ReferenceEquals(topAncestor.Parent, result![slot - 1]))
                break;

            result ??= new List<FileTreeRow>(maxLines);
            result.Add(topAncestor);
        }

        return result is null ? [] : result;
    }

    internal static double ComputeJumpScrollOffset(
        int rowIndex,
        int rowDepth,
        int maxStickyLines,
        double rowHeight,
        double extentHeight,
        double viewportHeight)
    {
        if (rowIndex <= 0 || !double.IsFinite(rowHeight) || rowHeight <= 0)
            return 0;

        var reservedParentRows = Math.Clamp(rowDepth, 0, Math.Max(0, maxStickyLines));
        var target = Math.Max(0, (rowIndex - reservedParentRows) * rowHeight);
        if (double.IsFinite(extentHeight) && double.IsFinite(viewportHeight)
            && extentHeight >= 0 && viewportHeight >= 0)
        {
            return Math.Clamp(target, 0, Math.Max(0, extentHeight - viewportHeight));
        }

        return target;
    }

    internal static double? ComputeRevealScrollOffset(
        int rowIndex,
        double currentScrollOffsetY,
        int stickyLineCount,
        double rowHeight,
        double extentHeight,
        double viewportHeight)
    {
        if (rowIndex < 0 || stickyLineCount <= 0
            || !double.IsFinite(currentScrollOffsetY) || !double.IsFinite(rowHeight) || rowHeight <= 0)
        {
            return null;
        }

        var rowTop = rowIndex * rowHeight;
        var stickyHeight = stickyLineCount * rowHeight;
        if (rowTop >= currentScrollOffsetY + stickyHeight - Epsilon)
            return null;

        var target = Math.Max(0, rowTop - stickyHeight);
        if (double.IsFinite(extentHeight) && double.IsFinite(viewportHeight)
            && extentHeight >= 0 && viewportHeight >= 0)
        {
            target = Math.Clamp(target, 0, Math.Max(0, extentHeight - viewportHeight));
        }

        return Math.Abs(target - currentScrollOffsetY) <= Epsilon ? null : target;
    }

    internal static double ComputeWheelScrollOffset(
        double currentScrollOffsetY,
        double wheelDeltaY,
        double rowHeight,
        double extentHeight,
        double viewportHeight)
    {
        if (!double.IsFinite(currentScrollOffsetY))
            return 0;

        if (!double.IsFinite(wheelDeltaY) || wheelDeltaY == 0
            || !double.IsFinite(rowHeight) || rowHeight <= 0)
        {
            return currentScrollOffsetY;
        }

        var maxOffset = double.IsFinite(extentHeight) && double.IsFinite(viewportHeight)
            ? Math.Max(0, extentHeight - viewportHeight)
            : Math.Max(0, currentScrollOffsetY);
        return Math.Clamp(currentScrollOffsetY - wheelDeltaY * rowHeight * WheelStepLines, 0, maxOffset);
    }

    private static FileTreeRow? FindAncestorAtDepth(FileTreeRow row, int targetDepth, bool includeSelf)
    {
        FileTreeRow? current = includeSelf ? row : row.Parent;
        while (current is not null && current.Depth > targetDepth)
            current = current.Parent;
        return current is not null && current.Depth == targetDepth ? current : null;
    }
}
