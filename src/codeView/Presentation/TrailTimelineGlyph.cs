using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace CodeView.Presentation;

internal sealed class TrailTimelineGlyph : Control
{
    public static readonly StyledProperty<int> DepthProperty = AvaloniaProperty.Register<TrailTimelineGlyph, int>(nameof(Depth));
    public static readonly StyledProperty<int> ContinuingBranchesProperty =
        AvaloniaProperty.Register<TrailTimelineGlyph, int>(nameof(ContinuingBranches));
    public static readonly StyledProperty<bool> IsCurrentProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(IsCurrent));
    public static readonly StyledProperty<bool> HasChildrenProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(HasChildren));
    public static readonly StyledProperty<bool> HasNextSiblingProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(HasNextSibling));
    private static readonly IBrush Accent = new ImmutableSolidColorBrush(Color.Parse("#91AAFF"));
    private static readonly IBrush AccentHalo = new ImmutableSolidColorBrush(Color.Parse("#3391AAFF"));
    private static readonly IPen Line = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#566278")), 1);
    private static readonly IPen Outline = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#AAB4C2")), 1.25);

    static TrailTimelineGlyph() => AffectsRender<TrailTimelineGlyph>(DepthProperty, IsCurrentProperty,
        HasChildrenProperty, HasNextSiblingProperty, ContinuingBranchesProperty);

    public int Depth { get => GetValue(DepthProperty); set => SetValue(DepthProperty, value); }
    public int ContinuingBranches { get => GetValue(ContinuingBranchesProperty); set => SetValue(ContinuingBranchesProperty, value); }
    public bool IsCurrent { get => GetValue(IsCurrentProperty); set => SetValue(IsCurrentProperty, value); }
    public bool HasChildren { get => GetValue(HasChildrenProperty); set => SetValue(HasChildrenProperty, value); }
    public bool HasNextSibling { get => GetValue(HasNextSiblingProperty); set => SetValue(HasNextSiblingProperty, value); }

    public override void Render(DrawingContext context)
    {
        const int Gap = 12;
        var depth = Math.Min(Depth, 8);
        var dot = new Point(8 + depth * Gap, 12);
        for (var branch = 0; branch < depth; branch++)
        {
            if ((ContinuingBranches & (1 << branch)) != 0)
                context.DrawLine(Line, new Point(8 + branch * Gap, 0), new Point(8 + branch * Gap, Bounds.Height));
        }
        if (depth > 0)
        {
            var parent = dot.X - Gap;
            context.DrawLine(Line, new Point(parent, 0), new Point(parent, HasNextSibling ? Bounds.Height : dot.Y));
            context.DrawLine(Line, new Point(parent, dot.Y), new Point(dot.X - 4, dot.Y));
        }
        if (HasChildren) context.DrawLine(Line, new Point(dot.X, dot.Y + 4), new Point(dot.X, Bounds.Height));
        if (IsCurrent) context.DrawEllipse(AccentHalo, null, dot, 7, 7);
        context.DrawEllipse(IsCurrent ? Accent : null, IsCurrent ? null : Outline, dot, 4, 4);
    }
}
