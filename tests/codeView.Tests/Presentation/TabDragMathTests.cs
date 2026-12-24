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

    // SV-16: 仮想化タブバーの 5 段階変換（非表示タブ混在・前方/後方移動・末尾右半分 last+1・No-op）
    [Test]
    public void SV16_ResolveReorderTargetHandlesVirtualizedSlotsAndDeletionOffset()
    {
        var tabBarZone = new Rect(0, 0, 300, 34);
        // 全 6 タブ [0..5] のうち可視スロットは [2, 3, 4]（各幅 100）
        var visibleSlots = new[]
        {
            new VisibleTabSlot(2, 0, 100),
            new VisibleTabSlot(3, 100, 200),
            new VisibleTabSlot(4, 200, 300)
        };

        Assert.Multiple(() =>
        {
            // タブ 2 の左半分 -> insertSlot=2, source=4 の前方移動 -> target=2
            var moveForward = TabDragMath.ResolveReorderTarget(4, 6, visibleSlots, new Point(49.9, 14), tabBarZone);
            Assert.That(moveForward, Is.EqualTo(new TabReorderTarget(2, 2, 0, false)));

            // タブ 4 の右半分 -> last.CollectionIndex + 1 = 5（totalCount=6 ではない）, source=1 -> target=4
            var moveAfterLastVisible = TabDragMath.ResolveReorderTarget(1, 6, visibleSlots, new Point(250, 14), tabBarZone);
            Assert.That(moveAfterLastVisible, Is.EqualTo(new TabReorderTarget(5, 4, 297, false)));

            // source=3 に対し insertSlot=3（タブ 3 左半分）と insertSlot=4（タブ 3 右半分 / タブ 4 左半分）は No-op
            var noOpLeft = TabDragMath.ResolveReorderTarget(3, 6, visibleSlots, new Point(149.9, 14), tabBarZone);
            var noOpRight = TabDragMath.ResolveReorderTarget(3, 6, visibleSlots, new Point(150, 14), tabBarZone);
            var noOpNextLeft = TabDragMath.ResolveReorderTarget(3, 6, visibleSlots, new Point(249.9, 14), tabBarZone);
            Assert.That(noOpLeft?.IsNoOp, Is.True);
            Assert.That(noOpLeft?.TargetIndex, Is.EqualTo(-1));
            Assert.That(noOpRight?.IsNoOp, Is.True);
            Assert.That(noOpNextLeft?.IsNoOp, Is.True);

            // 隣接移動: source=2 -> タブ 3 右半分 (insertSlot=4 -> target=3)
            var adjacent = TabDragMath.ResolveReorderTarget(2, 6, visibleSlots, new Point(160, 14), tabBarZone);
            Assert.That(adjacent, Is.EqualTo(new TabReorderTarget(4, 3, 200, false)));

            // 異常系・境界値: 単独タブ・範囲外・空スロット・領域外
            Assert.That(TabDragMath.ResolveReorderTarget(0, 1, visibleSlots, new Point(10, 14), tabBarZone), Is.Null);
            Assert.That(TabDragMath.ResolveReorderTarget(6, 6, visibleSlots, new Point(10, 14), tabBarZone), Is.Null);
            Assert.That(TabDragMath.ResolveReorderTarget(2, 6, [], new Point(10, 14), tabBarZone), Is.Null);
            Assert.That(TabDragMath.ResolveReorderTarget(2, 6, visibleSlots, new Point(10, 34), tabBarZone), Is.Null);
        });
    }

    // SV-16: 先頭↔末尾入れ替えと部分クリップ（ClipVisibleTabSlot）および挿入バー矩形
    [Test]
    public void SV16_ClipVisibleTabSlotAndComputeReorderBarRect()
    {
        var tabBar = new Rect(100, 10, 300, 28); // [100, 400]

        Assert.Multiple(() =>
        {
            Assert.That(TabDragMath.ClipVisibleTabSlot(0, 4, 40, 160, tabBar),
                Is.EqualTo(new VisibleTabSlot(0, 100, 160)));
            Assert.That(TabDragMath.ClipVisibleTabSlot(3, 4, 350, 470, tabBar),
                Is.EqualTo(new VisibleTabSlot(3, 350, 400)));
            Assert.That(TabDragMath.ClipVisibleTabSlot(1, 4, 160, 350, tabBar),
                Is.EqualTo(new VisibleTabSlot(1, 160, 350)));
            // 非交差・範囲外・非有限・0幅以下・単独タブ
            Assert.That(TabDragMath.ClipVisibleTabSlot(0, 4, 0, 100, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(3, 4, 400, 500, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(-1, 4, 120, 200, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(4, 4, 120, 200, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(1, 4, double.NaN, 200, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(1, 4, 200, 200, tabBar), Is.Null);
            Assert.That(TabDragMath.ClipVisibleTabSlot(0, 1, 120, 200, tabBar), Is.Null);

            // 先頭↔末尾
            var slots = new[]
            {
                new VisibleTabSlot(0, 100, 200),
                new VisibleTabSlot(1, 200, 300),
                new VisibleTabSlot(2, 300, 400)
            };
            var zone = TabDragMath.ComputeReorderTabBarZone(tabBar, new Rect(100, 10, 300, 500));
            Assert.That(zone, Is.EqualTo(new Rect(100, 10, 300, 34)));
            Assert.That(TabDragMath.ResolveReorderTarget(0, 3, slots, new Point(380, 20), zone)?.TargetIndex, Is.EqualTo(2));
            Assert.That(TabDragMath.ResolveReorderTarget(2, 3, slots, new Point(110, 20), zone)?.TargetIndex, Is.EqualTo(0));

            Assert.That(TabDragMath.ComputeReorderBarRect(200, tabBar), Is.EqualTo(new Rect(200, 12, 3, 24)));
            Assert.That(TabDragMath.ComputeReorderBarRect(double.NaN, tabBar), Is.EqualTo(default(Rect)));
        });
    }

    // SV-16 (PR #160 コードレビュー): 部分クリップ時は可視部分の中心で前後判定し、端タブの前後双方への到達性を保つ
    [Test]
    public void SV16_ResolveReorderTargetUsesVisibleMidpointForPartiallyClippedTabs()
    {
        var tabBar = new Rect(100, 10, 300, 28); // 可視範囲 [100, 400]
        var zone = TabDragMath.ComputeReorderTabBarZone(tabBar, new Rect(100, 10, 300, 500));

        // 左端クリップ [40, 160] -> 可視 [100, 160] (midX = 130)、右端クリップ [350, 470] -> 可視 [350, 400] (midX = 375)
        var slots = new[]
        {
            TabDragMath.ClipVisibleTabSlot(0, 4, 40, 160, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(1, 4, 160, 255, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(2, 4, 255, 350, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(3, 4, 350, 470, tabBar)!.Value,
        };

        // 半分以上隠れた端タブ: 左端 [20, 140] -> 可視 [100, 140] (midX = 120)、右端 [360, 480] -> 可視 [360, 400] (midX = 380)
        var heavilyClippedSlots = new[]
        {
            TabDragMath.ClipVisibleTabSlot(0, 4, 20, 140, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(1, 4, 140, 250, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(2, 4, 250, 360, tabBar)!.Value,
            TabDragMath.ClipVisibleTabSlot(3, 4, 360, 480, tabBar)!.Value,
        };

        Assert.Multiple(() =>
        {
            // 左端クリップ [40, 160] -> 可視 [100, 160], midX = 130 (source=2 として前=0 / 後=1 を判定)
            var leftBefore = TabDragMath.ResolveReorderTarget(2, 4, slots, new Point(129.99, 20), zone);
            var leftAfter = TabDragMath.ResolveReorderTarget(2, 4, slots, new Point(130.0, 20), zone);
            Assert.That(leftBefore?.InsertSlot, Is.EqualTo(0));
            Assert.That(leftBefore?.TargetIndex, Is.EqualTo(0));
            Assert.That(leftAfter?.InsertSlot, Is.EqualTo(1));
            Assert.That(leftAfter?.TargetIndex, Is.EqualTo(1));

            // 右端クリップ [350, 470] -> 可視 [350, 400], midX = 375 (source=1 として前=3 / 後=4 を判定)
            var rightBefore = TabDragMath.ResolveReorderTarget(1, 4, slots, new Point(374.99, 20), zone);
            var rightAfter = TabDragMath.ResolveReorderTarget(1, 4, slots, new Point(375.0, 20), zone);
            Assert.That(rightBefore?.InsertSlot, Is.EqualTo(3));
            Assert.That(rightBefore?.TargetIndex, Is.EqualTo(2));
            Assert.That(rightAfter?.InsertSlot, Is.EqualTo(4));
            Assert.That(rightAfter?.TargetIndex, Is.EqualTo(3));

            // 半分以上隠れていても可視部分中心により左端の前 (insertSlot=0)・右端の後ろ (insertSlot=4) へ到達可能
            Assert.That(TabDragMath.ResolveReorderTarget(2, 4, heavilyClippedSlots, new Point(119.99, 20), zone)?.InsertSlot, Is.EqualTo(0));
            Assert.That(TabDragMath.ResolveReorderTarget(1, 4, heavilyClippedSlots, new Point(380.0, 20), zone)?.InsertSlot, Is.EqualTo(4));
        });
    }

    // SV-16: 1 ペイン左右分割の判定領域（40%/20%/40%）境界値と 50%/50% プレビュー矩形の分離
    [Test]
    public void SV16_SinglePaneSplitZoneAndPreviewRectRespectExactBoundaries()
    {
        var content = new Rect(100, 50, 1000, 600); // leftLimit=500, rightStart=700, Right=1100

        Assert.Multiple(() =>
        {
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(99.99, 200)), Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(100, 200)), Is.EqualTo(TabDragActionKind.SplitLeft));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(499.99, 200)), Is.EqualTo(TabDragActionKind.SplitLeft));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(500, 200)), Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(500.01, 200)), Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(699.99, 200)), Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(700, 200)), Is.EqualTo(TabDragActionKind.SplitRight));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(700.01, 200)), Is.EqualTo(TabDragActionKind.SplitRight));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(1099.99, 649.99)), Is.EqualTo(TabDragActionKind.SplitRight));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(1100, 200)), Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ResolveSinglePaneSplitZone(content, new Point(200, 650)), Is.EqualTo(TabDragActionKind.None));

            // プレビュー矩形は分割後 50% / 50%（判定 40% と区別）
            Assert.That(TabDragMath.ComputeSplitPreviewRect(content, TabDragActionKind.SplitLeft),
                Is.EqualTo(new Rect(100, 50, 500, 600)));
            Assert.That(TabDragMath.ComputeSplitPreviewRect(content, TabDragActionKind.SplitRight),
                Is.EqualTo(new Rect(600, 50, 500, 600)));
            Assert.That(TabDragMath.ComputeSplitPreviewRect(content, TabDragActionKind.None),
                Is.EqualTo(default(Rect)));
            Assert.That(TabDragMath.ComputeSplitPreviewRect(new Rect(0, 0, 0, 100), TabDragActionKind.SplitLeft),
                Is.EqualTo(default(Rect)));
        });
    }

    // SV-16: 優先順位統合（タブバー 6 DIP 延長 > 1 ペイン分割 > 2 ペイン反対側移動）とスプリッタ／バナー隙間
    [Test]
    public void SV16_ResolveTabDragTargetAppliesPrioritySplitterAndBannerGap()
    {
        var singleLeft = new Rect(0, 0, 1000, 600);
        var tabBar = new Rect(0, 0, 1000, 28); // 6 DIP 延長後は [0, 34)
        var content = new Rect(0, 80, 1000, 520); // [34, 80) はバナー／検索欄
        var slots = new[]
        {
            new VisibleTabSlot(0, 0, 100),
            new VisibleTabSlot(1, 100, 200),
            new VisibleTabSlot(2, 200, 300)
        };

        Assert.Multiple(() =>
        {
            // 1 ペイン: タブバー下端 +5.99 DIP は優先 1（Reorder）、+6.0 DIP（バナー領域）は None
            var inTolerance = TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: false, new Point(260, 33.99),
                tabBar, slots, singleLeft, default, content);
            Assert.That(inTolerance.Action, Is.EqualTo(TabDragActionKind.Reorder));
            Assert.That(inTolerance.Reorder?.TargetIndex, Is.EqualTo(2));

            var inBanner = TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: false, new Point(100, 34.0),
                tabBar, slots, singleLeft, default, content);
            Assert.That(inBanner.Action, Is.EqualTo(TabDragActionKind.None));

            // 1 ペイン: コード領域右端は SplitRight、中央は None
            Assert.That(TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: false, new Point(800, 200),
                tabBar, slots, singleLeft, default, content).Action, Is.EqualTo(TabDragActionKind.SplitRight));
            Assert.That(TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: false, new Point(500, 200),
                tabBar, slots, singleLeft, default, content).Action, Is.EqualTo(TabDragActionKind.None));

            // 1 ペイン単独タブ: 常に None
            Assert.That(TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 1, isSplit: false, new Point(800, 200),
                tabBar, slots, singleLeft, default, content).Action, Is.EqualTo(TabDragActionKind.None));

            // 2 ペイン: スプリッタ 6 DIP 上は None、反対側ペインは MoveToOtherPane
            var splitLeft = new Rect(0, 0, 497, 600);
            var splitRight = new Rect(503, 0, 497, 600);
            var leftBar = new Rect(0, 0, 497, 28);
            Assert.That(TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: true, new Point(500, 100),
                leftBar, slots, splitLeft, splitRight, default).Action, Is.EqualTo(TabDragActionKind.None));
            var moveOther = TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: true, new Point(700, 100),
                leftBar, slots, splitLeft, splitRight, default);
            Assert.That(moveOther.Action, Is.EqualTo(TabDragActionKind.MoveToOtherPane));
            Assert.That(moveOther.TargetPane, Is.EqualTo(EditorPaneId.Right));

            // 非有限座標・sourcePaneBounds.Bottom による下端クランプ
            Assert.That(TabDragMath.ResolveTabDragTarget(
                EditorPaneId.Left, 0, 3, isSplit: false, new Point(double.NaN, 10),
                tabBar, slots, singleLeft, default, content).Action, Is.EqualTo(TabDragActionKind.None));
            Assert.That(TabDragMath.ComputeReorderTabBarZone(tabBar, new Rect(0, 0, 1000, 30)),
                Is.EqualTo(new Rect(0, 0, 1000, 30)));
        });
    }
}
