using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Presentation;

internal readonly record struct CallFlowTooltipPlacement(
    Rect AnchorRectangle,
    PopupAnchor Anchor,
    PopupGravity Gravity,
    Point Offset,
    PopupPositionerConstraintAdjustment ConstraintAdjustment);

internal sealed class CallFlowCanvasControl : Control
{
    public static readonly StyledProperty<CallGraphSnapshot?> SnapshotProperty =
        AvaloniaProperty.Register<CallFlowCanvasControl, CallGraphSnapshot?>(nameof(Snapshot));

    private CallFlowLayoutResult? _layout;
    private double _lastLayoutWidth = -1;
    private List<StreamGeometry>? _ribbonGeometries;
    private StreamGeometry? _selfLoopGeometry;
    private const int DoubleClickDeferralMilliseconds = 260;
    private const double TooltipAnchorGap = 6.0;
    private const double RibbonTooltipBoxHalfSize = 10.0;
    private static Cursor? s_handCursor;
    private Dictionary<FlowNodeVisual, (FormattedText Primary, FormattedText? Secondary)>? _textCache;
    private CallFlowHitTarget _hovered;
    private Point _lastPointerPosition;
    private DispatcherTimer? _pendingClickTimer;
    private CallHierarchyNode? _pendingClickNode;

    public event Action<CallHierarchyNode>? NodeClicked;
    public event Action<CallHierarchyNode>? NodeDoubleClicked;
    public event Action<CallHierarchyEdge>? RibbonClicked;
    public event Action<string?>? HoverTooltipChanged;

    public CallGraphSnapshot? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    static CallFlowCanvasControl()
    {
        AffectsMeasure<CallFlowCanvasControl>(SnapshotProperty);
        AffectsRender<CallFlowCanvasControl>(SnapshotProperty);
    }

    public CallFlowCanvasControl()
    {
        ClipToBounds = true;
        Focusable = true;
        ToolTip.SetPlacement(this, PlacementMode.Custom);
        ToolTip.SetCustomPopupPlacementCallback(this, PlaceHoverTooltip);
        ToolTip.SetShouldUseOverlayLayer(this, true);
        ToolTip.AddToolTipOpeningHandler(this, OnToolTipOpening);
        Styles.Add(new Style(x => x.OfType<ToolTip>())
        {
            Setters = { new Setter(IsHitTestVisibleProperty, false) }
        });
        ActualThemeVariantChanged += (_, _) =>
        {
            _textCache = null;
            InvalidateVisual();
        };
    }

    private static Cursor GetHandCursor() =>
        s_handCursor ??= new Cursor(StandardCursorType.Hand);

    internal static bool ShouldUseHandCursor(CallFlowHitTarget hit) =>
        hit.Node is { IsOverflowSummary: false } || hit.Ribbon is not null;

    internal static Rect ComputeTooltipAnchorRect(CallFlowHitTarget hovered, Point pointerPosition)
    {
        if (hovered.Node is { } node)
        {
            return new Rect(
                node.Bounds.X,
                node.Bounds.Y - TooltipAnchorGap,
                node.Bounds.Width,
                node.Bounds.Height + TooltipAnchorGap * 2.0);
        }

        if (hovered.Ribbon is not null)
        {
            return new Rect(
                pointerPosition.X - RibbonTooltipBoxHalfSize,
                pointerPosition.Y - RibbonTooltipBoxHalfSize - TooltipAnchorGap,
                RibbonTooltipBoxHalfSize * 2.0,
                (RibbonTooltipBoxHalfSize + TooltipAnchorGap) * 2.0);
        }

        return new Rect(pointerPosition.X, pointerPosition.Y - TooltipAnchorGap, 1.0, TooltipAnchorGap * 2.0);
    }

    internal static CallFlowTooltipPlacement ComputeTooltipPlacement(
        Rect localAnchorRect,
        Point canvasOriginInTopLevel) =>
        new(
            new Rect(
                canvasOriginInTopLevel.X + localAnchorRect.X,
                canvasOriginInTopLevel.Y + localAnchorRect.Y,
                localAnchorRect.Width,
                localAnchorRect.Height),
            PopupAnchor.TopLeft,
            PopupGravity.TopRight,
            default,
            // SlideY を含めないことで、下端付近でカードやポインタ上にツールチップが被り
            // PointerExited <-> PointerMoved のカーソルちらつきが再発するのを防ぐ。
            PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideX);

    private void PlaceHoverTooltip(CustomPopupPlacement parameters)
    {
        var localAnchor = ComputeTooltipAnchorRect(_hovered, _lastPointerPosition);
        var topLevel = TopLevel.GetTopLevel(this);
        var topLeft = topLevel is not null ? this.TranslatePoint(localAnchor.TopLeft, topLevel) : null;
        var placement = topLeft.HasValue
            ? ComputeTooltipPlacement(new Rect(0, 0, localAnchor.Width, localAnchor.Height), topLeft.Value)
            : ComputeTooltipPlacement(localAnchor, parameters.AnchorRectangle.TopLeft);

        parameters.AnchorRectangle = placement.AnchorRectangle;
        parameters.Anchor = placement.Anchor;
        parameters.Gravity = placement.Gravity;
        parameters.Offset = placement.Offset;
        parameters.ConstraintAdjustment = placement.ConstraintAdjustment;
    }

    private void OnToolTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (!_hovered.HasHit)
            e.Cancel = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SnapshotProperty)
        {
            ReleaseRenderCaches();
            InvalidateMeasure();
            InvalidateVisual();
        }
        else if (change.Property == IsVisibleProperty && !IsVisible)
        {
            ReleaseRenderCaches();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseRenderCaches();
    }

    internal void ReleaseRenderCaches()
    {
        CancelPendingNodeClick();
        _layout = null;
        _lastLayoutWidth = -1;
        _ribbonGeometries = null;
        _selfLoopGeometry = null;
        _textCache = null;
        ClearHoverState(invalidateVisual: false);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var snap = Snapshot;
        if (snap is null)
            return new Size(0, 0);

        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? Math.Max(CallFlowLayoutEngine.MinCanvasWidth, availableSize.Width)
            : CallFlowLayoutEngine.MinCanvasWidth;
        EnsureLayout(snap, width);
        return new Size(_layout!.CanvasWidth, _layout.RequiredHeight);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_layout is null) return;
        var pos = e.GetPosition(this);
        _lastPointerPosition = pos;
        var hit = CallFlowLayoutEngine.HitTest(_layout, pos.X, pos.Y);
        if (hit == _hovered)
            return;

        _hovered = hit;
        UpdateCursor(ShouldUseHandCursor(hit) ? GetHandCursor() : Cursor.Default);

        var tip = hit.Node?.TooltipText ?? hit.Ribbon?.TooltipText;
        if (ToolTip.GetIsOpen(this))
        {
            ToolTip.SetIsOpen(this, false);
            ToolTip.SetTip(this, tip);
            if (tip is not null)
                ToolTip.SetIsOpen(this, true);
        }
        else
        {
            ToolTip.SetTip(this, tip);
        }

        HoverTooltipChanged?.Invoke(tip);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ClearHoverState(invalidateVisual: true);
    }

    private void UpdateCursor(Cursor desired)
    {
        if (!ReferenceEquals(Cursor, desired))
            Cursor = desired;
    }

    private void ClearHoverState(bool invalidateVisual)
    {
        var hadHover = _hovered.HasHit;
        _hovered = default;
        UpdateCursor(Cursor.Default);
        if (ToolTip.GetIsOpen(this))
            ToolTip.SetIsOpen(this, false);
        if (ToolTip.GetTip(this) is not null)
            ToolTip.SetTip(this, null);

        if (hadHover)
        {
            HoverTooltipChanged?.Invoke(null);
            if (invalidateVisual)
                InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_layout is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var pos = e.GetPosition(this);
        var hit = CallFlowLayoutEngine.HitTest(_layout, pos.X, pos.Y);
        if (hit.Node is { Node: { } node, IsOverflowSummary: false })
        {
            if (hit.Node.IsOrigin)
            {
                if (e.ClickCount == 1)
                {
                    CancelPendingNodeClick();
                    NodeClicked?.Invoke(node);
                }
            }
            else if (e.ClickCount >= 2)
            {
                CancelPendingNodeClick();
                NodeDoubleClicked?.Invoke(node);
            }
            else if (e.ClickCount == 1)
            {
                SchedulePendingNodeClick(node);
            }
            e.Handled = true;
        }
        else if (hit.Ribbon is { Edge: { } edge } && e.ClickCount == 1)
        {
            CancelPendingNodeClick();
            RibbonClicked?.Invoke(edge);
            e.Handled = true;
        }
    }

    private void SchedulePendingNodeClick(CallHierarchyNode node)
    {
        CancelPendingNodeClick();
        _pendingClickNode = node;
        _pendingClickTimer ??= CreatePendingClickTimer();
        _pendingClickTimer.Start();
    }

    private DispatcherTimer CreatePendingClickTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DoubleClickDeferralMilliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var pending = _pendingClickNode;
            _pendingClickNode = null;
            if (pending is not null)
                NodeClicked?.Invoke(pending);
        };
        return timer;
    }

    private void CancelPendingNodeClick()
    {
        _pendingClickTimer?.Stop();
        _pendingClickNode = null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var snap = Snapshot;
        if (snap is null || Bounds.Width <= 0)
            return;

        // 透明な背景矩形を描画して、角丸余白やリボン当たり判定領域でのヒットテスト抜けを防ぐ。
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        var width = Math.Max(CallFlowLayoutEngine.MinCanvasWidth, Bounds.Width);
        EnsureLayout(snap, width);
        EnsureTextCache();

        var layout = _layout!;
        var incomingBrush = ResolveBrush("CallFlowIncomingRibbonBrush", "#5C8AE6");
        var outgoingBrush = ResolveBrush("CallFlowOutgoingRibbonBrush", "#48A878");
        var hoverAccent = ResolveBrush("ReadingAccent", "#91AAFF");
        var originBg = ResolveBrush("CallFlowOriginBackground", "#222C42");
        var originBorder = ResolveBrush("CallFlowOriginBorder", "#7EA4FF");
        var nodeBg = ResolveBrush("CallFlowNodeBackground", "#1A2029");
        var nodeHoverBg = ResolveBrush("CallFlowNodeHoverBackground", "#252E3C");
        var nodeBorder = ResolveBrush("CallFlowNodeBorder", "#323B49");
        var overflowBg = ResolveBrush("BadgeBackground", "#1F2530");
        var badgeBg = ResolveBrush("CallFlowBadgeBackground", "#2A3342");
        var fg = ResolveBrush("ReadingForeground", "#E5E8EE");
        var mutedFg = ResolveBrush("MutedForeground", "#AAB4C2");

        // 1. Ribbons (back layer)
        if (_ribbonGeometries is not null)
        {
            for (var i = 0; i < layout.Ribbons.Count; i++)
            {
                var ribbon = layout.Ribbons[i];
                var isHovered = ReferenceEquals(_hovered.Ribbon, ribbon)
                    || (_hovered.Node?.Node is { } hn && (hn.Id == ribbon.Edge.SourceId || hn.Id == ribbon.Edge.TargetId));
                var baseBrush = ribbon.Edge.Direction == CallHierarchyDirection.Incoming ? incomingBrush : outgoingBrush;
                var opacity = isHovered ? 0.92 : (_hovered.HasHit ? 0.28 : 0.55);
                var pen = new Pen(isHovered ? hoverAccent : baseBrush, ribbon.Thickness, lineCap: PenLineCap.Round);
                using (context.PushOpacity(opacity))
                {
                    context.DrawGeometry(null, pen, _ribbonGeometries[i]);
                }
            }
        }

        // 2. Self-recursion loop
        if (layout.SelfLoop is not null && _selfLoopGeometry is not null)
        {
            var pen = new Pen(hoverAccent, 2.2, lineCap: PenLineCap.Round);
            context.DrawGeometry(null, pen, _selfLoopGeometry);
        }

        // 3. Nodes (front layer)
        DrawNode(context, layout.OriginNode, originBg, nodeHoverBg, originBorder, hoverAccent, badgeBg, fg, mutedFg);
        foreach (var node in layout.IncomingNodes)
            DrawNode(context, node, node.IsOverflowSummary ? overflowBg : nodeBg, nodeHoverBg, nodeBorder, hoverAccent, badgeBg, fg, mutedFg);
        foreach (var node in layout.OutgoingNodes)
            DrawNode(context, node, node.IsOverflowSummary ? overflowBg : nodeBg, nodeHoverBg, nodeBorder, hoverAccent, badgeBg, fg, mutedFg);
    }

    private void DrawNode(
        DrawingContext context,
        FlowNodeVisual visual,
        IBrush normalBg,
        IBrush hoverBg,
        IBrush normalBorder,
        IBrush hoverBorder,
        IBrush badgeBg,
        IBrush fg,
        IBrush mutedFg)
    {
        var isHovered = ReferenceEquals(_hovered.Node, visual) && !visual.IsOverflowSummary;
        var rect = new Rect(visual.Bounds.X, visual.Bounds.Y, visual.Bounds.Width, visual.Bounds.Height);
        var radius = visual.IsOrigin ? 8.0 : 6.0;
        var bg = isHovered ? hoverBg : normalBg;
        var border = new Pen(isHovered ? hoverBorder : normalBorder, visual.IsOrigin ? 1.8 : 1.0);

        context.DrawRectangle(bg, border, new RoundedRect(rect, radius));

        if (_textCache is not null && _textCache.TryGetValue(visual, out var texts))
        {
            var padX = 10.0;
            var primaryY = texts.Secondary is null
                ? rect.Y + (rect.Height - texts.Primary.Height) * 0.5
                : rect.Y + 6.0;
            context.DrawText(texts.Primary, new Point(rect.X + padX, primaryY));

            if (texts.Secondary is not null)
                context.DrawText(texts.Secondary, new Point(rect.X + padX, primaryY + texts.Primary.Height + 1.0));
        }

        if (!visual.IsOverflowSummary && visual.BadgeCount > 1)
        {
            var badgeText = new FormattedText(
                $"×{visual.BadgeCount}",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                10,
                fg);
            var bw = badgeText.Width + 10;
            var bh = 16.0;
            var bx = rect.Right - bw - 6;
            var by = rect.Y + 6;
            context.DrawRectangle(badgeBg, null, new RoundedRect(new Rect(bx, by, bw, bh), 8));
            context.DrawText(badgeText, new Point(bx + 5, by + (bh - badgeText.Height) * 0.5));
        }
    }

    private void EnsureLayout(CallGraphSnapshot snapshot, double width)
    {
        if (_layout is not null && Math.Abs(_lastLayoutWidth - width) < 0.5)
            return;

        _layout = CallFlowLayoutEngine.Compute(snapshot, width);
        _lastLayoutWidth = width;
        _textCache = null;

        _ribbonGeometries = new List<StreamGeometry>(_layout.Ribbons.Count);
        foreach (var ribbon in _layout.Ribbons)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(ribbon.Start.X, ribbon.Start.Y), isFilled: false);
                ctx.CubicBezierTo(
                    new Point(ribbon.Control1.X, ribbon.Control1.Y),
                    new Point(ribbon.Control2.X, ribbon.Control2.Y),
                    new Point(ribbon.End.X, ribbon.End.Y));
                ctx.EndFigure(isClosed: false);
            }
            _ribbonGeometries.Add(geo);
        }

        if (_layout.SelfLoop is { } loop)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(loop.Start.X, loop.Start.Y), isFilled: false);
                ctx.CubicBezierTo(
                    new Point(loop.Control1.X, loop.Control1.Y),
                    new Point(loop.Control2.X, loop.Control2.Y),
                    new Point(loop.End.X, loop.End.Y));
                ctx.EndFigure(isClosed: false);
            }
            _selfLoopGeometry = geo;
        }
        else
        {
            _selfLoopGeometry = null;
        }
    }

    private void EnsureTextCache()
    {
        if (_textCache is not null || _layout is null)
            return;

        var fg = ResolveBrush("ReadingForeground", "#E5E8EE");
        var mutedFg = ResolveBrush("MutedForeground", "#AAB4C2");
        _textCache = new Dictionary<FlowNodeVisual, (FormattedText, FormattedText?)>();

        void Add(FlowNodeVisual v)
        {
            var maxTextWidth = Math.Max(40.0, v.Bounds.Width - (v.BadgeCount > 1 ? 46.0 : 20.0));
            var typeface = v.IsOrigin
                ? new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold)
                : Typeface.Default;
            var primary = new FormattedText(
                v.PrimaryLabel,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                v.IsOrigin ? 12.5 : (v.IsOverflowSummary ? 11.0 : 12.0),
                v.IsOverflowSummary ? mutedFg : fg)
            {
                MaxTextWidth = maxTextWidth,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };

            FormattedText? secondary = null;
            if (!string.IsNullOrEmpty(v.SecondaryLabel))
            {
                secondary = new FormattedText(
                    v.SecondaryLabel,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    10.5,
                    mutedFg)
                {
                    MaxTextWidth = Math.Max(40.0, v.Bounds.Width - 20.0),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
            }

            _textCache[v] = (primary, secondary);
        }

        Add(_layout.OriginNode);
        foreach (var n in _layout.IncomingNodes) Add(n);
        foreach (var n in _layout.OutgoingNodes) Add(n);
    }

    private IBrush ResolveBrush(string key, string fallbackHex)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }
}
