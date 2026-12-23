using System.Xml.Linq;
using Avalonia;
using Avalonia.Input;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;
using CodeView.Tests.Files;

namespace CodeView.Tests.Presentation;

internal sealed class ImageViewerTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static async Task YieldTreeAsync() => await Task.Yield();

    private sealed class TrackingResource : IDisposable
    {
        private int _disposed;
        public string Name { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public TrackingResource(string name) => Name = name;

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    [Test]
    public void ImageViewportMathComputesFitZoomMarginsClampingAndFormats()
    {
        var largeFit = ImageViewportMath.ComputeFitZoom(
            new Size(16384, 16384), new Size(900, 680), cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var smallFit = ImageViewportMath.ComputeFitZoom(
            new Size(128, 128), new Size(900, 680), cardPadding: 0, ImageViewportMargins.TabViewer, minFitZoom: 0.02);
        var anchored = ImageViewportMath.ComputeAnchoredZoom(
            1.0, new Point(100, 100), 2.0, new Point(400, 300),
            new Size(1000, 800), new Size(900, 680), cardPadding: 0, largeFit, ImageViewportMargins.TabViewer);

        Assert.Multiple(() =>
        {
            Assert.That(largeFit, Is.InRange(0.02, 0.05));
            Assert.That(smallFit, Is.EqualTo(ImageViewportMath.MaxInitialFitZoom));
            Assert.That(anchored.Zoom, Is.EqualTo(2.0).Within(1e-6));
            Assert.That(ImageViewportMath.FormatZoomLabel(1.256), Is.EqualTo("126%"));
            Assert.That(ImageViewportMath.ComputeDoubleClickTargetZoom(0.5, isFitted: true), Is.EqualTo(1.0));
            Assert.That(ImageViewportMath.ComputeDoubleClickTargetZoom(1.5, isFitted: true), Is.EqualTo(2.0));
            Assert.That(ImageViewportMath.ComputeDoubleClickTargetZoom(0.5, isFitted: false), Is.EqualTo(0.5));
            Assert.That(ImageViewportMath.IsZoomWheelModifier(KeyModifiers.Meta, isMacOs: true), Is.True);
            Assert.That(ImageViewportMath.IsZoomWheelModifier(KeyModifiers.Meta, isMacOs: false), Is.False);
            Assert.That(ImageViewportMath.ComputeWheelPanDelta(new Vector(0, 1), KeyModifiers.Shift).X,
                Is.EqualTo(ImageViewportMath.WheelPanPixels));
        });
    }

    [Test]
    public void ViewModelOpensImageTabWithMetadataAndDisablesTextOnlyActions() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-img-vm-");
        var handles = new List<TrackingResource>();
        using var operations = CreateOperations(handles);
        var viewModel = CreateViewModel(root.FullName, operations);
        try
        {
            var pngPath = Path.Combine(root.FullName, "sample.png");
            await File.WriteAllBytesAsync(pngPath, ImageFileReaderTests.CreatePngHeader(256, 128));

            var activeEvents = 0;
            viewModel.ActiveImageChanged += (_, _) => activeEvents++;

            await viewModel.InitializeAsync([pngPath]);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HasImage, Is.True);
                Assert.That(viewModel.IsImageActive, Is.True);
                Assert.That(viewModel.HasDocument, Is.False);
                Assert.That(viewModel.IsEmptyWorkspaceVisible, Is.False);
                Assert.That(viewModel.ShowEncodingButton, Is.False);
                Assert.That(viewModel.CanReopenEncoding, Is.False);
                Assert.That(viewModel.CanReload, Is.True);
                Assert.That(viewModel.CanRevealInFileManager, Is.True);
                Assert.That(viewModel.CanOpenInDefaultTextEditor, Is.False);
                Assert.That(viewModel.CanShowHeadDiffForActiveFile, Is.False);
                Assert.That(viewModel.ImageFormatLabel, Is.EqualTo("PNG"));
                Assert.That(viewModel.ImageDimensionsLabel, Is.EqualTo("256 × 128"));
                Assert.That(viewModel.ImageFileSizeLabel, Is.EqualTo("24 B"));
                Assert.That(viewModel.ImageStatusSummary, Is.EqualTo("PNG  256 × 128  24 B"));
                Assert.That(viewModel.Position, Is.Empty);
                Assert.That(activeEvents, Is.GreaterThanOrEqualTo(1));
                Assert.That(handles, Has.Count.EqualTo(1));
                Assert.That(handles[0].IsDisposed, Is.False);
            });

            // ReopenEncodingAsync must ignore image tabs
            await viewModel.ReopenEncodingAsync(EncodingChoice.Utf8);
            Assert.That(handles, Has.Count.EqualTo(1));
            Assert.That(handles[0].IsDisposed, Is.False);

            // View state persistence
            viewModel.SaveImageView(new ImageViewState(2.0, false, -12, -34, ImageBackgroundMode.Checkerboard));
            Assert.That(viewModel.Tabs[0].State.ImageView.BackgroundMode, Is.EqualTo(ImageBackgroundMode.Checkerboard));
            Assert.That(viewModel.Tabs[0].State.ImageView.Zoom, Is.EqualTo(2.0));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                operations.Tabs.SaveImageView(viewModel.Tabs[0].State, new ImageViewState(double.NaN, false, 0, 0, ImageBackgroundMode.Default)));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                operations.Tabs.SaveImageView(viewModel.Tabs[0].State, new ImageViewState(0, false, 0, 0, ImageBackgroundMode.Default)));
        }
        finally
        {
            viewModel.Stop();
            Assert.That(handles.All(h => h.IsDisposed), Is.True);
            root.Delete(true);
        }
    });

    [Test]
    public void LruEvictsInactiveImageHandlesAndAutoRedecodesOnReactivation() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-img-lru-");
        var handles = new List<TrackingResource>();
        using var operations = CreateOperations(handles);
        var viewModel = CreateViewModel(root.FullName, operations);
        try
        {
            var files = Enumerable.Range(1, 4)
                .Select(i => Path.Combine(root.FullName, $"img{i}.png"))
                .ToArray();
            foreach (var file in files)
                await File.WriteAllBytesAsync(file, ImageFileReaderTests.CreatePngHeader(100, 100));

            await viewModel.InitializeAsync([files[0]]);
            viewModel.SaveImageView(new ImageViewState(1.5, false, -10, -20, ImageBackgroundMode.Checkerboard));

            for (var i = 1; i < files.Length; i++)
                await viewModel.OpenFilesAsync([files[i]], OpenOrigin.Menu);

            // Opening 4 images exceeds MaxResidentImageTabs (3), so img1 handle must be disposed
            Assert.Multiple(() =>
            {
                Assert.That(handles, Has.Count.EqualTo(4));
                Assert.That(handles[0].IsDisposed, Is.True);
                Assert.That(handles[1].IsDisposed, Is.False);
                Assert.That(handles[2].IsDisposed, Is.False);
                Assert.That(handles[3].IsDisposed, Is.False);
                Assert.That(viewModel.Tabs[0].State.Image, Is.Not.Null);
                Assert.That(viewModel.Tabs[0].State.Image!.HasHandle, Is.False);
                Assert.That(viewModel.Tabs[0].State.ImageView.BackgroundMode, Is.EqualTo(ImageBackgroundMode.Checkerboard));
            });

            // Selecting img1 triggers automatic re-decode while preserving ImageViewState
            viewModel.SelectedTab = viewModel.Tabs[0];
            await viewModel.PendingWork;

            Assert.Multiple(() =>
            {
                Assert.That(handles, Has.Count.EqualTo(5));
                Assert.That(handles[4].IsDisposed, Is.False);
                Assert.That(viewModel.ActiveImage, Is.Not.Null);
                Assert.That(viewModel.ActiveImage!.HasHandle, Is.True);
                Assert.That(viewModel.Tabs[0].State.ImageView.Zoom, Is.EqualTo(1.5));
                Assert.That(viewModel.Tabs[0].State.ImageView.BackgroundMode, Is.EqualTo(ImageBackgroundMode.Checkerboard));
            });
        }
        finally
        {
            viewModel.Stop();
            root.Delete(true);
        }
    });

    [Test]
    public void LruEvictsByDecodedByteBudgetAndDisposesHandlesOnLifecycleTransitions() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-img-mem-");
        var handles = new List<TrackingResource>();
        using var operations = CreateOperations(handles);
        var viewModel = CreateViewModel(root.FullName, operations);
        try
        {
            // Each 4096x4096 image estimates to 64 MiB; 3 images = 192 MiB > 128 MiB limit
            var a = Path.Combine(root.FullName, "big-a.png");
            var b = Path.Combine(root.FullName, "big-b.png");
            var c = Path.Combine(root.FullName, "big-c.png");
            await File.WriteAllBytesAsync(a, ImageFileReaderTests.CreatePngHeader(4096, 4096));
            await File.WriteAllBytesAsync(b, ImageFileReaderTests.CreatePngHeader(4096, 4096));
            await File.WriteAllBytesAsync(c, ImageFileReaderTests.CreatePngHeader(4096, 4096));

            await viewModel.InitializeAsync([a]);
            await viewModel.OpenFilesAsync([b], OpenOrigin.Menu);
            await viewModel.OpenFilesAsync([c], OpenOrigin.Menu);

            Assert.Multiple(() =>
            {
                Assert.That(handles[0].IsDisposed, Is.True);
                Assert.That(handles[1].IsDisposed, Is.False);
                Assert.That(handles[2].IsDisposed, Is.False);
            });

            // Reload disposes old handle and allocates fresh one
            await viewModel.ReloadAsync();
            Assert.That(handles, Has.Count.EqualTo(4));
            Assert.That(handles[2].IsDisposed, Is.True);
            Assert.That(handles[3].IsDisposed, Is.False);

            // MarkMissingOnBranch disposes handle cleanly
            operations.Tabs.MarkMissingOnBranch(viewModel.Tabs[2].State, "other", "main");
            Assert.That(handles[3].IsDisposed, Is.True);

            // InvalidateNormalTabsForBranchSwitch disposes remaining handle
            operations.Tabs.InvalidateNormalTabsForBranchSwitch(42);
            Assert.That(handles[1].IsDisposed, Is.True);
        }
        finally
        {
            viewModel.Stop();
            root.Delete(true);
        }
    });

    [Test]
    public void ErrorsReportImageSpecificMessagesWithoutCrashing() => SingleThreadTestContext.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("codeview-img-err-");
        var handles = new List<TrackingResource>();
        using var operations = CreateOperations(handles);
        var viewModel = CreateViewModel(root.FullName, operations);
        try
        {
            var corrupt = Path.Combine(root.FullName, "corrupt.png");
            var oversized = Path.Combine(root.FullName, "oversized.png");
            await File.WriteAllBytesAsync(corrupt, "not-a-png"u8.ToArray());
            await File.WriteAllBytesAsync(oversized, ImageFileReaderTests.CreatePngHeader(20_000, 100));

            await viewModel.InitializeAsync([corrupt]);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HasImage, Is.False);
                Assert.That(viewModel.Status, Is.EqualTo(UiStrings.FileImageDecodeFailed));
            });

            await viewModel.OpenFilesAsync([oversized], OpenOrigin.Menu);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HasImage, Is.False);
                Assert.That(viewModel.Status, Is.EqualTo(UiStrings.FileImageUnsupportedSize));
            });
        }
        finally
        {
            viewModel.Stop();
            root.Delete(true);
        }
    });

    [Test]
    public void XamlAndThemeResourcesExposeImageViewerControlsAndBrushes()
    {
        var repoRoot = FindRepoRoot();
        var appDoc = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "App.axaml"));
        var themeDictionaries = appDoc.Descendants(AvaloniaNs + "ResourceDictionary")
            .Where(d => d.Attribute(XamlNs + "Key")?.Value is "Dark" or "Light")
            .ToArray();

        Assert.That(themeDictionaries, Has.Length.EqualTo(2));
        foreach (var theme in themeDictionaries)
        {
            var keys = theme.Elements().Select(e => e.Attribute(XamlNs + "Key")?.Value).ToHashSet();
            Assert.Multiple(() =>
            {
                Assert.That(keys, Does.Contain("ImageCheckerboardLightBackground"));
                Assert.That(keys, Does.Contain("ImageCheckerboardDarkBackground"));
            });
        }

        var windowDoc = XDocument.Load(Path.Combine(repoRoot, "src", "codeView", "Presentation", "MainWindow.axaml"));
        var names = windowDoc.Descendants().Select(e => e.Attribute(XamlNs + "Name")?.Value).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("ImageSurface"));
            Assert.That(names, Does.Contain("ImageStage"));
            Assert.That(names, Does.Contain("ImageFrame"));
            Assert.That(names, Does.Contain("ImageDisplay"));
            Assert.That(names, Does.Contain("ImageStatusText"));
        });
    }

    private static AppOperations CreateOperations(List<TrackingResource> handles) =>
        new(
            new FileReader(new SourceAccess()),
            new AvaloniaEditDocumentAdapter(),
            new DirectoryReader(new SourceAccess()),
            decodeImage: prepared =>
            {
                var resource = new TrackingResource(prepared.Path.FullPath);
                handles.Add(resource);
                return new ImageHandle(resource);
            });

    private static MainWindowViewModel CreateViewModel(string root, AppOperations operations) =>
        new(operations, new SettingsStore(new(Path.Combine(root, "portable.json"), Path.Combine(root, "user.json"))), YieldTreeAsync);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
