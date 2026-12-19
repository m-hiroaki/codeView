using CodeView.Navigation.CallHierarchy;

namespace CodeView.Presentation;

internal readonly record struct FlowPoint(double X, double Y);

internal readonly record struct FlowRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;

    public bool Contains(double px, double py) =>
        px >= X && px <= Right && py >= Y && py <= Bottom;
}

internal sealed record FlowNodeVisual(
    CallHierarchyNode? Node,
    CallHierarchyDirection? Side,
    bool IsOrigin,
    bool IsOverflowSummary,
    FlowRect Bounds,
    string PrimaryLabel,
    string SecondaryLabel,
    int BadgeCount,
    string TooltipText,
    int OrderIndex);

internal sealed record FlowRibbonVisual(
    CallHierarchyEdge Edge,
    FlowPoint Start,
    FlowPoint Control1,
    FlowPoint Control2,
    FlowPoint End,
    double Thickness,
    double HitWidth,
    IReadOnlyList<FlowPoint> CenterPolyline,
    string TooltipText);

internal sealed record FlowSelfLoopVisual(
    FlowPoint Start,
    FlowPoint Control1,
    FlowPoint Control2,
    FlowPoint End,
    int CallCount,
    string TooltipText);

internal sealed record CallFlowLayoutResult(
    double CanvasWidth,
    double RequiredHeight,
    FlowNodeVisual OriginNode,
    IReadOnlyList<FlowNodeVisual> IncomingNodes,
    IReadOnlyList<FlowNodeVisual> OutgoingNodes,
    IReadOnlyList<FlowRibbonVisual> Ribbons,
    FlowSelfLoopVisual? SelfLoop);

internal readonly record struct CallFlowHitTarget(
    FlowNodeVisual? Node,
    FlowRibbonVisual? Ribbon)
{
    public bool HasHit => Node is not null || Ribbon is not null;
}

internal static class CallFlowLayoutEngine
{
    internal const double MinCanvasWidth = 540.0;
    internal const double PaddingX = 24.0;
    internal const double PaddingY = 20.0;
    internal const double NodeHeight = 44.0;
    internal const double OriginNodeHeight = 56.0;
    internal const double OverflowNodeHeight = 32.0;
    internal const double NodeGapY = 10.0;
    internal const double MinRibbonThickness = 2.0;
    internal const double MaxRibbonThickness = 14.0;
    internal const double SelfLoopTopClearance = 30.0;

    internal static CallFlowLayoutResult Compute(CallGraphSnapshot snapshot, double viewportWidth)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var canvasWidth = Math.Max(MinCanvasWidth, double.IsFinite(viewportWidth) ? viewportWidth : MinCanvasWidth);
        var usableWidth = canvasWidth - PaddingX * 2.0;
        var columnWidth = Math.Clamp(usableWidth * 0.27, 130.0, 260.0);
        var originWidth = Math.Clamp(usableWidth * 0.28, 150.0, 280.0);

        var leftX = PaddingX;
        var centerX = (canvasWidth - originWidth) * 0.5;
        var rightX = canvasWidth - PaddingX - columnWidth;

        var incomingNeedsOverflow = snapshot.Incoming.OverflowCount > 0
            || snapshot.Incoming.Completion == CallHierarchyCompletionKind.ResponseTruncated;
        var outgoingNeedsOverflow = snapshot.Outgoing.OverflowCount > 0
            || snapshot.Outgoing.Completion == CallHierarchyCompletionKind.ResponseTruncated;

        var incomingStackHeight = ComputeColumnHeight(snapshot.Incoming.VisibleNodes.Count, incomingNeedsOverflow);
        var outgoingStackHeight = ComputeColumnHeight(snapshot.Outgoing.VisibleNodes.Count, outgoingNeedsOverflow);
        var originStackHeight = OriginNodeHeight + (snapshot.HasSelfRecursion ? SelfLoopTopClearance : 0.0);

        var contentHeight = Math.Max(originStackHeight, Math.Max(incomingStackHeight, outgoingStackHeight));
        var requiredHeight = Math.Max(140.0, contentHeight + PaddingY * 2.0);

        var originTop = (requiredHeight - OriginNodeHeight) * 0.5;
        if (snapshot.HasSelfRecursion && originTop < PaddingY + SelfLoopTopClearance)
            originTop = PaddingY + SelfLoopTopClearance;

        var originRect = new FlowRect(centerX, originTop, originWidth, OriginNodeHeight);
        var originVisual = new FlowNodeVisual(
            snapshot.Origin,
            Side: null,
            IsOrigin: true,
            IsOverflowSummary: false,
            originRect,
            snapshot.Origin.DisplayLabel,
            FormatSecondaryLabel(snapshot.Origin),
            BadgeCount: snapshot.SelfRecursionCount,
            TooltipText: BuildNodeTooltip(snapshot.Origin, isOrigin: true, callCount: 0),
            OrderIndex: 0);

        var edgeByIncomingSource = snapshot.Incoming.VisibleEdges
            .ToDictionary(e => e.SourceId, e => e);
        var edgeByOutgoingTarget = snapshot.Outgoing.VisibleEdges
            .ToDictionary(e => e.TargetId, e => e);

        var incomingNodes = BuildColumnNodes(
            snapshot.Incoming,
            CallHierarchyDirection.Incoming,
            leftX,
            columnWidth,
            requiredHeight,
            incomingStackHeight,
            incomingNeedsOverflow,
            node => edgeByIncomingSource.TryGetValue(node.Id, out var edge) ? edge.CallCount : 1);

        var outgoingNodes = BuildColumnNodes(
            snapshot.Outgoing,
            CallHierarchyDirection.Outgoing,
            rightX,
            columnWidth,
            requiredHeight,
            outgoingStackHeight,
            outgoingNeedsOverflow,
            node => edgeByOutgoingTarget.TryGetValue(node.Id, out var edge) ? edge.CallCount : 1);

        var ribbons = new List<FlowRibbonVisual>(
            snapshot.Incoming.VisibleEdges.Count + snapshot.Outgoing.VisibleEdges.Count);

        BuildRibbonsForSide(
            incomingNodes,
            edgeByIncomingSource,
            originRect,
            CallHierarchyDirection.Incoming,
            ribbons);

        BuildRibbonsForSide(
            outgoingNodes,
            edgeByOutgoingTarget,
            originRect,
            CallHierarchyDirection.Outgoing,
            ribbons);

        FlowSelfLoopVisual? selfLoop = null;
        if (snapshot.HasSelfRecursion)
        {
            var start = new FlowPoint(originRect.CenterX - 18.0, originRect.Y);
            var end = new FlowPoint(originRect.CenterX + 18.0, originRect.Y);
            var c1 = new FlowPoint(originRect.CenterX - 30.0, originRect.Y - 28.0);
            var c2 = new FlowPoint(originRect.CenterX + 30.0, originRect.Y - 28.0);
            selfLoop = new FlowSelfLoopVisual(
                start, c1, c2, end, snapshot.SelfRecursionCount,
                $"再帰呼び出し: {snapshot.Origin.DisplayLabel} ({snapshot.SelfRecursionCount} 回)");
        }

        return new CallFlowLayoutResult(
            canvasWidth,
            requiredHeight,
            originVisual,
            incomingNodes,
            outgoingNodes,
            ribbons,
            selfLoop);
    }

    internal static double ComputeRibbonThickness(int callCount)
    {
        var safeCount = Math.Max(1, callCount);
        return Math.Clamp(MinRibbonThickness + 3.2 * Math.Log2(safeCount), MinRibbonThickness, MaxRibbonThickness);
    }

    internal static CallFlowHitTarget HitTest(CallFlowLayoutResult? layout, double x, double y)
    {
        if (layout is null)
            return default;

        if (layout.OriginNode.Bounds.Contains(x, y))
            return new CallFlowHitTarget(layout.OriginNode, null);

        foreach (var node in layout.IncomingNodes)
        {
            if (node.Bounds.Contains(x, y))
                return new CallFlowHitTarget(node, null);
        }

        foreach (var node in layout.OutgoingNodes)
        {
            if (node.Bounds.Contains(x, y))
                return new CallFlowHitTarget(node, null);
        }

        FlowRibbonVisual? bestRibbon = null;
        var bestDistance = double.MaxValue;
        foreach (var ribbon in layout.Ribbons)
        {
            var halfWidth = ribbon.HitWidth * 0.5;
            var dist = DistanceToPolyline(x, y, ribbon.CenterPolyline);
            if (dist <= halfWidth && dist < bestDistance)
            {
                bestDistance = dist;
                bestRibbon = ribbon;
            }
        }

        return bestRibbon is not null ? new CallFlowHitTarget(null, bestRibbon) : default;
    }

    private static double ComputeColumnHeight(int nodeCount, bool hasOverflowCard)
    {
        if (nodeCount == 0 && !hasOverflowCard)
            return 0.0;

        var total = nodeCount * NodeHeight + Math.Max(0, nodeCount - 1) * NodeGapY;
        if (hasOverflowCard)
            total += (nodeCount > 0 ? NodeGapY : 0.0) + OverflowNodeHeight;
        return total;
    }

    private static List<FlowNodeVisual> BuildColumnNodes(
        CallHierarchySideResult side,
        CallHierarchyDirection direction,
        double x,
        double width,
        double canvasHeight,
        double stackHeight,
        bool hasOverflowCard,
        Func<CallHierarchyNode, int> getCallCount)
    {
        var result = new List<FlowNodeVisual>(side.VisibleNodes.Count + (hasOverflowCard ? 1 : 0));
        var y = Math.Max(PaddingY, (canvasHeight - stackHeight) * 0.5);

        for (var i = 0; i < side.VisibleNodes.Count; i++)
        {
            var node = side.VisibleNodes[i];
            var callCount = getCallCount(node);
            var rect = new FlowRect(x, y, width, NodeHeight);
            result.Add(new FlowNodeVisual(
                node,
                direction,
                IsOrigin: false,
                IsOverflowSummary: false,
                rect,
                node.DisplayLabel,
                FormatSecondaryLabel(node),
                BadgeCount: callCount,
                TooltipText: BuildNodeTooltip(node, isOrigin: false, callCount),
                OrderIndex: i));
            y += NodeHeight + NodeGapY;
        }

        if (hasOverflowCard)
        {
            var label = side.Completion == CallHierarchyCompletionKind.ResponseTruncated
                ? $"上限到達（{side.VisibleNodes.Count} 件表示 / 一部省略）"
                : $"他 {side.OverflowCount} 件（計 {side.TotalMatchedCount} 件）";
            var tooltip = side.TruncationNotice
                ?? $"表示上限（片側 {CallHierarchyLimits.MaxDisplayNodesPerSide} 件）により残り {side.OverflowCount} 件を省略しています。";
            var rect = new FlowRect(x, y, width, OverflowNodeHeight);
            result.Add(new FlowNodeVisual(
                Node: null,
                direction,
                IsOrigin: false,
                IsOverflowSummary: true,
                rect,
                label,
                SecondaryLabel: "",
                BadgeCount: side.OverflowCount,
                TooltipText: tooltip,
                OrderIndex: side.VisibleNodes.Count));
        }

        return result;
    }

    private static void BuildRibbonsForSide(
        List<FlowNodeVisual> nodes,
        Dictionary<CallHierarchySymbolId, CallHierarchyEdge> edgeMap,
        FlowRect originRect,
        CallHierarchyDirection direction,
        List<FlowRibbonVisual> destination)
    {
        var realNodes = nodes.Where(n => !n.IsOverflowSummary && n.Node is not null).ToList();
        if (realNodes.Count == 0)
            return;

        var portInset = 6.0;
        var usablePortHeight = Math.Max(1.0, originRect.Height - portInset * 2.0);
        var step = realNodes.Count == 1 ? 0.0 : usablePortHeight / (realNodes.Count - 1);

        for (var i = 0; i < realNodes.Count; i++)
        {
            var nodeVisual = realNodes[i];
            var node = nodeVisual.Node!;
            if (!edgeMap.TryGetValue(node.Id, out var edge))
                continue;

            var originPortY = realNodes.Count == 1
                ? originRect.CenterY
                : originRect.Y + portInset + i * step;

            FlowPoint start;
            FlowPoint end;
            if (direction == CallHierarchyDirection.Incoming)
            {
                start = new FlowPoint(nodeVisual.Bounds.Right, nodeVisual.Bounds.CenterY);
                end = new FlowPoint(originRect.X, originPortY);
            }
            else
            {
                start = new FlowPoint(originRect.Right, originPortY);
                end = new FlowPoint(nodeVisual.Bounds.X, nodeVisual.Bounds.CenterY);
            }

            var dx = Math.Max(24.0, Math.Abs(end.X - start.X));
            var c1 = new FlowPoint(start.X + dx * 0.48, start.Y);
            var c2 = new FlowPoint(end.X - dx * 0.48, end.Y);

            var thickness = ComputeRibbonThickness(edge.CallCount);
            var hitWidth = Math.Max(thickness, CallHierarchyLimits.MinRibbonHitWidthDip);
            var polyline = SampleCubicBezier(start, c1, c2, end, CallHierarchyLimits.BezierHitSegments);

            var tooltip = direction == CallHierarchyDirection.Incoming
                ? $"{node.DisplayLabel} → 起点（{edge.CallCount} 箇所の呼び出し）"
                : $"起点 → {node.DisplayLabel}（{edge.CallCount} 箇所の呼び出し）";

            destination.Add(new FlowRibbonVisual(
                edge, start, c1, c2, end, thickness, hitWidth, polyline, tooltip));
        }
    }

    internal static FlowPoint[] SampleCubicBezier(
        FlowPoint p0, FlowPoint p1, FlowPoint p2, FlowPoint p3, int segments)
    {
        var count = Math.Max(1, segments);
        var points = new FlowPoint[count + 1];
        for (var i = 0; i <= count; i++)
        {
            var t = (double)i / count;
            var u = 1.0 - t;
            var uu = u * u;
            var tt = t * t;
            var uuu = uu * u;
            var ttt = tt * t;

            var x = uuu * p0.X + 3.0 * uu * t * p1.X + 3.0 * u * tt * p2.X + ttt * p3.X;
            var y = uuu * p0.Y + 3.0 * uu * t * p1.Y + 3.0 * u * tt * p2.Y + ttt * p3.Y;
            points[i] = new FlowPoint(x, y);
        }
        return points;
    }

    internal static double DistanceToPolyline(double px, double py, IReadOnlyList<FlowPoint> polyline)
    {
        if (polyline.Count == 0) return double.MaxValue;
        if (polyline.Count == 1) return double.Hypot(px - polyline[0].X, py - polyline[0].Y);

        var minDist = double.MaxValue;
        for (var i = 0; i < polyline.Count - 1; i++)
        {
            var d = DistanceToSegment(px, py, polyline[i], polyline[i + 1]);
            if (d < minDist)
                minDist = d;
        }
        return minDist;
    }

    private static double DistanceToSegment(double px, double py, FlowPoint a, FlowPoint b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-9)
            return double.Hypot(px - a.X, py - a.Y);

        var t = Math.Clamp(((px - a.X) * vx + (py - a.Y) * vy) / lenSq, 0.0, 1.0);
        var projX = a.X + t * vx;
        var projY = a.Y + t * vy;
        return double.Hypot(px - projX, py - projY);
    }

    private static string FormatSecondaryLabel(CallHierarchyNode node)
    {
        var line = node.SelectionRange.Start.Line + 1;
        var file = Path.GetFileName(node.RelativePath);
        if (string.IsNullOrEmpty(file))
            file = node.RelativePath;
        return node.IsWithinWorkspace ? $"{file}:{line}" : $"{file}:{line} (外部)";
    }

    private static string BuildNodeTooltip(CallHierarchyNode node, bool isOrigin, int callCount)
    {
        var line = node.SelectionRange.Start.Line + 1;
        var scope = node.IsWithinWorkspace ? node.RelativePath : $"{node.CanonicalPath}（ワークスペース外）";
        if (isOrigin)
            return $"{node.FullLabel}\n{scope}:{line}";
        return $"{node.FullLabel}\n{scope}:{line}\n呼び出し回数: {callCount}（クリック: 定義へ移動 / ダブルクリック: 起点切替）";
    }
}
