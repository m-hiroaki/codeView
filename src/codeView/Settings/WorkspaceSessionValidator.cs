using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Settings;

internal static class WorkspaceSessionValidator
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xef, 0xbb, 0xbf];

    public static bool IsValidRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;
        if (relativePath.Length > WorkspaceSessionLimits.MaxRelativePathChars)
            return false;
        if (relativePath.Contains('\0') || relativePath.Contains('\\'))
            return false;
        if (relativePath.StartsWith('/'))
            return false;
        if (relativePath.Length >= 2 && char.IsAsciiLetter(relativePath[0]) && relativePath[1] == ':')
            return false;

        for (var i = 0; i < relativePath.Length; i++)
        {
            var ch = relativePath[i];
            if (char.IsControl(ch))
                return false;
            if (!char.IsSurrogate(ch))
                continue;
            if (!char.IsSurrogatePair(relativePath, i))
                return false;
            i++;
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;
        }
        return true;
    }

    public static bool TryNormalizeRelativePath(string workspaceRoot, string fullPath, out string relativePath)
    {
        relativePath = "";
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(fullPath))
            return false;
        if (!Path.IsPathFullyQualified(workspaceRoot) || !Path.IsPathFullyQualified(fullPath))
            return false;

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var normalizedPath = Path.GetFullPath(fullPath);
        var rel = Path.GetRelativePath(normalizedRoot, normalizedPath);
        if (Path.IsPathRooted(rel) || rel == "." || rel == ".."
            || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        var slashRel = rel.Replace('\\', '/');
        if (!IsValidRelativePath(slashRel))
            return false;

        relativePath = slashRel;
        return true;
    }

    public static bool IsValidWorkspaceId(string? id)
    {
        if (id is not { Length: 64 })
            return false;
        foreach (var ch in id)
        {
            var isHex = ch is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');
            if (!isHex)
                return false;
        }
        return true;
    }

    public static SessionLoadResult ValidateSession(ReadOnlyMemory<byte> utf8, string expectedWorkspaceId)
    {
        if (utf8.Length > WorkspaceSessionLimits.MaxSessionBytes)
            return new(SessionLoadStatus.TooLarge, null, null, "Session file exceeds 256 KiB limit.");

        if (utf8.Span.StartsWith(Utf8Bom))
            utf8 = utf8[3..];

        try
        {
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                MaxDepth = WorkspaceSessionLimits.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Corrupt("Root is not an object.");
            if (HasDuplicateProperties(root))
                return Corrupt("Duplicate properties in root object.");

            if (!root.TryGetProperty("schemaVersion", out var versionProp)
                || versionProp.ValueKind != JsonValueKind.Number
                || !versionProp.TryGetInt32(out var version))
            {
                return Corrupt("Missing or invalid schemaVersion.");
            }
            if (version != WorkspaceSessionLimits.SchemaVersion)
                return new(SessionLoadStatus.UnsupportedVersion, null, null, $"Unsupported schemaVersion: {version}.");

            if (!TryReadRequiredString(root, "workspaceId", out var workspaceId)
                || !IsValidWorkspaceId(workspaceId)
                || !string.Equals(workspaceId, expectedWorkspaceId, StringComparison.OrdinalIgnoreCase))
            {
                return Corrupt("Invalid or mismatched workspaceId.");
            }

            if (!TryReadRequiredString(root, "workspaceRoot", out var workspaceRoot)
                || workspaceRoot.Contains('\0')
                || !Path.IsPathFullyQualified(workspaceRoot))
            {
                return Corrupt("Invalid workspaceRoot.");
            }

            if (!root.TryGetProperty("savedAtUtc", out var savedAtProp)
                || savedAtProp.ValueKind != JsonValueKind.String
                || !savedAtProp.TryGetDateTimeOffset(out var savedAtUtc))
            {
                return Corrupt("Invalid savedAtUtc.");
            }

            var layout = SessionLayoutSnapshot.Default;
            if (root.TryGetProperty("layout", out var layoutElem))
            {
                if (layoutElem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(layoutElem))
                    return Corrupt("Invalid layout object.");
                var isSplit = ReadOptionalBool(layoutElem, "isSplit", false, out var ok);
                if (!ok) return Corrupt("Invalid layout.isSplit.");
                var activePane = ReadOptionalPaneSide(layoutElem, "activePane");
                var splitRatio = ReadClampedDouble(layoutElem, "splitRatio",
                    WorkspaceSessionLimits.DefaultSplitRatio,
                    WorkspaceSessionLimits.SplitRatioMin,
                    WorkspaceSessionLimits.SplitRatioMax);
                layout = new(isSplit, activePane, splitRatio);
            }

            var leftPane = SessionPaneSnapshot.Empty;
            var rightPane = SessionPaneSnapshot.Empty;
            if (root.TryGetProperty("panes", out var panesElem))
            {
                if (panesElem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(panesElem))
                    return Corrupt("Invalid panes object.");
                if (panesElem.TryGetProperty("left", out var leftElem))
                {
                    if (!TryReadPane(leftElem, out leftPane))
                        return Corrupt("Invalid panes.left.");
                }
                if (panesElem.TryGetProperty("right", out var rightElem))
                {
                    if (!TryReadPane(rightElem, out rightPane))
                        return Corrupt("Invalid panes.right.");
                }
            }

            (leftPane, rightPane, layout) = NormalizeTabBudgetAndLayout(leftPane, rightPane, layout);

            var ui = SessionUiSnapshot.Default;
            if (root.TryGetProperty("ui", out var uiElem))
            {
                if (uiElem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(uiElem))
                    return Corrupt("Invalid ui object.");
                var treeVisible = ReadOptionalBool(uiElem, "isFileTreeVisible", true, out var ok1);
                var trailVisible = ReadOptionalBool(uiElem, "isTrailVisible", false, out var ok2);
                if (!ok1 || !ok2) return Corrupt("Invalid ui boolean property.");
                var treeWidth = ReadClampedDouble(uiElem, "fileTreeWidth",
                    WorkspaceSessionLimits.DefaultFileTreeWidth,
                    WorkspaceSessionLimits.MinPanelWidth,
                    WorkspaceSessionLimits.MaxPanelWidth);
                var sidebarWidth = ReadClampedDouble(uiElem, "rightSidebarWidth",
                    WorkspaceSessionLimits.DefaultRightSidebarWidth,
                    WorkspaceSessionLimits.MinPanelWidth,
                    WorkspaceSessionLimits.MaxPanelWidth);
                var panel = ReadOptionalSidebarPanel(uiElem, "rightSidebarPanel");
                ui = new(treeVisible, treeWidth, panel, trailVisible, sidebarWidth);
            }

            SessionSearchSnapshot? search = null;
            if (root.TryGetProperty("search", out var searchElem) && searchElem.ValueKind != JsonValueKind.Null)
            {
                search = TryReadSearch(searchElem);
            }

            var git = SessionGitSnapshot.NonGit;
            if (root.TryGetProperty("git", out var gitElem) && gitElem.ValueKind != JsonValueKind.Null)
            {
                if (gitElem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(gitElem))
                    return Corrupt("Invalid git object.");
                git = ReadGit(gitElem);
            }

            var snapshot = new WorkspaceSessionSnapshot(
                WorkspaceSessionLimits.SchemaVersion,
                workspaceId.ToUpperInvariant(),
                workspaceRoot,
                savedAtUtc.ToUniversalTime(),
                layout,
                leftPane,
                rightPane,
                ui,
                search,
                git);

            var hash = ComputeContentHash(snapshot);
            return new(SessionLoadStatus.Loaded, snapshot, hash, null);
        }
        catch (JsonException error)
        {
            return Corrupt(error.Message);
        }
        catch (InvalidOperationException error)
        {
            return Corrupt(error.Message);
        }
    }

    public static LastSessionSummary? ValidateLastSession(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > WorkspaceSessionLimits.MaxLastSessionBytes)
            return null;
        if (utf8.Span.StartsWith(Utf8Bom))
            utf8 = utf8[3..];

        try
        {
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                MaxDepth = WorkspaceSessionLimits.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root))
                return null;
            if (!root.TryGetProperty("schemaVersion", out var versionProp)
                || versionProp.ValueKind != JsonValueKind.Number
                || !versionProp.TryGetInt32(out var version)
                || version != WorkspaceSessionLimits.SchemaVersion)
            {
                return null;
            }
            if (!TryReadRequiredString(root, "workspaceId", out var workspaceId)
                || !IsValidWorkspaceId(workspaceId))
            {
                return null;
            }
            if (!TryReadRequiredString(root, "workspaceRoot", out var workspaceRoot)
                || workspaceRoot.Contains('\0')
                || !Path.IsPathFullyQualified(workspaceRoot))
            {
                return null;
            }
            if (!root.TryGetProperty("savedAtUtc", out var savedAtProp)
                || savedAtProp.ValueKind != JsonValueKind.String
                || !savedAtProp.TryGetDateTimeOffset(out var savedAtUtc))
            {
                return null;
            }
            if (!root.TryGetProperty("tabCount", out var tabCountProp)
                || tabCountProp.ValueKind != JsonValueKind.Number
                || !tabCountProp.TryGetInt32(out var tabCount)
                || tabCount < 1)
            {
                return null;
            }
            var isSplit = ReadOptionalBool(root, "isSplit", false, out var ok);
            if (!ok)
                return null;

            return new(
                WorkspaceSessionLimits.SchemaVersion,
                workspaceId.ToUpperInvariant(),
                workspaceRoot,
                savedAtUtc.ToUniversalTime(),
                Math.Min(tabCount, WorkspaceSessionLimits.MaxTabsPerWorkspace),
                isSplit);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool SerializeSessionWithLimit(
        WorkspaceSessionSnapshot snapshot,
        out byte[] utf8Bytes,
        out string contentHash,
        out WorkspaceSessionSnapshot normalizedSnapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var (left, right, layout) = NormalizeTabBudgetAndLayout(snapshot.LeftPane, snapshot.RightPane, snapshot.Layout);
        var search = NormalizeSearch(snapshot.Search);
        var ui = NormalizeUi(snapshot.Ui);
        var current = snapshot with
        {
            SchemaVersion = WorkspaceSessionLimits.SchemaVersion,
            WorkspaceId = snapshot.WorkspaceId.ToUpperInvariant(),
            SavedAtUtc = snapshot.SavedAtUtc.ToUniversalTime(),
            Layout = layout,
            LeftPane = left,
            RightPane = right,
            Ui = ui,
            Search = search
        };

        var bytes = SerializeSession(current, includeSavedAt: true);
        if (bytes.Length > WorkspaceSessionLimits.MaxSessionBytes && current.Search is not null)
        {
            current = current with { Search = null };
            bytes = SerializeSession(current, includeSavedAt: true);
        }

        while (bytes.Length > WorkspaceSessionLimits.MaxSessionBytes
            && (current.LeftPane.Tabs.Count + current.RightPane.Tabs.Count) > 1)
        {
            if (!TryDropTailInactiveTab(current, out current))
                break;
            bytes = SerializeSession(current, includeSavedAt: true);
        }

        if (bytes.Length > WorkspaceSessionLimits.MaxSessionBytes)
        {
            utf8Bytes = [];
            contentHash = "";
            normalizedSnapshot = current;
            return false;
        }

        utf8Bytes = bytes;
        contentHash = ComputeContentHash(current);
        normalizedSnapshot = current;
        return true;
    }

    public static string ComputeContentHash(WorkspaceSessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var normalizedBytes = SerializeSession(snapshot, includeSavedAt: false);
        return Convert.ToHexString(SHA256.HashData(normalizedBytes));
    }

    public static byte[] SerializeLastSession(LastSessionSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", WorkspaceSessionLimits.SchemaVersion);
            writer.WriteString("workspaceId", summary.WorkspaceId.ToUpperInvariant());
            writer.WriteString("workspaceRoot", summary.WorkspaceRoot);
            writer.WriteString("savedAtUtc", summary.SavedAtUtc.ToUniversalTime());
            writer.WriteNumber("tabCount", summary.TabCount);
            writer.WriteBoolean("isSplit", summary.IsSplit);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    internal static (SessionPaneSnapshot Left, SessionPaneSnapshot Right, SessionLayoutSnapshot Layout)
        NormalizeTabBudgetAndLayout(SessionPaneSnapshot left, SessionPaneSnapshot right, SessionLayoutSnapshot layout)
    {
        var leftActive = left.Tabs.Count == 0 ? 0 : Math.Clamp(left.ActiveTabIndex, 0, left.Tabs.Count - 1);
        var rightActive = right.Tabs.Count == 0 ? 0 : Math.Clamp(right.ActiveTabIndex, 0, right.Tabs.Count - 1);
        var splitRatio = double.IsFinite(layout.SplitRatio)
            ? Math.Clamp(layout.SplitRatio, WorkspaceSessionLimits.SplitRatioMin, WorkspaceSessionLimits.SplitRatioMax)
            : WorkspaceSessionLimits.DefaultSplitRatio;

        var total = left.Tabs.Count + right.Tabs.Count;
        if (total > WorkspaceSessionLimits.MaxTabsPerWorkspace)
        {
            var keepLeft = new bool[left.Tabs.Count];
            var keepRight = new bool[right.Tabs.Count];
            var kept = 0;

            void TryKeep(bool isLeft, int index)
            {
                if (kept >= WorkspaceSessionLimits.MaxTabsPerWorkspace) return;
                var flags = isLeft ? keepLeft : keepRight;
                if (index < 0 || index >= flags.Length || flags[index]) return;
                flags[index] = true;
                kept++;
            }

            // 1. Active pane's active tab, 2. Inactive pane's active tab
            if (layout.ActivePane == SessionPaneSide.Right && right.Tabs.Count > 0)
            {
                TryKeep(false, rightActive);
                TryKeep(true, leftActive);
            }
            else
            {
                TryKeep(true, leftActive);
                TryKeep(false, rightActive);
            }

            // 3. Alternate from start of left and right panes preserving relative order
            var maxLen = Math.Max(left.Tabs.Count, right.Tabs.Count);
            for (var i = 0; i < maxLen && kept < WorkspaceSessionLimits.MaxTabsPerWorkspace; i++)
            {
                if (i < left.Tabs.Count) TryKeep(true, i);
                if (i < right.Tabs.Count) TryKeep(false, i);
            }

            left = FilterPane(left, keepLeft, leftActive);
            right = FilterPane(right, keepRight, rightActive);
        }
        else
        {
            left = left with { ActiveTabIndex = leftActive };
            right = right with { ActiveTabIndex = rightActive };
        }

        var isSplit = layout.IsSplit && right.Tabs.Count > 0;
        var activePane = isSplit ? layout.ActivePane : SessionPaneSide.Left;
        return (left, right, new SessionLayoutSnapshot(isSplit, activePane, splitRatio));
    }

    private static SessionPaneSnapshot FilterPane(SessionPaneSnapshot pane, bool[] keep, int activeIndex)
    {
        var keptTabs = new List<SessionTabSnapshot>();
        var newActive = 0;
        for (var i = 0; i < pane.Tabs.Count; i++)
        {
            if (!keep[i]) continue;
            if (i == activeIndex) newActive = keptTabs.Count;
            keptTabs.Add(pane.Tabs[i]);
        }
        return new(keptTabs.Count == 0 ? 0 : Math.Clamp(newActive, 0, keptTabs.Count - 1), keptTabs);
    }

    private static bool TryDropTailInactiveTab(WorkspaceSessionSnapshot snapshot, out WorkspaceSessionSnapshot reduced)
    {
        // Drop from the tail of the inactive pane first (skipping its active tab), then active pane.
        var rightFirst = snapshot.Layout.ActivePane == SessionPaneSide.Left;
        if (rightFirst)
        {
            if (TryDropLastInactive(snapshot.RightPane, out var nextRight))
            {
                var (left, right, layout) = NormalizeTabBudgetAndLayout(snapshot.LeftPane, nextRight, snapshot.Layout);
                reduced = snapshot with { LeftPane = left, RightPane = right, Layout = layout };
                return true;
            }
            if (TryDropLastInactive(snapshot.LeftPane, out var nextLeft))
            {
                var (left, right, layout) = NormalizeTabBudgetAndLayout(nextLeft, snapshot.RightPane, snapshot.Layout);
                reduced = snapshot with { LeftPane = left, RightPane = right, Layout = layout };
                return true;
            }
        }
        else
        {
            if (TryDropLastInactive(snapshot.LeftPane, out var nextLeft))
            {
                var (left, right, layout) = NormalizeTabBudgetAndLayout(nextLeft, snapshot.RightPane, snapshot.Layout);
                reduced = snapshot with { LeftPane = left, RightPane = right, Layout = layout };
                return true;
            }
            if (TryDropLastInactive(snapshot.RightPane, out var nextRight))
            {
                var (left, right, layout) = NormalizeTabBudgetAndLayout(snapshot.LeftPane, nextRight, snapshot.Layout);
                reduced = snapshot with { LeftPane = left, RightPane = right, Layout = layout };
                return true;
            }
        }
        reduced = snapshot;
        return false;
    }

    private static bool TryDropLastInactive(SessionPaneSnapshot pane, out SessionPaneSnapshot reduced)
    {
        for (var i = pane.Tabs.Count - 1; i >= 0; i--)
        {
            if (i == pane.ActiveTabIndex) continue;
            var list = new List<SessionTabSnapshot>(pane.Tabs.Count - 1);
            for (var j = 0; j < pane.Tabs.Count; j++)
            {
                if (j != i) list.Add(pane.Tabs[j]);
            }
            var newActive = i < pane.ActiveTabIndex ? pane.ActiveTabIndex - 1 : pane.ActiveTabIndex;
            reduced = new(list.Count == 0 ? 0 : Math.Clamp(newActive, 0, list.Count - 1), list);
            return true;
        }
        reduced = pane;
        return false;
    }

    private static byte[] SerializeSession(WorkspaceSessionSnapshot snapshot, bool includeSavedAt)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = includeSavedAt }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", WorkspaceSessionLimits.SchemaVersion);
            writer.WriteString("workspaceId", snapshot.WorkspaceId.ToUpperInvariant());
            writer.WriteString("workspaceRoot", snapshot.WorkspaceRoot);
            if (includeSavedAt)
                writer.WriteString("savedAtUtc", snapshot.SavedAtUtc.ToUniversalTime());

            writer.WriteStartObject("layout");
            writer.WriteBoolean("isSplit", snapshot.Layout.IsSplit);
            writer.WriteString("activePane", snapshot.Layout.ActivePane == SessionPaneSide.Right ? "right" : "left");
            writer.WriteNumber("splitRatio", snapshot.Layout.SplitRatio);
            writer.WriteEndObject();

            writer.WriteStartObject("panes");
            writer.WritePropertyName("left");
            WritePane(writer, snapshot.LeftPane);
            if (snapshot.RightPane.Tabs.Count > 0)
            {
                writer.WritePropertyName("right");
                WritePane(writer, snapshot.RightPane);
            }
            writer.WriteEndObject();

            writer.WriteStartObject("ui");
            writer.WriteBoolean("isFileTreeVisible", snapshot.Ui.IsFileTreeVisible);
            writer.WriteNumber("fileTreeWidth", snapshot.Ui.FileTreeWidth);
            writer.WriteString("rightSidebarPanel", FormatSidebarPanel(snapshot.Ui.RightSidebarPanel));
            writer.WriteBoolean("isTrailVisible", snapshot.Ui.IsTrailVisible);
            writer.WriteNumber("rightSidebarWidth", snapshot.Ui.RightSidebarWidth);
            writer.WriteEndObject();

            if (snapshot.Search is { } search
                && (search.Query.Length > 0 || search.MatchCase || search.WholeWord || search.UseRegex))
            {
                writer.WriteStartObject("search");
                writer.WriteString("query", search.Query);
                writer.WriteBoolean("matchCase", search.MatchCase);
                writer.WriteBoolean("wholeWord", search.WholeWord);
                writer.WriteBoolean("useRegex", search.UseRegex);
                writer.WriteEndObject();
            }

            writer.WriteStartObject("git");
            writer.WriteBoolean("isGitRepository", snapshot.Git.IsGitRepository);
            if (snapshot.Git.BranchName is { } branch) writer.WriteString("branchName", branch);
            if (snapshot.Git.HeadHash is { } hash) writer.WriteString("headHash", hash);
            if (snapshot.Git.HeadShortHash is { } shortHash) writer.WriteString("headShortHash", shortHash);
            writer.WriteBoolean("isDetachedHead", snapshot.Git.IsDetachedHead);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static void WritePane(Utf8JsonWriter writer, SessionPaneSnapshot pane)
    {
        writer.WriteStartObject();
        writer.WriteNumber("activeTabIndex", pane.ActiveTabIndex);
        writer.WriteStartArray("tabs");
        foreach (var tab in pane.Tabs)
        {
            writer.WriteStartObject();
            writer.WriteString("relativePath", tab.RelativePath);
            if (tab.Encoding != EncodingChoice.Auto)
                writer.WriteString("encoding", tab.Encoding.ToString());
            writer.WriteNumber("caretLine", Math.Max(1, tab.CaretLine));
            writer.WriteNumber("caretColumn", Math.Max(1, tab.CaretColumn));
            writer.WriteNumber("horizontalOffset", double.IsFinite(tab.HorizontalOffset) ? Math.Max(0, tab.HorizontalOffset) : 0);
            writer.WriteNumber("verticalOffset", double.IsFinite(tab.VerticalOffset) ? Math.Max(0, tab.VerticalOffset) : 0);
            if (tab.MarkdownPreview is { } mdPreview)
                writer.WriteBoolean("markdownPreview", mdPreview);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static bool TryReadPane(JsonElement elem, out SessionPaneSnapshot pane)
    {
        pane = SessionPaneSnapshot.Empty;
        if (elem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(elem))
            return false;

        var activeIndex = 0;
        if (elem.TryGetProperty("activeTabIndex", out var idxProp))
        {
            if (idxProp.ValueKind != JsonValueKind.Number || !idxProp.TryGetInt32(out activeIndex))
                return false;
        }

        if (!elem.TryGetProperty("tabs", out var tabsProp))
            return true;
        if (tabsProp.ValueKind != JsonValueKind.Array)
            return false;

        var tabs = new List<SessionTabSnapshot>(tabsProp.GetArrayLength());
        foreach (var item in tabsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || HasDuplicateProperties(item))
                return false;
            if (!TryReadRequiredString(item, "relativePath", out var relativePath))
                return false;

            var encoding = EncodingChoice.Auto;
            if (item.TryGetProperty("encoding", out var encProp) && encProp.ValueKind == JsonValueKind.String
                && Enum.TryParse<EncodingChoice>(encProp.GetString(), ignoreCase: false, out var parsedEnc)
                && Enum.IsDefined(parsedEnc))
            {
                encoding = parsedEnc;
            }

            var line = ReadClampedInt(item, "caretLine", 1, 1, int.MaxValue);
            var column = ReadClampedInt(item, "caretColumn", 1, 1, int.MaxValue);
            var hOffset = ReadClampedDouble(item, "horizontalOffset", 0, 0, double.MaxValue);
            var vOffset = ReadClampedDouble(item, "verticalOffset", 0, 0, double.MaxValue);

            bool? mdPreview = null;
            if (item.TryGetProperty("markdownPreview", out var mdProp)
                && mdProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                mdPreview = mdProp.GetBoolean();
            }

            tabs.Add(new(relativePath, encoding, line, column, hOffset, vOffset, mdPreview));
        }

        pane = new(tabs.Count == 0 ? 0 : Math.Clamp(activeIndex, 0, tabs.Count - 1), tabs);
        return true;
    }

    private static SessionSearchSnapshot? TryReadSearch(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Object || HasDuplicateProperties(elem))
            return null;
        var query = "";
        if (elem.TryGetProperty("query", out var queryProp))
        {
            if (queryProp.ValueKind != JsonValueKind.String) return null;
            query = queryProp.GetString() ?? "";
        }
        var matchCase = ReadOptionalBool(elem, "matchCase", false, out var ok1);
        var wholeWord = ReadOptionalBool(elem, "wholeWord", false, out var ok2);
        var useRegex = ReadOptionalBool(elem, "useRegex", false, out var ok3);
        if (!ok1 || !ok2 || !ok3) return null;
        return NormalizeSearch(new(query, matchCase, wholeWord, useRegex));
    }

    private static SessionSearchSnapshot? NormalizeSearch(SessionSearchSnapshot? search)
    {
        if (search is null) return null;
        var query = search.Query ?? "";
        if (query.Length > WorkspaceSessionLimits.MaxSearchQueryChars)
        {
            var length = WorkspaceSessionLimits.MaxSearchQueryChars;
            if (length > 0 && char.IsHighSurrogate(query[length - 1]))
                length--;
            query = query[..length];
        }
        if (query.Length == 0 && !search.MatchCase && !search.WholeWord && !search.UseRegex)
            return null;
        return search with { Query = query };
    }

    private static SessionUiSnapshot NormalizeUi(SessionUiSnapshot ui) => new(
        ui.IsFileTreeVisible,
        double.IsFinite(ui.FileTreeWidth)
            ? Math.Clamp(ui.FileTreeWidth, WorkspaceSessionLimits.MinPanelWidth, WorkspaceSessionLimits.MaxPanelWidth)
            : WorkspaceSessionLimits.DefaultFileTreeWidth,
        Enum.IsDefined(ui.RightSidebarPanel) ? ui.RightSidebarPanel : SessionRightSidebarPanel.None,
        ui.IsTrailVisible,
        double.IsFinite(ui.RightSidebarWidth)
            ? Math.Clamp(ui.RightSidebarWidth, WorkspaceSessionLimits.MinPanelWidth, WorkspaceSessionLimits.MaxPanelWidth)
            : WorkspaceSessionLimits.DefaultRightSidebarWidth);

    private static SessionGitSnapshot ReadGit(JsonElement elem)
    {
        var isGit = ReadOptionalBool(elem, "isGitRepository", false, out var ok1);
        var isDetached = ReadOptionalBool(elem, "isDetachedHead", false, out var ok2);
        if (!ok1 || !ok2 || !isGit) return SessionGitSnapshot.NonGit;

        string? branch = elem.TryGetProperty("branchName", out var bProp) && bProp.ValueKind == JsonValueKind.String
            ? bProp.GetString() : null;
        string? hash = elem.TryGetProperty("headHash", out var hProp) && hProp.ValueKind == JsonValueKind.String
            ? hProp.GetString() : null;
        string? shortHash = elem.TryGetProperty("headShortHash", out var sProp) && sProp.ValueKind == JsonValueKind.String
            ? sProp.GetString() : null;
        return new(true, branch, hash, shortHash, isDetached);
    }

    private static SessionPaneSide ReadOptionalPaneSide(JsonElement elem, string name)
    {
        if (!elem.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return SessionPaneSide.Left;
        return prop.GetString() == "right" ? SessionPaneSide.Right : SessionPaneSide.Left;
    }

    private static SessionRightSidebarPanel ReadOptionalSidebarPanel(JsonElement elem, string name)
    {
        if (!elem.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return SessionRightSidebarPanel.None;
        return prop.GetString() switch
        {
            "search" => SessionRightSidebarPanel.Search,
            "symbols" => SessionRightSidebarPanel.Symbols,
            "markdownContents" => SessionRightSidebarPanel.MarkdownContents,
            "gitHistory" => SessionRightSidebarPanel.GitHistory,
            _ => SessionRightSidebarPanel.None
        };
    }

    private static string FormatSidebarPanel(SessionRightSidebarPanel panel) => panel switch
    {
        SessionRightSidebarPanel.Search => "search",
        SessionRightSidebarPanel.Symbols => "symbols",
        SessionRightSidebarPanel.MarkdownContents => "markdownContents",
        SessionRightSidebarPanel.GitHistory => "gitHistory",
        _ => "none"
    };

    private static bool TryReadRequiredString(JsonElement elem, string name, out string value)
    {
        value = "";
        if (!elem.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        var parsed = prop.GetString();
        if (string.IsNullOrWhiteSpace(parsed))
            return false;
        value = parsed;
        return true;
    }

    private static bool ReadOptionalBool(JsonElement elem, string name, bool defaultValue, out bool valid)
    {
        valid = true;
        if (!elem.TryGetProperty(name, out var prop))
            return defaultValue;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            valid = false;
            return defaultValue;
        }
        return prop.GetBoolean();
    }

    private static int ReadClampedInt(JsonElement elem, string name, int defaultValue, int min, int max)
    {
        if (!elem.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt32(out var value))
            return defaultValue;
        return Math.Clamp(value, min, max);
    }

    private static double ReadClampedDouble(JsonElement elem, string name, double defaultValue, double min, double max)
    {
        if (!elem.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetDouble(out var value) || !double.IsFinite(value))
            return defaultValue;
        return Math.Clamp(value, min, max);
    }

    private static bool HasDuplicateProperties(JsonElement obj)
    {
        HashSet<string>? seen = null;
        foreach (var prop in obj.EnumerateObject())
        {
            seen ??= new(StringComparer.Ordinal);
            if (!seen.Add(prop.Name))
                return true;
        }
        return false;
    }

    private static SessionLoadResult Corrupt(string detail) =>
        new(SessionLoadStatus.Corrupt, null, null, detail);
}
