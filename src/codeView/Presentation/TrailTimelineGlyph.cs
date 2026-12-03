using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace CodeView.Presentation;

internal sealed class TrailTimelineGlyph : Control
{
    public static readonly StyledProperty<int> DepthProperty = AvaloniaProperty.Register<TrailTimelineGlyph, int>(nameof(Depth));
    public static readonly StyledProperty<bool> IsCurrentProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(IsCurrent));
    public static readonly StyledProperty<bool> HasChildrenProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(HasChildren));
    public static readonly StyledProperty<bool> HasNextSiblingProperty = AvaloniaProperty.Register<TrailTimelineGlyph, bool>(nameof(HasNextSibling));
    private static readonly IBrush Accent = new ImmutableSolidColorBrush(Color.Parse("#91AAFF"));
    private static readonly IPen Line = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#566278")), 1);
    private static readonly IPen Outline = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#AAB4C2")), 1.25);

    static TrailTimelineGlyph() => AffectsRender<TrailTimelineGlyph>(DepthProperty, IsCurrentProperty,
        HasChildrenProperty, HasNextSiblingProperty);

    public int Depth { get => GetValue(DepthProperty); set => SetValue(DepthProperty, value); }
    public bool IsCurrent { get => GetValue(IsCurrentProperty); set => SetValue(IsCurrentProperty, value); }
    public bool HasChildren { get => GetValue(HasChildrenProperty); set => SetValue(HasChildrenProperty, value); }
    public bool HasNextSibling { get => GetValue(HasNextSiblingProperty); set => SetValue(HasNextSiblingProperty, value); }

    public override void Render(DrawingContext context)
    {
        var dot = new Point(8, 12);
        if (Depth > 0)
        {
            context.DrawLine(Line, new Point(2, 0), new Point(2, HasNextSibling ? Bounds.Height : dot.Y));
            context.DrawLine(Line, new Point(2, dot.Y), new Point(4, dot.Y));
        }
        if (HasChildren) context.DrawLine(Line, new Point(dot.X, dot.Y + 4), new Point(dot.X, Bounds.Height));
        context.DrawEllipse(IsCurrent ? Accent : null, IsCurrent ? null : Outline, dot, 4, 4);
    }
}
