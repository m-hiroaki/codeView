using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;

namespace CodeView.Tests.Operations;

internal sealed class TabManagerSessionTests
{
    private static SourcePath PathIn(string root, string rel) =>
        SourcePath.Create(Path.Combine(root, rel), root);

    [Test]
    public void RestoreSessionTabsRegistersDeferredSharesEntriesAndMaterializesOnDemand() => SingleThreadTestContext.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-tab-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var calls = new List<string>();
            using var slot = new SemaphoreSlim(1);
            using var tabs = new TabManager((path, choice, ct) =>
            {
                lock (calls) calls.Add(Path.GetFileName(path.FullPath));
                using var builder = new AvaloniaEditDocumentAdapter().CreateBuilder();
                builder.Append(path.FullPath.AsMemory());
                return OperationResult<LoadedFile>.Success(new LoadedFile(
                    path,
                    new SourceStamp(path.FullPath.Length, DateTime.UnixEpoch),
                    "utf-8",
                    builder.Complete(ct)));
            }, slot);

            var a = PathIn(root, "a.cs");
            var b = PathIn(root, "b.cs");
            var c = PathIn(root, "c.cs");

            var restored = tabs.RestoreSessionTabs(
                [
                    new SessionTabSeed(a, EncodingChoice.Auto, new TextPosition(10, 2), 4, 80, null),
                    new SessionTabSeed(b, EncodingChoice.Utf8, new TextPosition(5, 1), 0, 20, true)
                ],
                leftActiveIndex: 0,
                [
                    new SessionTabSeed(a, EncodingChoice.Auto, new TextPosition(30, 4), 12, 300, null),
                    new SessionTabSeed(c, EncodingChoice.Cp932, new TextPosition(1, 1), 0, 0, null)
                ],
                rightActiveIndex: 1,
                activePane: EditorPaneId.Right,
                applyPositions: true);

            Assert.That(tabs.IsSplit, Is.True);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(calls, Is.Empty); // No disk read until explicitly materialized
            Assert.That(tabs.LeftTabs.All(t => t.Status == TabStatus.Deferred), Is.True);
            Assert.That(tabs.RightTabs.All(t => t.Status == TabStatus.Deferred), Is.True);

            // Shared entry between left[0] and right[0] with independent positions
            Assert.That(ReferenceEquals(tabs.LeftTabs[0].Entry, tabs.RightTabs[0].Entry), Is.True);
            Assert.That(tabs.LeftTabs[0].Position, Is.EqualTo(new TextPosition(10, 2)));
            Assert.That(tabs.RightTabs[0].Position, Is.EqualTo(new TextPosition(30, 4)));
            Assert.That(restored.OriginalPositionsByTabId[tabs.LeftTabs[0].Id].Position, Is.EqualTo(new TextPosition(10, 2)));
            Assert.That(restored.OriginalPositionsByTabId[tabs.RightTabs[0].Id].Position, Is.EqualTo(new TextPosition(30, 4)));

            // Capture preserves Deferred metadata
            tabs.CaptureSessionTabs(root, out var leftCap, out var rightCap, out var isSplit, out var activePane);
            Assert.That(isSplit, Is.True);
            Assert.That(activePane, Is.EqualTo(EditorPaneId.Right));
            Assert.That(leftCap.Tabs.Select(t => t.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));
            Assert.That(leftCap.Tabs[1].MarkdownPreview, Is.True);
            Assert.That(rightCap.Tabs[0].CaretLine, Is.EqualTo(30));

            // Materialize only right active tab (c.cs)
            var matC = await tabs.MaterializeDeferredAsync(tabs.RightTabs[1]);
            Assert.That(matC.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(calls, Is.EqualTo(new[] { "c.cs" }));
            Assert.That(tabs.LeftTabs[1].Status, Is.EqualTo(TabStatus.Deferred));

            // OpenKeyAsync on an existing Deferred tab must trigger load instead of returning empty tab
            var openB = await tabs.OpenAsync(b);
            Assert.That(openB.Status, Is.EqualTo(OperationStatus.Success));
            Assert.That(openB.Value.Status, Is.EqualTo(TabStatus.Ready));
            Assert.That(calls, Is.EqualTo(new[] { "c.cs", "b.cs" }));

            // Reorder/Move Deferred tabs without loading them
            Assert.That(tabs.ReorderTab(tabs.LeftTabs[0], 1), Is.True);
            Assert.That(calls, Has.Count.EqualTo(2));
            Assert.That(tabs.LeftTabs[1].Status, Is.EqualTo(TabStatus.Deferred));

            // Branch switch invalidation keeps Deferred tabs Deferred and resets position
            tabs.InvalidateNormalTabsForBranchSwitch(nextContentEpoch: 1);
            Assert.That(tabs.LeftTabs[1].Status, Is.EqualTo(TabStatus.Deferred));
            Assert.That(tabs.LeftTabs[1].Position, Is.EqualTo(new TextPosition(1, 1)));
            Assert.That(tabs.RightTabs[0].Position, Is.EqualTo(new TextPosition(1, 1)));
            Assert.That(tabs.GetNormalTabsInReloadPriority().Any(t => t.Status == TabStatus.Deferred), Is.False);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    });

    [Test]
    public void RestoreSessionTabsNormalizesToSinglePaneWhenRightEmptyAndRespectsApplyPositionsFalse() => SingleThreadTestContext.Run(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "codeview-tab-session-single-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var slot = new SemaphoreSlim(1);
            using var tabs = new TabManager((path, _, _) => OperationResult<LoadedFile>.Cancelled(), slot);
            var a = PathIn(root, "a.cs");

            var result = tabs.RestoreSessionTabs(
                [new SessionTabSeed(a, EncodingChoice.Auto, new TextPosition(25, 9), 10, 400, null)],
                0,
                [],
                0,
                EditorPaneId.Right,
                applyPositions: false);

            Assert.That(tabs.IsSplit, Is.False);
            Assert.That(tabs.ActivePane, Is.EqualTo(EditorPaneId.Left));
            Assert.That(tabs.LeftTabs[0].Position, Is.EqualTo(new TextPosition(1, 1)));
            Assert.That(tabs.LeftTabs[0].HorizontalOffset, Is.EqualTo(0));
            Assert.That(tabs.LeftTabs[0].VerticalOffset, Is.EqualTo(0));
            Assert.That(result.OriginalPositionsByTabId[tabs.LeftTabs[0].Id], Is.EqualTo(
                new SavedTabPosition(new TextPosition(25, 9), 10, 400)));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return Task.CompletedTask;
    });
}
