using System.Text.Json;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Settings;

namespace CodeView.Tests.Navigation;

internal sealed class SemanticProgressStatusTests
{
    [Test]
    public void ClangdNavigationEmitsIndexingTransitionsAndDeduplicatesReports()
    {
        var events = new List<bool>();
        var clangd = new ClangdNavigation("/tmp", null, "/tmp/cache", onIndexingChanged: events.Add);

        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"begin"}}"""));
        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"report","percentage":25}}"""));
        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"report","percentage":75}}"""));
        Assert.That(clangd.IsIndexing, Is.True);
        Assert.That(events, Is.EqualTo(new[] { true }));

        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"end"}}"""));
        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"end"}}"""));
        Assert.That(clangd.IsIndexing, Is.False);
        Assert.That(clangd.IsIndexReady, Is.True);
        Assert.That(events, Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public void ClangdNavigationHandlesReportWithoutBeginAndResetsOnInitOrReset()
    {
        var events = new List<bool>();
        var clangd = new ClangdNavigation("/tmp", null, "/tmp/cache", onIndexingChanged: events.Add);

        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"report"}}"""));
        Assert.That(clangd.IsIndexing, Is.True);
        Assert.That(events, Is.EqualTo(new[] { true }));

        clangd.ResetProgress();
        clangd.ResetProgress();
        Assert.That(clangd.IsIndexing, Is.False);
        Assert.That(events, Is.EqualTo(new[] { true, false }));

        clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"begin"}}"""));
        using (var stream = new MemoryStream())
        using (var writer = new Utf8JsonWriter(stream))
            clangd.WriteInitialization(writer);
        Assert.That(clangd.IsIndexing, Is.False);
        Assert.That(events, Is.EqualTo(new[] { true, false, true, false }));
    }

    [Test]
    public async Task RoslynNavigationEmitsLoadingTransitionsAndClearsOnCompletionOrFailure()
    {
        var temp = Directory.CreateTempSubdirectory("codeview-roslyn-progress-");
        try
        {
            var slnPath = Path.Combine(temp.FullName, "App.sln");
            await File.WriteAllTextAsync(slnPath, "");
            var events = new List<bool>();
            var roslyn = new RoslynNavigation(temp.FullName, slnPath, onProjectLoadingChanged: events.Add);

            using var input = new BlockingReadStream();
            using var output = new MemoryStream();
            await using var transport = new LspTransport(input, output, (_, _) => { }, (_, _) => null);

            await roslyn.OpenProjectAsync(transport, CancellationToken.None);
            Assert.That(roslyn.IsProjectLoading, Is.True);
            Assert.That(events, Is.EqualTo(new[] { true }));

            roslyn.Observe("workspace/projectInitializationComplete", Parse("{}"));
            roslyn.Observe("workspace/projectInitializationComplete", Parse("{}"));
            Assert.That(roslyn.IsProjectLoading, Is.False);
            Assert.That(events, Is.EqualTo(new[] { true, false }));

            // Reset clears active loading without emitting duplicate false when idle.
            await roslyn.OpenProjectAsync(transport, CancellationToken.None);
            Assert.That(roslyn.IsProjectLoading, Is.True);
            roslyn.ResetProgress();
            roslyn.ResetProgress();
            Assert.That(roslyn.IsProjectLoading, Is.False);
            Assert.That(events, Is.EqualTo(new[] { true, false, true, false }));

            // Cancelled / failed send clears loading state immediately.
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await roslyn.OpenProjectAsync(transport, new CancellationToken(canceled: true)));
            Assert.That(roslyn.IsProjectLoading, Is.False);
            Assert.That(events, Is.EqualTo(new[] { true, false, true, false, true, false }));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Test]
    public async Task AppOperationsTracksCombinedActivityRejectsStaleSessionsAndClearsOnRetire()
    {
        var firstDir = Directory.CreateTempSubdirectory("codeview-op-act1-");
        var secondDir = Directory.CreateTempSubdirectory("codeview-op-act2-");
        try
        {
            var slnPath = Path.Combine(firstDir.FullName, "App.sln");
            await File.WriteAllTextAsync(slnPath, "");

            var access = new SourceAccess();
            using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
            var snapshots = new List<SemanticActivitySnapshot>();
            operations.SemanticActivityChanged += snapshots.Add;

            var first = (await operations.OpenFolderAsync(
                SourcePath.Create(firstDir.FullName, firstDir.FullName), SettingsSnapshot.Default)).Value;

            var clangd = operations.GetOrCreateClangd(first, firstDir.FullName, null, null, null);
            var roslyn = operations.GetOrCreateRoslyn(first, firstDir.FullName, slnPath);

            clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"begin"}}"""));
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(true, false)));

            using var input = new BlockingReadStream();
            using var output = new MemoryStream();
            await using var transport = new LspTransport(input, output, (_, _) => { }, (_, _) => null);
            await roslyn.OpenProjectAsync(transport, CancellationToken.None);
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(true, true)));

            // Retiring only Cpp clears clangd while keeping Roslyn active.
            operations.RetireLanguageServer(SemanticLanguage.Cpp);
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(false, true)));

            // Late notification from retired clangd instance is ignored.
            clangd.Observe("$/progress", Parse("""{"token":"backgroundIndexProgress","value":{"kind":"begin"}}"""));
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(false, true)));

            // Switching workspace clears remaining Roslyn state and rejects stale notifications.
            _ = await operations.OpenFolderAsync(
                SourcePath.Create(secondDir.FullName, secondDir.FullName), SettingsSnapshot.Default);
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(false, false)));

            await roslyn.OpenProjectAsync(transport, CancellationToken.None);
            Assert.That(operations.CurrentSemanticActivity, Is.EqualTo(new SemanticActivitySnapshot(false, false)));
            Assert.That(snapshots, Is.EqualTo(new[]
            {
                new SemanticActivitySnapshot(true, false),
                new SemanticActivitySnapshot(true, true),
                new SemanticActivitySnapshot(false, true),
                new SemanticActivitySnapshot(false, false)
            }));
        }
        finally
        {
            firstDir.Delete(recursive: true);
            secondDir.Delete(recursive: true);
        }
    }

    [Test]
    public void MainWindowViewModelFormatsAllActivityStatesAndClearsOnStop() =>
        SingleThreadTestContext.Run(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("codeview-vm-act-");
            try
            {
                var settingsPath = Path.Combine(temp.FullName, "settings.json");
                var access = new SourceAccess();
                using var operations = new AppOperations(new(access), new AvaloniaEditDocumentAdapter(), new(access));
                var settings = new SettingsStore(new SettingsLocations(settingsPath, settingsPath));
                var vm = new MainWindowViewModel(operations, settings, async () => await Task.Yield());

                try
                {
                    await vm.InitializeAsync([]);
                    Assert.Multiple(() =>
                    {
                        Assert.That(vm.HasSemanticActivity, Is.False);
                        Assert.That(vm.SemanticActivityText, Is.EqualTo(""));
                        Assert.That(vm.SemanticActivityToolTip, Is.EqualTo(""));
                    });

                    vm.ApplySemanticActivity(new(true, false));
                    Assert.Multiple(() =>
                    {
                        Assert.That(vm.HasSemanticActivity, Is.True);
                        Assert.That(vm.SemanticActivityText, Is.EqualTo(UiStrings.StatusSemanticClangdIndexing));
                        Assert.That(vm.SemanticActivityToolTip, Is.EqualTo(UiStrings.StatusSemanticClangdIndexingToolTip));
                    });

                    vm.ApplySemanticActivity(new(false, true));
                    Assert.Multiple(() =>
                    {
                        Assert.That(vm.HasSemanticActivity, Is.True);
                        Assert.That(vm.SemanticActivityText, Is.EqualTo(UiStrings.StatusSemanticRoslynLoading));
                        Assert.That(vm.SemanticActivityToolTip, Is.EqualTo(UiStrings.StatusSemanticRoslynLoadingToolTip));
                    });

                    vm.ApplySemanticActivity(new(true, true));
                    Assert.Multiple(() =>
                    {
                        Assert.That(vm.HasSemanticActivity, Is.True);
                        Assert.That(vm.SemanticActivityText, Is.EqualTo(UiStrings.StatusSemanticBothActive));
                        Assert.That(vm.SemanticActivityToolTip, Does.Contain(UiStrings.StatusSemanticClangdIndexingToolTip));
                        Assert.That(vm.SemanticActivityToolTip, Does.Contain(UiStrings.StatusSemanticRoslynLoadingToolTip));
                    });
                }
                finally
                {
                    vm.Stop();
                    Assert.Multiple(() =>
                    {
                        Assert.That(vm.HasSemanticActivity, Is.False);
                        Assert.That(vm.SemanticActivityText, Is.EqualTo(""));
                    });
                    await vm.PendingWork;
                }
            }
            finally { temp.Delete(recursive: true); }
        });

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
