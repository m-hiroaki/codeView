using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace CodeView.Presentation;

internal sealed class TrailTimelineGlyph : Control
{
    internal const int Gap = 10;
    internal const int LeftPadding = 8;
    internal const int RightPadding = 12;

    public static readonly StyledProperty<int> DepthProperty = AvaloniaProperty.Register<TrailTimelineGlyph, int>(nameof(Depth));
    public static readonly StyledProperty<IReadOnlyList<int>> ContinuingBranchesProperty =
        AvaloniaProperty.Register<TrailTimelineGlyph, IReadOnlyList<int>>(nameof(ContinuingBranches), Array.Empty<int>());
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
    public IReadOnlyList<int> ContinuingBranches { get => GetValue(ContinuingBranchesProperty); set => SetValue(ContinuingBranchesProperty, value); }
    public bool IsCurrent { get => GetValue(IsCurrentProperty); set => SetValue(IsCurrentProperty, value); }
    public bool HasChildren { get => GetValue(HasChildrenProperty); set => SetValue(HasChildrenProperty, value); }
    public bool HasNextSibling { get => GetValue(HasNextSiblingProperty); set => SetValue(HasNextSiblingProperty, value); }

    internal static double ComputeWidth(int depth) => LeftPadding + Math.Max(0, depth) * Gap + RightPadding;

    internal static (double DotX, double? ParentX) ComputeGeometry(int depth)
    {
        var clamped = Math.Max(0, depth);
        var dotX = (double)(LeftPadding + clamped * Gap);
        return (dotX, clamped > 0 ? dotX - Gap : null);
    }

    public override void Render(DrawingContext context)
    {
        var depth = Math.Max(0, Depth);
        var (dotX, parentX) = ComputeGeometry(depth);
        var dot = new Point(dotX, 12);
        if (ContinuingBranches is { Count: > 0 } branches)
        {
            for (var i = 0; i < branches.Count; i++)
            {
                var branch = branches[i];
                if (branch >= 0 && branch < depth)
                    context.DrawLine(Line, new Point(LeftPadding + branch * Gap, 0), new Point(LeftPadding + branch * Gap, Bounds.Height));
            }
        }
        if (parentX is { } parent)
        {
            context.DrawLine(Line, new Point(parent, 0), new Point(parent, HasNextSibling ? Bounds.Height : dot.Y));
            context.DrawLine(Line, new Point(parent, dot.Y), new Point(dot.X - 4, dot.Y));
        }
        if (HasChildren) context.DrawLine(Line, new Point(dot.X, dot.Y + 4), new Point(dot.X, Bounds.Height));
        if (IsCurrent) context.DrawEllipse(AccentHalo, null, dot, 7, 7);
        context.DrawEllipse(IsCurrent ? Accent : null, IsCurrent ? null : Outline, dot, 4, 4);
    }
}
