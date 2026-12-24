using Avalonia;
using CodeView.Operations;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class TabDragMathTests
{
    // SV-13: ユークリッド距離しきい値（直前・軸／斜め一致・超過・非有限値）
    [Test]
    public void SV13_HasExceededDragThresholdUsesEuclideanSixDipInclusive()
    {
        var origin = new Point(100, 50);

        Assert.Multiple(() =>
        {
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, origin), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(105.99, 50)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(94.01, 50)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(100, 55.99)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(100, 44.01)), Is.False);
            // 斜め方向: sqrt(3.59^2 + 4.79^2) < 6.0
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(103.59, 54.79)), Is.False);

            // 一致境界（軸・斜め）: 6.0 DIP
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(106.0, 50)), Is.True);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(94.0, 50)), Is.True);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(100, 56.0)), Is.True);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(100, 44.0)), Is.True);
            // 斜め方向の一致境界: 3.6^2 + 4.8^2 = 12.96 + 23.04 = 36.0（原点基準で IEEE 754 加算丸めを避ける）
            Assert.That(TabDragMath.HasExceededDragThreshold(default, new Point(3.6, 4.8)), Is.True);
            Assert.That(TabDragMath.HasExceededDragThreshold(default, new Point(-3.6, -4.8)), Is.True);

            // 超過
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(106.01, 50)), Is.True);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(100, 56.01)), Is.True);

            // 異常系: 非有限値
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(double.NaN, 50)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(origin, new Point(double.PositiveInfinity, 50)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(new Point(double.NegativeInfinity, 0), new Point(10, 0)), Is.False);
            Assert.That(TabDragMath.HasExceededDragThreshold(new Point(double.NaN, 0), new Point(10, 0)), Is.False);
        });
    }

    // SV-13: 半開区間 [X, Right) × [Y, Bottom) ヒットテストとドロップ先解決
    [Test]
    public void SV13_ResolveDropTargetPaneRespectsHalfOpenBoundsAndSplitterGap()
    {
        var left = new Rect(0, 0, 400, 600);
        // スプリッタ領域は幅 6 DIP: [400, 406)
        var right = new Rect(406, 0, 400, 600);

        Assert.Multiple(() =>
        {
            // Left -> Right
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(406, 0), left, right, isSplit: true),
                Is.EqualTo(EditorPaneId.Right));
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(805.99, 599.99), left, right, isSplit: true),
                Is.EqualTo(EditorPaneId.Right));
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(806, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(500, 600), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(405.99, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(400, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(200, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(-1, 100), left, right, isSplit: true),
                Is.Null);

            // Right -> Left
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Right, new Point(0, 0), left, right, isSplit: true),
                Is.EqualTo(EditorPaneId.Left));
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Right, new Point(399.99, 599.99), left, right, isSplit: true),
                Is.EqualTo(EditorPaneId.Left));
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Right, new Point(400, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Right, new Point(406, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Right, new Point(0, -0.01), left, right, isSplit: true),
                Is.Null);

            // 異常系・境界値: 1 ペイン時・非有限値・空／負幅／非有限矩形
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(500, 100), left, right, isSplit: false),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(double.NaN, 100), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ResolveDropTargetPane(EditorPaneId.Left, new Point(500, double.PositiveInfinity), left, right, isSplit: true),
                Is.Null);
            Assert.That(TabDragMath.ContainsPointHalfOpen(new Rect(0, 0, 0, 100), new Point(0, 0)), Is.False);
            Assert.That(TabDragMath.ContainsPointHalfOpen(new Rect(0, 0, -10, 100), new Point(-5, 10)), Is.False);
            Assert.That(TabDragMath.ContainsPointHalfOpen(new Rect(double.NaN, 0, 100, 100), new Point(10, 10)), Is.False);
            Assert.That(TabDragMath.ContainsPointHalfOpen(new Rect(0, 0, double.PositiveInfinity, 100), new Point(10, 10)), Is.False);
        });
    }

    // SV-13: タブチップ位置クランプ（通常・端・狭幅・非有限値）
    [Test]
    public void SV13_ClampChipPositionStaysWithinWorkspaceBounds()
    {
        var chip = new Size(120, 28);
        var workspace = new Size(800, 600);

        Assert.Multiple(() =>
        {
            Assert.That(TabDragMath.ClampChipPosition(new Point(100, 80), chip, workspace),
                Is.EqualTo(new Point(100 + TabDragMath.ChipOffsetX, 80 + TabDragMath.ChipOffsetY)));
            Assert.That(TabDragMath.ClampChipPosition(new Point(790, 590), chip, workspace),
                Is.EqualTo(new Point(680, 572)));
            Assert.That(TabDragMath.ClampChipPosition(new Point(-50, -30), chip, workspace),
                Is.EqualTo(new Point(0, 0)));
            Assert.That(TabDragMath.ClampChipPosition(new Point(50, 50), chip, new Size(80, 20)),
                Is.EqualTo(new Point(0, 0)));
            Assert.That(TabDragMath.ClampChipPosition(new Point(double.NaN, 50), chip, workspace),
                Is.EqualTo(default(Point)));
            Assert.That(TabDragMath.ClampChipPosition(new Point(100, 80), new Size(double.NaN, -5), workspace),
                Is.EqualTo(new Point(112, 92)));
        });
    }
}
