using System.Text;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Settings;

namespace CodeView.Tests.Settings;

public sealed class WorkspaceSessionTests
{
    private string _root = null!;
    private string _sessionsDir = null!;
    private string _workspaceDir = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "codeview-session-tests-" + Guid.NewGuid().ToString("N"));
        _sessionsDir = Path.Combine(_root, "sessions");
        _workspaceDir = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspaceDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private WorkspaceSessionSnapshot CreateSampleSnapshot(
        string? workspaceRoot = null,
        DateTimeOffset? savedAtUtc = null,
        IReadOnlyList<SessionTabSnapshot>? leftTabs = null,
        IReadOnlyList<SessionTabSnapshot>? rightTabs = null,
        int leftActive = 0,
        int rightActive = 0,
        bool isSplit = false,
        SessionPaneSide activePane = SessionPaneSide.Left,
        SessionSearchSnapshot? search = null,
        SessionGitSnapshot? git = null)
    {
        var root = workspaceRoot ?? _workspaceDir;
        var id = WorkspaceSessionStore.ComputeWorkspaceId(root);
        return new WorkspaceSessionSnapshot(
            WorkspaceSessionLimits.SchemaVersion,
            id,
            root,
            savedAtUtc ?? new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero),
            new SessionLayoutSnapshot(isSplit, activePane, 0.45),
            new SessionPaneSnapshot(leftActive, leftTabs ?? [new("src/Program.cs", EncodingChoice.Auto, 12, 5, 0, 120, null)]),
            new SessionPaneSnapshot(rightActive, rightTabs ?? []),
            new SessionUiSnapshot(true, 260, SessionRightSidebarPanel.Search, false, 320),
            search,
            git ?? SessionGitSnapshot.NonGit);
    }

    [Test]
    public void DefaultDirectoryPointsToOsAppDataSessions()
    {
        var defaultDir = WorkspaceSessionStore.GetDefaultDirectory();
        Assert.That(Path.IsPathFullyQualified(defaultDir), Is.True);
        Assert.That(Path.GetFileName(defaultDir), Is.EqualTo("sessions"));
        if (OperatingSystem.IsMacOS())
            Assert.That(defaultDir, Does.Contain(Path.Combine("Library", "Application Support", "codeView", "sessions")));
        else
            Assert.That(defaultDir, Does.Contain(Path.Combine("codeView", "sessions")));
    }

    [Test]
    public void ValidatorRoundTripsValidSnapshotAndOmitsDefaults()
    {
        var snapshot = CreateSampleSnapshot(
            leftTabs:
            [
                new("src/a.cs", EncodingChoice.Auto, 10, 3, 12.5, 240.0, null),
                new("docs/readme.md", EncodingChoice.Utf8, 1, 1, 0, 0, true)
            ],
            search: new("TabManager", true, false, false),
            git: new(true, "main", "0123456789abcdef0123456789abcdef01234567", "0123456", false));

        var ok = WorkspaceSessionValidator.SerializeSessionWithLimit(snapshot, out var bytes, out var hash, out _);
        Assert.That(ok, Is.True);
        var json = Encoding.UTF8.GetString(bytes);
        Assert.That(json, Does.Not.Contain("\"encoding\": \"Auto\""));
        Assert.That(json, Does.Contain("\"encoding\": \"Utf8\""));
        Assert.That(json, Does.Not.Contain("\"markdownPreview\": null"));
        Assert.That(json, Does.Not.Contain("fileStamp"));

        var withBom = new byte[] { 0xef, 0xbb, 0xbf }.Concat(bytes).ToArray();
        var loaded = WorkspaceSessionValidator.ValidateSession(withBom, snapshot.WorkspaceId);
        Assert.That(loaded.Status, Is.EqualTo(SessionLoadStatus.Loaded));
        Assert.That(loaded.LoadedHash, Is.EqualTo(hash));
        Assert.That(loaded.Snapshot!.LeftPane.Tabs, Has.Count.EqualTo(2));
        Assert.That(loaded.Snapshot.LeftPane.Tabs[1].MarkdownPreview, Is.True);
        Assert.That(loaded.Snapshot.Git.HeadHash, Is.EqualTo("0123456789abcdef0123456789abcdef01234567"));
        Assert.That(loaded.Snapshot.Search!.Query, Is.EqualTo("TabManager"));
    }

    [Test]
    public void ValidatorIgnoresUnknownPropertiesAndClampsRanges()
    {
        var id = WorkspaceSessionStore.ComputeWorkspaceId(_workspaceDir);
        var json = $$"""
        {
          "schemaVersion": 1,
          "workspaceId": "{{id}}",
          "workspaceRoot": {{System.Text.Json.JsonSerializer.Serialize(_workspaceDir)}},
          "savedAtUtc": "2026-12-28T07:00:00Z",
          "futureField": { "nested": 123 },
          "layout": { "isSplit": true, "activePane": "right", "splitRatio": 0.99 },
          "panes": {
            "left": {
              "activeTabIndex": 99,
              "tabs": [
                { "relativePath": "a.cs", "caretLine": -5, "caretColumn": 0, "horizontalOffset": -10, "verticalOffset": -1 }
              ]
            }
          },
          "ui": { "isFileTreeVisible": false, "fileTreeWidth": 99999, "rightSidebarPanel": "unknown", "isTrailVisible": true, "rightSidebarWidth": 5 }
        }
        """;

        var result = WorkspaceSessionValidator.ValidateSession(Encoding.UTF8.GetBytes(json), id);
        Assert.That(result.Status, Is.EqualTo(SessionLoadStatus.Loaded));
        var snap = result.Snapshot!;
        Assert.That(snap.Layout.SplitRatio, Is.EqualTo(WorkspaceSessionLimits.SplitRatioMax));
        Assert.That(snap.Layout.IsSplit, Is.False); // right pane empty -> normalized to single pane
        Assert.That(snap.Layout.ActivePane, Is.EqualTo(SessionPaneSide.Left));
        Assert.That(snap.LeftPane.ActiveTabIndex, Is.EqualTo(0));
        Assert.That(snap.LeftPane.Tabs[0].CaretLine, Is.EqualTo(1));
        Assert.That(snap.LeftPane.Tabs[0].CaretColumn, Is.EqualTo(1));
        Assert.That(snap.LeftPane.Tabs[0].HorizontalOffset, Is.EqualTo(0));
        Assert.That(snap.LeftPane.Tabs[0].VerticalOffset, Is.EqualTo(0));
        Assert.That(snap.Ui.FileTreeWidth, Is.EqualTo(WorkspaceSessionLimits.MaxPanelWidth));
        Assert.That(snap.Ui.RightSidebarWidth, Is.EqualTo(WorkspaceSessionLimits.MinPanelWidth));
        Assert.That(snap.Ui.RightSidebarPanel, Is.EqualTo(SessionRightSidebarPanel.None));
    }

    [Test]
    public void ValidatorRejectsInvalidVersionDuplicatesOversizeAndDepth()
    {
        var id = WorkspaceSessionStore.ComputeWorkspaceId(_workspaceDir);
        var rootJson = System.Text.Json.JsonSerializer.Serialize(_workspaceDir);

        var wrongVersion = $$"""{"schemaVersion":2,"workspaceId":"{{id}}","workspaceRoot":{{rootJson}},"savedAtUtc":"2026-12-28T07:00:00Z"}""";
        Assert.That(WorkspaceSessionValidator.ValidateSession(Encoding.UTF8.GetBytes(wrongVersion), id).Status,
            Is.EqualTo(SessionLoadStatus.UnsupportedVersion));

        var wrongId = $$"""{"schemaVersion":1,"workspaceId":"{{new string('A', 64)}}","workspaceRoot":{{rootJson}},"savedAtUtc":"2026-12-28T07:00:00Z"}""";
        Assert.That(WorkspaceSessionValidator.ValidateSession(Encoding.UTF8.GetBytes(wrongId), id).Status,
            Is.EqualTo(SessionLoadStatus.Corrupt));

        var dup = $$"""{"schemaVersion":1,"schemaVersion":1,"workspaceId":"{{id}}","workspaceRoot":{{rootJson}},"savedAtUtc":"2026-12-28T07:00:00Z"}""";
        Assert.That(WorkspaceSessionValidator.ValidateSession(Encoding.UTF8.GetBytes(dup), id).Status,
            Is.EqualTo(SessionLoadStatus.Corrupt));

        var exact = Encoding.UTF8.GetBytes(
            $$"""{"schemaVersion":1,"workspaceId":"{{id}}","workspaceRoot":{{rootJson}},"savedAtUtc":"2026-12-28T07:00:00Z"}""");
        var padded = exact.Concat(Enumerable.Repeat((byte)' ', WorkspaceSessionLimits.MaxSessionBytes - exact.Length)).ToArray();
        Assert.That(WorkspaceSessionValidator.ValidateSession(padded, id).Status, Is.EqualTo(SessionLoadStatus.Loaded));
        Assert.That(WorkspaceSessionValidator.ValidateSession(padded.Concat([(byte)' ']).ToArray(), id).Status,
            Is.EqualTo(SessionLoadStatus.TooLarge));

        var tooDeep = "{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":{\"i\":1}}}}}}}}}";
        Assert.That(WorkspaceSessionValidator.ValidateSession(Encoding.UTF8.GetBytes(tooDeep), id).Status,
            Is.EqualTo(SessionLoadStatus.Corrupt));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("/etc/passwd")]
    [TestCase("a/../b.cs")]
    [TestCase("../b.cs")]
    [TestCase("./b.cs")]
    [TestCase("a//b.cs")]
    [TestCase("a\\b.cs")]
    [TestCase("C:/b.cs")]
    [TestCase("//server/share/b.cs")]
    [TestCase("a\0b.cs")]
    [TestCase("a\nb.cs")]
    public void RelativePathValidationRejectsUnsafePaths(string path)
    {
        Assert.That(WorkspaceSessionValidator.IsValidRelativePath(path), Is.False);
    }

    [Test]
    public void RelativePathValidationAcceptsNormalPathsAndRejectsLoneSurrogate()
    {
        Assert.That(WorkspaceSessionValidator.IsValidRelativePath("src/codeView/Program.cs"), Is.True);
        Assert.That(WorkspaceSessionValidator.IsValidRelativePath("docs/日本語.md"), Is.True);
        Assert.That(WorkspaceSessionValidator.IsValidRelativePath("a\ud800b.cs"), Is.False);
        Assert.That(WorkspaceSessionValidator.IsValidRelativePath(new string('a', WorkspaceSessionLimits.MaxRelativePathChars + 1)), Is.False);
    }

    [Test]
    public void SerializerTrimsTabsAbove64PreservingActiveTabsAndTruncatesQuery()
    {
        var leftTabs = Enumerable.Range(0, 40)
            .Select(i => new SessionTabSnapshot($"left/{i}.cs", EncodingChoice.Auto, 1, 1, 0, 0, null))
            .ToArray();
        var rightTabs = Enumerable.Range(0, 35)
            .Select(i => new SessionTabSnapshot($"right/{i}.cs", EncodingChoice.Auto, 1, 1, 0, 0, null))
            .ToArray();

        var snap = CreateSampleSnapshot(
            leftTabs: leftTabs,
            rightTabs: rightTabs,
            leftActive: 39,
            rightActive: 34,
            isSplit: true,
            activePane: SessionPaneSide.Right,
            search: new(new string('x', WorkspaceSessionLimits.MaxSearchQueryChars + 20), false, false, false));

        var ok = WorkspaceSessionValidator.SerializeSessionWithLimit(snap, out _, out _, out var normalized);
        Assert.That(ok, Is.True);
        Assert.That(normalized.LeftPane.Tabs.Count + normalized.RightPane.Tabs.Count, Is.EqualTo(WorkspaceSessionLimits.MaxTabsPerWorkspace));
        Assert.That(normalized.LeftPane.Tabs[normalized.LeftPane.ActiveTabIndex].RelativePath, Is.EqualTo("left/39.cs"));
        Assert.That(normalized.RightPane.Tabs[normalized.RightPane.ActiveTabIndex].RelativePath, Is.EqualTo("right/34.cs"));
        Assert.That(normalized.Search!.Query.Length, Is.EqualTo(WorkspaceSessionLimits.MaxSearchQueryChars));
    }

    [Test]
    public void SerializerShrinksOversizedSessionBelow256KiB()
    {
        var longSegment = new string('a', 180);
        var tabs = Enumerable.Range(0, 64)
            .Select(i => new SessionTabSnapshot($"{longSegment}/{string.Join('/', Enumerable.Repeat(longSegment, 22))}/{i}.cs", EncodingChoice.Auto, 1, 1, 0, 0, null))
            .ToArray();
        var snap = CreateSampleSnapshot(leftTabs: tabs, leftActive: 0, search: new("abc", true, true, true));

        var ok = WorkspaceSessionValidator.SerializeSessionWithLimit(snap, out var bytes, out _, out var normalized);
        Assert.That(ok, Is.True);
        Assert.That(bytes.Length, Is.LessThanOrEqualTo(WorkspaceSessionLimits.MaxSessionBytes));
        Assert.That(normalized.Search, Is.Null);
        Assert.That(normalized.LeftPane.Tabs[normalized.LeftPane.ActiveTabIndex].RelativePath, Is.EqualTo(tabs[0].RelativePath));
    }

    [Test]
    public async Task StoreSavesLoadsDeletesAndMaintainsLastSession()
    {
        var store = new WorkspaceSessionStore(_sessionsDir);
        var wsA = Path.Combine(_root, "wsA");
        var wsB = Path.Combine(_root, "wsB");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var t0 = new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(10);

        var hashA = await store.SaveAsync(CreateSampleSnapshot(wsA, t0), [], CancellationToken.None);
        Assert.That(hashA, Is.Not.Null.And.Not.Empty);
        var hashB = await store.SaveAsync(CreateSampleSnapshot(wsB, t1), [], CancellationToken.None);
        Assert.That(hashB, Is.Not.Null.And.Not.Empty);

        var last = await store.LoadLastSessionAsync(CancellationToken.None);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.WorkspaceId, Is.EqualTo(WorkspaceSessionStore.ComputeWorkspaceId(wsB)));

        // Delete B -> last-session falls back to A
        await store.DeleteAsync(wsB, CancellationToken.None);
        var lastAfterDelete = await store.LoadLastSessionAsync(CancellationToken.None);
        Assert.That(lastAfterDelete, Is.Not.Null);
        Assert.That(lastAfterDelete!.WorkspaceId, Is.EqualTo(WorkspaceSessionStore.ComputeWorkspaceId(wsA)));

        // Saving empty tabs deletes A -> last-session removed
        var emptyHash = await store.SaveAsync(CreateSampleSnapshot(wsA, t1.AddMinutes(5), leftTabs: []), [], CancellationToken.None);
        Assert.That(emptyHash, Is.Null);
        Assert.That((await store.LoadAsync(wsA, CancellationToken.None)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
        Assert.That(await store.LoadLastSessionAsync(CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task StorePrunesBeyond32WorkspacesByLruAndCleansMissingDirectories()
    {
        var store = new WorkspaceSessionStore(_sessionsDir);
        var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var dirs = new List<string>();
        for (var i = 0; i < 35; i++)
        {
            var dir = Path.Combine(_root, $"ws-{i:D2}");
            Directory.CreateDirectory(dir);
            dirs.Add(dir);
            await store.SaveAsync(CreateSampleSnapshot(dir, baseTime.AddMinutes(i)), [], CancellationToken.None);
        }

        var sessionFiles = Directory.GetFiles(_sessionsDir, "*.json")
            .Where(f => !string.Equals(Path.GetFileName(f), "last-session.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.That(sessionFiles.Length, Is.EqualTo(WorkspaceSessionLimits.MaxWorkspaces));
        Assert.That((await store.LoadAsync(dirs[0], CancellationToken.None)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
        Assert.That((await store.LoadAsync(dirs[2], CancellationToken.None)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
        Assert.That((await store.LoadAsync(dirs[34], CancellationToken.None)).Status, Is.EqualTo(SessionLoadStatus.Loaded));

        // Remove newest workspace directory -> LoadLastSessionAsync cleans it up and returns null
        Directory.Delete(dirs[34], recursive: true);
        var last = await store.LoadLastSessionAsync(CancellationToken.None);
        Assert.That(last, Is.Null);
        Assert.That((await store.LoadAsync(dirs[34], CancellationToken.None)).Status, Is.EqualTo(SessionLoadStatus.NotFound));
    }

    [Test]
    public async Task StoreRejectsWorkspaceCollisionAndHandlesLockContention()
    {
        var insideDir = Path.Combine(_workspaceDir, "sessions");
        var collidingStore = new WorkspaceSessionStore(insideDir);
        var hash = await collidingStore.SaveAsync(CreateSampleSnapshot(_workspaceDir), [], CancellationToken.None);
        Assert.That(hash, Is.Null);
        Assert.That(Directory.Exists(insideDir), Is.False);

        Directory.CreateDirectory(_sessionsDir);
        var lockPath = Path.Combine(_sessionsDir, ".sessions.lock");
        var store = new WorkspaceSessionStore(_sessionsDir);
        await using (var heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = await store.SaveAsync(CreateSampleSnapshot(_workspaceDir), [], CancellationToken.None);
            Assert.That(blocked, Is.Null);
        }
    }

    [Test]
    public async Task ValidateTabsSkipsMissingDirectoriesDuplicatesAndOutsidePaths()
    {
        var existingA = Path.Combine(_workspaceDir, "a.cs");
        var existingB = Path.Combine(_workspaceDir, "b.cs");
        var subDir = Path.Combine(_workspaceDir, "subdir");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(existingA, "class A {}");
        await File.WriteAllTextAsync(existingB, "class B {}");

        var store = new WorkspaceSessionStore(_sessionsDir);
        var snap = CreateSampleSnapshot(
            leftTabs:
            [
                new("a.cs", EncodingChoice.Auto, 1, 1, 0, 0, null),
                new("a.cs", EncodingChoice.Auto, 2, 1, 0, 0, null), // duplicate in left
                new("missing.cs", EncodingChoice.Auto, 1, 1, 0, 0, null),
                new("subdir", EncodingChoice.Auto, 1, 1, 0, 0, null),
                new("../escape.cs", EncodingChoice.Auto, 1, 1, 0, 0, null),
                new("b.cs", EncodingChoice.Auto, 3, 2, 0, 0, null)
            ],
            leftActive: 5,
            rightTabs:
            [
                new("a.cs", EncodingChoice.Auto, 4, 1, 0, 0, null) // allowed across panes
            ],
            isSplit: true);

        var result = await store.ValidateTabsForRestoreAsync(_workspaceDir, snap, CancellationToken.None);
        Assert.That(result.LeftTabs.Select(t => t.Tab.RelativePath), Is.EqualTo(new[] { "a.cs", "b.cs" }));
        Assert.That(result.LeftActiveIndex, Is.EqualTo(1));
        Assert.That(result.RightTabs.Select(t => t.Tab.RelativePath), Is.EqualTo(new[] { "a.cs" }));
        Assert.That(result.Skipped.Select(s => s.Reason), Is.EquivalentTo(new[]
        {
            SessionSkipReason.DuplicateInPane,
            SessionSkipReason.NotFound,
            SessionSkipReason.NotRegularFile,
            SessionSkipReason.InvalidPath
        }));
    }
}
