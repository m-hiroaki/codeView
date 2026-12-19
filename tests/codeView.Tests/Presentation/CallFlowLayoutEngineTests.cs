using System.Text.Json;
using CodeView.Contracts;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class CallFlowLayoutEngineTests
{
    private static CallHierarchyNode MakeNode(string name, int line, string file = "src/app.cpp")
    {
        var range = new LspRange(new LspPosition(line, 0), new LspPosition(line, name.Length));
        using var doc = JsonDocument.Parse("{}");
        return new CallHierarchyNode(
            new CallHierarchySymbolId($"/repo/{file}", range, 12),
            name,
            name,
            null,
            12,
            $"file:///repo/{file}",
            $"/repo/{file}",
            file,
            range,
            range,
            doc.RootElement.Clone(),
            1,
            null,
            IsWithinWorkspace: true);
    }

    private static CallGraphSnapshot MakeSnapshot(int incomingCount, int outgoingCount, int incomingOverflow = 0, bool selfRecursion = false)
    {
        var origin = MakeNode("OriginFunc", 50);
        var inNodes = Enumerable.Range(0, incomingCount).Select(i => MakeNode($"Caller{i}", i + 1)).ToList();
        var outNodes = Enumerable.Range(0, outgoingCount).Select(i => MakeNode($"Callee{i}", 100 + i)).ToList();

        var inEdges = inNodes.Select((n, idx) => new CallHierarchyEdge(
            CallHierarchyDirection.Incoming,
            n.Id,
            origin.Id,
            n.RawUri,
            n.CanonicalPath,
            Enumerable.Range(0, idx + 1).Select(k => new LspRange(new LspPosition(k, 0), new LspPosition(k, 4))).ToList())).ToList();

        var outEdges = outNodes.Select((n, idx) => new CallHierarchyEdge(
            CallHierarchyDirection.Outgoing,
            origin.Id,
            n.Id,
            origin.RawUri,
            origin.CanonicalPath,
            Enumerable.Range(0, idx + 1).Select(k => new LspRange(new LspPosition(50 + k, 0), new LspPosition(50 + k, 4))).ToList())).ToList();

        return new CallGraphSnapshot(
            origin,
            new CallHierarchySideResult(inNodes, inEdges, incomingCount + incomingOverflow, incomingOverflow,
                incomingOverflow > 0 ? CallHierarchyCompletionKind.DisplayCapped : CallHierarchyCompletionKind.Complete),
            new CallHierarchySideResult(outNodes, outEdges, outgoingCount, 0, CallHierarchyCompletionKind.Complete),
            selfRecursion,
            selfRecursion ? 2 : 0,
            "utf-16",
            1,
            "clangd",
            ClangdDatabaseOrigin.Official,
            false,
            false,
            null,
            DateTimeOffset.UtcNow,
            new SourceStamp(100, DateTime.UtcNow));
    }

    [Test]
    public void ComputePlacesThreeColumnsAndScalesRibbonThicknessLogarithmically()
    {
        var snapshot = MakeSnapshot(incomingCount: 3, outgoingCount: 2, incomingOverflow: 4, selfRecursion: true);
        var layout = CallFlowLayoutEngine.Compute(snapshot, viewportWidth: 900);

        Assert.That(layout.IncomingNodes.Count, Is.EqualTo(4)); // 3 + 1 overflow card
        Assert.That(layout.IncomingNodes[^1].IsOverflowSummary, Is.True);
        Assert.That(layout.OutgoingNodes.Count, Is.EqualTo(2));
        Assert.That(layout.SelfLoop, Is.Not.Null);

        // Column X ordering: Incoming < Origin < Outgoing
        Assert.That(layout.IncomingNodes[0].Bounds.Right, Is.LessThan(layout.OriginNode.Bounds.X));
        Assert.That(layout.OriginNode.Bounds.Right, Is.LessThan(layout.OutgoingNodes[0].Bounds.X));

        // Thickness monotonic and bounded
        var t1 = CallFlowLayoutEngine.ComputeRibbonThickness(1);
        var t4 = CallFlowLayoutEngine.ComputeRibbonThickness(4);
        var t16 = CallFlowLayoutEngine.ComputeRibbonThickness(16);
        var t999 = CallFlowLayoutEngine.ComputeRibbonThickness(999);
        Assert.That(t1, Is.GreaterThanOrEqualTo(CallFlowLayoutEngine.MinRibbonThickness));
        Assert.That(t4, Is.GreaterThan(t1));
        Assert.That(t16, Is.GreaterThan(t4));
        Assert.That(t999, Is.LessThanOrEqualTo(CallFlowLayoutEngine.MaxRibbonThickness));
    }

    [Test]
    public void HitTestDetectsNodesAndThinRibbonsWithMinimum10DipHitWidth()
    {
        var snapshot = MakeSnapshot(incomingCount: 1, outgoingCount: 1);
        var layout = CallFlowLayoutEngine.Compute(snapshot, viewportWidth: 800);

        // Origin node hit
        var originHit = CallFlowLayoutEngine.HitTest(layout, layout.OriginNode.Bounds.CenterX, layout.OriginNode.Bounds.CenterY);
        Assert.That(originHit.Node, Is.SameAs(layout.OriginNode));

        // Thin ribbon (callCount = 1, thickness = 2.0 DIP) should still hit at 4.0 DIP offset from centerline (<= 10.0 / 2)
        var ribbon = layout.Ribbons[0];
        Assert.That(ribbon.CenterPolyline.Count, Is.EqualTo(CallHierarchyLimits.BezierHitSegments + 1));
        Assert.That(ribbon.HitWidth, Is.EqualTo(CallHierarchyLimits.MinRibbonHitWidthDip));

        var mid = ribbon.CenterPolyline[ribbon.CenterPolyline.Count / 2];
        var ribbonHit = CallFlowLayoutEngine.HitTest(layout, mid.X, mid.Y + 4.0);
        Assert.That(ribbonHit.Ribbon, Is.SameAs(ribbon));

        // Outside hit width should miss
        var miss = CallFlowLayoutEngine.HitTest(layout, mid.X, mid.Y + 20.0);
        Assert.That(miss.HasHit, Is.False);
    }

    [Test]
    public void PanelViewModelTracksMaximizeRestoreHistoryAndClearsOnClose()
    {
        var vm = new CallFlowPanelViewModel();
        Assert.That(vm.IsOpen, Is.False);

        var snap1 = MakeSnapshot(1, 1);
        var snap2 = MakeSnapshot(2, 1) with { Origin = MakeNode("SecondFunc", 80) };

        vm.BeginLoading();
        Assert.That(vm.IsOpen, Is.True);
        Assert.That(vm.ShowSplitter, Is.True);

        vm.ApplyResult(new CallHierarchyQueryResult(CallHierarchyCompletionKind.Complete, snap1));
        Assert.That(vm.HasSnapshot, Is.True);
        Assert.That(vm.OriginDisplayLabel, Is.EqualTo("OriginFunc"));
        Assert.That(vm.CanGoBack, Is.False);

        vm.ApplyResult(new CallHierarchyQueryResult(CallHierarchyCompletionKind.Complete, snap2));
        Assert.That(vm.CanGoBack, Is.True);
        Assert.That(vm.TryStepBack(out var backNode), Is.True);
        Assert.That(backNode!.DisplayLabel, Is.EqualTo("OriginFunc"));
        Assert.That(vm.CanGoForward, Is.True);

        vm.SavedPanelHeight = 320;
        vm.ToggleMaximize();
        Assert.That(vm.IsMaximized, Is.True);
        Assert.That(vm.ShowSplitter, Is.False);

        vm.RestoreFromMaximize();
        Assert.That(vm.IsMaximized, Is.False);
        Assert.That(vm.SavedPanelHeight, Is.EqualTo(320));

        vm.Close();
        Assert.That(vm.IsOpen, Is.False);
        Assert.That(vm.Snapshot, Is.Null);
        Assert.That(vm.CanGoBack, Is.False);
    }
}
