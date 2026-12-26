using System.Xml.Linq;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;

namespace CodeView.Tests.Presentation;

internal sealed class FileTreeStickyScrollTests
{
    private const double RowHeight = FileTreeStickyScroll.DefaultRowHeight;

    private static SourcePath PathOf(string path) => SourcePath.Create(path, Path.GetTempPath());
    private static SourceEntry Folder(string path, string name) => new(PathOf(path), name, SourceEntryKind.Directory, false);
    private static SourceEntry FileEntry(string path, string name) => new(PathOf(path), name, SourceEntryKind.FileCandidate, false);

    private static TreeSession CreateSession(ISourceAccess source, SemaphoreSlim slot, params SourceEntry[] roots) =>
        new(new DirectoryReader(source), slot, new ExclusionPolicy([]), CancellationToken.None,
            new(PathOf("root"), roots, null), 64);

    private sealed class StubSource(Func<SourcePath, IEnumerable<SourceEntry>> children) : ISourceAccess, IDisposable
    {
        public IEnumerable<SourceEntry> EnumerateChildren(SourcePath path, CancellationToken ct) => children(path);
        public OperationResult<SourcePath> ResolveDirectory(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
        public OperationResult<SourceEntry> InspectPath(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
        public OperationResult<FileStream> OpenRead(SourcePath path, CancellationToken ct) => throw new NotSupportedException();
        public SourceStamp GetStamp(SourcePath path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static async Task<FileTreeViewModel> BuildDeepTreeAsync(int depth, int leafFileCount,
        IReadOnlyDictionary<string, SourceEntry[]>? extra = null)
    {
        var map = new Dictionary<string, SourceEntry[]>(StringComparer.Ordinal);
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
                map[key] = value;
        }

        var current = "d0";
        for (var i = 1; i < depth; i++)
        {
            var next = $"{current}/d{i}";
            map[PathOf(current).FullPath] = [Folder(next, $"d{i}")];
            current = next;
        }

        var leaves = Enumerable.Range(0, leafFileCount)
            .Select(i => FileEntry($"{current}/file-{i:D2}.txt", $"file-{i:D2}.txt"))
            .ToArray();
        map[PathOf(current).FullPath] = leaves;

        var source = new StubSource(path => map.TryGetValue(path.FullPath, out var entries) ? entries : []);
        var slot = new SemaphoreSlim(1);
        var roots = new List<SourceEntry> { Folder("d0", "d0"), Folder("sibling", "sibling") };
        var session = CreateSession(source, slot, roots.ToArray());
        var view = new FileTreeViewModel(async () => await Task.Yield());
        await view.BindAsync(session);

        var folder = view.Rows[0];
        for (var i = 0; i < depth; i++)
        {
            await view.ExpandAsync(folder);
            var next = view.Rows.FirstOrDefault(r => ReferenceEquals(r.Parent, folder) && r.CanExpand);
            if (next is null) break;
            folder = next;
        }

        return view;
    }

    [TestCase(600, RowHeight, 5)]
    [TestCase(275, RowHeight, 5)]
    [TestCase(274.9, RowHeight, 4)]
    [TestCase(150, RowHeight, 2)]
    [TestCase(110, RowHeight, 2)]
    [TestCase(109.9, RowHeight, 1)]
    [TestCase(55, RowHeight, 1)]
    [TestCase(54.9, RowHeight, 0)]
    [TestCase(50, RowHeight, 0)]
    [TestCase(0, RowHeight, 0)]
    [TestCase(-100, RowHeight, 0)]
    [TestCase(double.NaN, RowHeight, 0)]
    [TestCase(double.PositiveInfinity, RowHeight, 0)]
    [TestCase(400, 0, 0)]
    [TestCase(400, -22, 0)]
    [TestCase(400, double.NaN, 0)]
    [TestCase(400, double.PositiveInfinity, 0)]
    [TestCase(double.MaxValue, 1e-300, 5)]
    public void ComputeMaxStickyLinesRespectsRatioCapAndInvalidInputs(double viewportHeight, double rowHeight, int expected)
    {
        Assert.That(FileTreeStickyScroll.ComputeMaxStickyLines(viewportHeight, rowHeight), Is.EqualTo(expected));
    }

    [Test]
    public void ComputeStickyRowsHandlesEmptyAndInvalidInputs() => SingleThreadTestContext.Run(async () =>
    {
        var view = await BuildDeepTreeAsync(depth: 3, leafFileCount: 5);
        Assert.Multiple(() =>
        {
            Assert.That(FileTreeStickyScroll.ComputeStickyRows([], 100, 600, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, 0, 600, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, -10, 600, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, double.NaN, 600, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, double.PositiveInfinity, 600, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, 44, 50, RowHeight), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, 44, 600, 0), Is.Empty);
            Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, 44, 600, -RowHeight), Is.Empty);
        });
    });

    [Test]
    public void ComputeStickyRowsTracksNestedAncestorsAndSiblingBoundaries() => SingleThreadTestContext.Run(async () =>
    {
        // Rows: [0]=d0, [1]=d1, [2]=d2, [3]=file-00, [4]=file-01, [5]=file-02, [6]=file-03, [7]=sibling
        var view = await BuildDeepTreeAsync(depth: 3, leafFileCount: 4);

        string[] NamesAt(double offsetY, double viewportHeight = 600) =>
            FileTreeStickyScroll.ComputeStickyRows(view.Rows, offsetY, viewportHeight, RowHeight)
                .Select(r => r.Name)
                .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(NamesAt(0), Is.Empty);
            // Scrolling d0 by 1px pins d0 at slot 0, which overlaps d1 (slot 1) and d2 (slot 2),
            // so the converging slot algorithm immediately pins ["d0", "d1", "d2"] without hiding children.
            Assert.That(NamesAt(1), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            Assert.That(NamesAt(RowHeight - 1e-9), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            Assert.That(NamesAt(RowHeight), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            Assert.That(NamesAt(RowHeight + 1), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            Assert.That(NamesAt(2 * RowHeight), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            // Reverse scroll back to top clears pinned rows
            Assert.That(NamesAt(0), Is.Empty);
            // Subtree end boundary: index 7 is "sibling", index 6 is last leaf of d2 (file-03)
            // slot 0: topIndex = 3, bottomIndex = 4 (d0); slot 1: top=4, bottom=5 (d0/d1); slot 2: top=5, bottom=6 (d0/d1/d2)
            Assert.That(NamesAt(3 * RowHeight), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            // offsetY = 4*RowHeight: slot 0 (4,5)=d0, slot 1 (5,6)=d1, slot 2 (6,7)->bottom is sibling -> breaks
            Assert.That(NamesAt(4 * RowHeight), Is.EqualTo(new[] { "d0", "d1" }));
            // offsetY = 4*RowHeight - 1: slot 2 bottom is 7*RowHeight - 1 -> index 6 (still inside d2)
            Assert.That(NamesAt(4 * RowHeight - 1), Is.EqualTo(new[] { "d0", "d1", "d2" }));
            // offsetY = 5*RowHeight: bottom of slot 0 is index 6 (still d0), slot 1 bottom is index 7 (sibling) -> only d0
            Assert.That(NamesAt(5 * RowHeight), Is.EqualTo(new[] { "d0" }));
            // offsetY = 6*RowHeight: bottom of slot 0 is index 7 (sibling) -> empty
            Assert.That(NamesAt(6 * RowHeight), Is.Empty);
        });
    });

    [Test]
    public void ComputeStickyRowsCapsAtFiveOuterLevelsAndViewportRatio() => SingleThreadTestContext.Run(async () =>
    {
        var view = await BuildDeepTreeAsync(depth: 7, leafFileCount: 12);

        var full = FileTreeStickyScroll.ComputeStickyRows(view.Rows, 10 * RowHeight, 600, RowHeight)
            .Select(r => r.Name)
            .ToArray();
        var narrow = FileTreeStickyScroll.ComputeStickyRows(view.Rows, 10 * RowHeight, 120, RowHeight)
            .Select(r => r.Name)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(full, Is.EqualTo(new[] { "d0", "d1", "d2", "d3", "d4" }));
            Assert.That(narrow, Is.EqualTo(new[] { "d0", "d1" }));
        });
    });

    [Test]
    public void ComputeStickyRowsIgnoresEmptyExpandedAndCollapsedFolders() => SingleThreadTestContext.Run(async () =>
    {
        var emptyMap = new Dictionary<string, SourceEntry[]>
        {
            [PathOf("emptyDir").FullPath] = [],
            [PathOf("parent").FullPath] = [Folder("parent/child", "child")]
        };
        var source = new StubSource(path => emptyMap.TryGetValue(path.FullPath, out var entries) ? entries : []);
        var slot = new SemaphoreSlim(1);
        var session = CreateSession(source, slot, Folder("emptyDir", "emptyDir"), Folder("parent", "parent"), Folder("tail", "tail"));
        var view = new FileTreeViewModel(async () => await Task.Yield());
        await view.BindAsync(session);

        await view.ExpandAsync(view.Rows[0]); // emptyDir (no children)
        Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, 1, 600, RowHeight), Is.Empty);

        var parent = view.Rows[1];
        await view.ExpandAsync(parent);
        // Offset past emptyDir (row 0) so parent (row 1) is scrolled at top with child (row 2) below it.
        Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, RowHeight + 1, 600, RowHeight).Select(r => r.Name).ToArray(),
            Is.EqualTo(new[] { "parent" }));

        view.Collapse(parent);
        Assert.That(FileTreeStickyScroll.ComputeStickyRows(view.Rows, RowHeight + 1, 600, RowHeight), Is.Empty);
    });

    [Test]
    public void ComputeJumpScrollOffsetReservesParentRowsAndClamps()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(0, 0, 5, RowHeight, 1000, 300), Is.EqualTo(0));
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(10, 2, 5, RowHeight, 1000, 300), Is.EqualTo(8 * RowHeight));
            // Depth > maxStickyLines clamps reserved parents to maxStickyLines
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(10, 7, 5, RowHeight, 1000, 300), Is.EqualTo(5 * RowHeight));
            // Clamp to extent - viewport
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(40, 0, 5, RowHeight, 500, 300), Is.EqualTo(200));
            // Invalid inputs
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(-1, 2, 5, RowHeight, 500, 300), Is.EqualTo(0));
            Assert.That(FileTreeStickyScroll.ComputeJumpScrollOffset(10, 2, 5, 0, 500, 300), Is.EqualTo(0));
        });
    }

    [Test]
    public void ComputeRevealScrollOffsetRevealsHiddenRowsOnly()
    {
        Assert.Multiple(() =>
        {
            // Row hidden under 2 sticky lines (offset 100, stickyHeight 44, rowTop 110 -> target 66)
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(5, 100, 2, RowHeight, 1000, 300),
                Is.EqualTo(66).Within(1e-6));
            // Row already visible just below sticky header (offset 100, stickyHeight 44, rowTop 154 -> null)
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(7, 100, 2, RowHeight, 1000, 300), Is.Null);
            // Exactly at bottom edge of sticky header (rowTop = 144, offset 100, stickyHeight 44 -> null)
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(6, 88, 2, RowHeight, 1000, 300), Is.Null);
            // Clamps to 0 at top
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(1, 10, 2, RowHeight, 1000, 300),
                Is.EqualTo(0).Within(1e-6));
            // Zero sticky lines or invalid inputs
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(2, 100, 0, RowHeight, 1000, 300), Is.Null);
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(-1, 100, 2, RowHeight, 1000, 300), Is.Null);
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(2, double.NaN, 2, RowHeight, 1000, 300), Is.Null);
            Assert.That(FileTreeStickyScroll.ComputeRevealScrollOffset(2, 100, 2, 0, 1000, 300), Is.Null);
        });
    }

    [Test]
    public void ComputeWheelScrollOffsetScrollsAndClamps()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(100, -1, RowHeight, 1000, 300),
                Is.EqualTo(100 + 3 * RowHeight).Within(1e-6));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(100, 1, RowHeight, 1000, 300),
                Is.EqualTo(100 - 3 * RowHeight).Within(1e-6));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(20, 2, RowHeight, 1000, 300), Is.EqualTo(0));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(680, -2, RowHeight, 1000, 300), Is.EqualTo(700));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(100, 0, RowHeight, 1000, 300), Is.EqualTo(100));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(double.NaN, 1, RowHeight, 1000, 300), Is.EqualTo(0));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(100, double.NaN, RowHeight, 1000, 300), Is.EqualTo(100));
            Assert.That(FileTreeStickyScroll.ComputeWheelScrollOffset(100, 1, 0, 1000, 300), Is.EqualTo(100));
        });
    }

    [Test]
    public void MainWindowXamlDefinesFileTreeStickyScrollHeaderAndFixedRowHeight()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);

        var xamlPath = Path.Combine(dir!.FullName, "src", "codeView", "Presentation", "MainWindow.axaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace avalonia = "https://github.com/avaloniaui";

        XElement? FindByName(string name) =>
            doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == name);

        var list = FindByName("FileTreeList");
        var header = FindByName("FileTreeStickyScrollHeader");
        var rows = FindByName("FileTreeStickyScrollRows");
        var quickOpen = FindByName("QuickOpenResultsList");

        Assert.Multiple(() =>
        {
            Assert.That(list, Is.Not.Null);
            Assert.That(header, Is.Not.Null);
            Assert.That(rows, Is.Not.Null);
            Assert.That(quickOpen, Is.Not.Null);

            Assert.That(header!.Parent, Is.SameAs(list!.Parent));
            var siblings = header.Parent!.Elements().ToList();
            Assert.That(siblings.IndexOf(header), Is.EqualTo(siblings.IndexOf(list) + 1));
            Assert.That(siblings.IndexOf(quickOpen!), Is.GreaterThan(siblings.IndexOf(header)));
            Assert.That(header.Attribute("IsVisible")?.Value, Is.EqualTo("False"));
            Assert.That(rows!.Parent, Is.SameAs(header));

            var itemStyle = list.Descendants(avalonia + "Style")
                .FirstOrDefault(s => s.Attribute("Selector")?.Value == "ListBoxItem");
            Assert.That(itemStyle, Is.Not.Null);
            var heightSetter = itemStyle!.Elements(avalonia + "Setter")
                .FirstOrDefault(s => s.Attribute("Property")?.Value == "Height");
            Assert.That(heightSetter?.Attribute("Value")?.Value, Is.EqualTo("22"));
        });
    }
}
