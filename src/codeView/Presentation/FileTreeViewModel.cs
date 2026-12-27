using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Threading;
using CodeView.Contracts;
using CodeView.Documents;
using CodeView.Files;
using CodeView.Git;
using CodeView.Operations;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class FileTreeRow(TreeNodeState node, FileTreeRow? parent) : INotifyPropertyChanged
{
    private static readonly CompositeFormat FolderNameFormat = CompositeFormat.Parse(UiStrings.TreeFolderAccessibleName);
    private static readonly string LinkDetail = UiStrings.TreeLink;
    private static readonly string LoadingDetail = UiStrings.TreeLoading;
    private static readonly string PartialDetail = UiStrings.TreePartialRetry;
    private static readonly string FailedDetail = UiStrings.TreeLoadFailedRetry;
    private static readonly string EmptyDetail = UiStrings.TreeEmpty;
    private GitStatusBadgeKind _gitBadge;
    private bool _hasGitFolderIndicator;
    private string _gitStatusDescription = "";
    public TreeNodeState Node { get; } = node;
    public FileTreeRow? Parent { get; } = parent;
    public int Depth { get; } = parent is null ? 0 : checked(parent.Depth + 1);
    public Thickness Indent => new(Depth * 14, 0, 0, 0);
    public string Name => Node.Entry.Name;
    public string Path => Node.Entry.Path.DisplayPath;
    public bool CanExpand => Node.CanExpand;
    public bool IsFile => Node.Entry.Kind == SourceEntryKind.FileCandidate;
    public bool IsFolder => Node.Entry.Kind == SourceEntryKind.Directory;
    public bool IsExpanded => CanExpand && Node.IsExpanded;
    public GitStatusBadgeKind GitBadge => _gitBadge;
    public bool HasGitBadge => _gitBadge != GitStatusBadgeKind.None;
    public bool HasGitFolderIndicator => !IsFile && _hasGitFolderIndicator;
    public string GitBadgeText => _gitBadge switch
    {
        GitStatusBadgeKind.Conflicted => "!",
        GitStatusBadgeKind.Modified => "M",
        GitStatusBadgeKind.Added => "A",
        GitStatusBadgeKind.Deleted => "D",
        GitStatusBadgeKind.Renamed => "R",
        GitStatusBadgeKind.Untracked => "?",
        _ => ""
    };
    public bool IsGitAdded => _gitBadge == GitStatusBadgeKind.Added;
    public bool IsGitModified => _gitBadge == GitStatusBadgeKind.Modified;
    public bool IsGitDeleted => _gitBadge is GitStatusBadgeKind.Deleted or GitStatusBadgeKind.Conflicted;
    public bool IsGitUntracked => _gitBadge == GitStatusBadgeKind.Untracked;
    public bool IsGitRenamed => _gitBadge == GitStatusBadgeKind.Renamed;
    public string GitStatusDescription => _gitStatusDescription;
    public string RowTooltip => string.IsNullOrEmpty(_gitStatusDescription)
        ? Path
        : $"{Path}\n{_gitStatusDescription}";
    public string FileIcon => !IsFile ? "" : ResolveFileIcon(Name);

    internal static string ResolveFileIcon(string fileName) =>
        ImageFileReader.IsSupportedExtension(fileName) ? "IMG" : BundledGrammars.ScopeForPath(fileName) switch
        {
            "source.cs" => "C#",
            "source.c" => "C",
            "source.cpp" => "C++",
            "source.json" => "{}",
            "text.xml" => "<>",
            "text.html.markdown" => "M↓",
            _ => "▤"
        };
    public string Disclosure => CanExpand ? Node.IsExpanded ? "⌄" : "›" : Node.Entry.IsLink ? "↗" : "·";
    public string Detail => Node.Entry.IsLink ? LinkDetail : !CanExpand ? "" : Node.Status switch
    {
        TreeLoadStatus.Loading => LoadingDetail,
        TreeLoadStatus.Failed => Node.Children.Count > 0 ? PartialDetail : FailedDetail,
        TreeLoadStatus.Loaded when Node.Children.Count == 0 => EmptyDetail,
        _ => ""
    };
    public string AccessibleName
    {
        get
        {
            var baseName = CanExpand
                ? string.Format(null, FolderNameFormat, Name, Detail)
                : Name + " " + Detail;
            return string.IsNullOrEmpty(_gitStatusDescription)
                ? baseName
                : baseName + " " + _gitStatusDescription;
        }
    }
    internal long ProjectionVersion { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Refresh()
    {
        foreach (var name in new[] { nameof(Disclosure), nameof(IsExpanded), nameof(Detail), nameof(AccessibleName) })
            PropertyChanged?.Invoke(this, new(name));
    }

    internal bool ApplyGitStatus(GitStatusBadgeKind badge, bool folderIndicator, string statusDescription)
    {
        if (_gitBadge == badge && _hasGitFolderIndicator == folderIndicator
            && string.Equals(_gitStatusDescription, statusDescription, StringComparison.Ordinal))
        {
            return false;
        }

        _gitBadge = badge;
        _hasGitFolderIndicator = folderIndicator;
        _gitStatusDescription = statusDescription;

        foreach (var name in new[]
        {
            nameof(GitBadge),
            nameof(HasGitBadge),
            nameof(HasGitFolderIndicator),
            nameof(GitBadgeText),
            nameof(IsGitAdded),
            nameof(IsGitModified),
            nameof(IsGitDeleted),
            nameof(IsGitUntracked),
            nameof(IsGitRenamed),
            nameof(GitStatusDescription),
            nameof(RowTooltip),
            nameof(AccessibleName)
        })
        {
            PropertyChanged?.Invoke(this, new(name));
        }

        return true;
    }
}

/// <summary>Only visible logical rows, projected incrementally into a virtualized flat list.</summary>
internal sealed class FileTreeViewModel(Func<Task>? yieldToUi = null) : INotifyPropertyChanged
{
    private readonly Func<Task> _yieldToUi = yieldToUi ?? YieldToDispatcherAsync;
    private readonly Dictionary<TreeNodeState, FileTreeRow> _visible = [];
    private readonly Dictionary<FileTreeRow, Task> _expansions = [];
    private TreeSession? _tree;
    private GitWorkspaceSnapshot? _gitSnapshot;
    private string? _gitWorkspaceRoot;
    private long _bindingVersion;
    private FileTreeRow? _selected;
    private string _notice = "";
    public AvaloniaList<FileTreeRow> Rows { get; } = [];
    public bool HasRows => Rows.Count > 0;
    public bool HasNotice => !string.IsNullOrEmpty(_notice);
    public string Notice { get => _notice; private set { _notice = value; Changed(nameof(Notice)); Changed(nameof(HasNotice)); } }
    public FileTreeRow? SelectedRow { get => _selected; set { _selected = value; Changed(nameof(SelectedRow)); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsCurrentRow(FileTreeRow row) => _tree is not null && row.Node.IsAttached
        && _visible.TryGetValue(row.Node, out var current) && ReferenceEquals(current, row);

    internal static bool TryGetRelativeSegments(string? rootPath, string? targetFullPath, out string[] segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(targetFullPath))
            return false;

        string normalizedRoot;
        string normalizedTarget;
        try
        {
            normalizedRoot = TrimEndingSeparators(Path.GetFullPath(rootPath));
            normalizedTarget = TrimEndingSeparators(Path.GetFullPath(targetFullPath));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normalizedRoot, normalizedTarget, comparison))
            return false;

        var relative = Path.GetRelativePath(normalizedRoot, normalizedTarget);
        if (string.IsNullOrEmpty(relative) || relative == "." || Path.IsPathRooted(relative))
            return false;

        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".."))
            return false;

        segments = parts;
        return true;

        static string TrimEndingSeparators(string path)
        {
            var current = path;
            while (true)
            {
                var next = Path.TrimEndingDirectorySeparator(current);
                if (string.Equals(next, current, StringComparison.Ordinal)) return current;
                current = next;
            }
        }
    }

    public async Task<FileTreeRow?> RevealPathAsync(IReadOnlyList<string> segments, Func<bool> canContinue)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(canContinue);
        if (segments.Count == 0 || _tree is not { } tree) return null;

        var bindingVersion = _bindingVersion;
        FileTreeRow? parent = null;
        for (var depth = 0; depth < segments.Count; depth++)
        {
            if (!canContinue() || !ReferenceEquals(_tree, tree) || _bindingVersion != bindingVersion)
                return null;

            var isTarget = depth == segments.Count - 1;
            var match = FindDirectChildRow(parent, segments[depth], isTarget);
            if (match is null) return null;
            if (isTarget)
            {
                SelectedRow = match;
                return match;
            }
            if (!match.CanExpand) return null;

            await ExpandAsync(match);
            if (!canContinue() || !ReferenceEquals(_tree, tree) || _bindingVersion != bindingVersion
                || !IsCurrentRow(match) || !match.Node.IsExpanded)
                return null;
            parent = match;
        }
        return null;
    }

    private FileTreeRow? FindDirectChildRow(FileTreeRow? parent, string name, bool isFile)
    {
        var startIndex = 0;
        var targetDepth = 0;
        if (parent is not null)
        {
            var parentIndex = Rows.IndexOf(parent);
            if (parentIndex < 0) return null;
            startIndex = parentIndex + 1;
            targetDepth = parent.Depth + 1;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var index = startIndex; index < Rows.Count; index++)
        {
            var row = Rows[index];
            if (parent is not null && row.Depth <= parent.Depth) break;
            if (row.Depth != targetDepth || row.IsFile != isFile) continue;
            if (string.Equals(row.Name, name, comparison)) return row;
        }
        return null;
    }

    public void Clear()
    {
        _bindingVersion = checked(_bindingVersion + 1);
        _tree = null;
        _gitSnapshot = null;
        _gitWorkspaceRoot = null;
        _visible.Clear();
        _expansions.Clear();
        Rows.Clear();
        SelectedRow = null;
        Notice = "";
        Changed(nameof(HasRows));
    }

    public void ApplyGitSnapshot(GitWorkspaceSnapshot? snapshot, string? workspaceRootPath)
    {
        _gitSnapshot = snapshot;
        _gitWorkspaceRoot = workspaceRootPath;
        foreach (var row in Rows)
            UpdateRowGitStatus(row);
    }

    internal static string FormatGitStatusDescription(GitFileStatus status)
    {
        var badge = status.GetBadgeKind();
        if (badge == GitStatusBadgeKind.Conflicted)
            return UiStrings.GitStatusConflicted;
        if (badge == GitStatusBadgeKind.Untracked)
            return UiStrings.GitStatusUntracked;
        var hasIndex = status.IndexStatus != GitChangeKind.None;
        var hasWorking = status.WorkingTreeStatus != GitChangeKind.None;
        return (hasIndex, hasWorking) switch
        {
            (true, true) => UiStrings.GitStatusStagedAndUnstaged,
            (true, false) => UiStrings.GitStatusStaged,
            (false, true) => UiStrings.GitStatusUnstaged,
            _ => ""
        };
    }

    private void UpdateRowGitStatus(FileTreeRow row)
    {
        if (_gitSnapshot is not { Repository: not null } snapshot || string.IsNullOrEmpty(_gitWorkspaceRoot))
        {
            row.ApplyGitStatus(GitStatusBadgeKind.None, folderIndicator: false, "");
            return;
        }

        if (!GitPathHelper.TryGetRelativeSlashPath(
                _gitWorkspaceRoot,
                row.Node.Entry.Path.FullPath,
                OperatingSystem.IsWindows(),
                out var relative)
            || string.IsNullOrEmpty(relative))
        {
            row.ApplyGitStatus(GitStatusBadgeKind.None, folderIndicator: false, "");
            return;
        }

        if (snapshot.TryGetFileStatus(relative, out var fileStatus))
        {
            row.ApplyGitStatus(fileStatus.GetBadgeKind(), folderIndicator: false, FormatGitStatusDescription(fileStatus));
            return;
        }

        if (!row.IsFile && snapshot.IsDirtyFolder(relative))
        {
            row.ApplyGitStatus(GitStatusBadgeKind.None, folderIndicator: true, UiStrings.GitStatusFolderModified);
            return;
        }

        row.ApplyGitStatus(GitStatusBadgeKind.None, folderIndicator: false, "");
    }

    public async Task BindAsync(TreeSession? tree)
    {
        Clear();
        _tree = tree;
        if (tree is null) return;
        var version = _bindingVersion;
        await InsertChildrenAsync(tree.Root.Children, null,
            () => ReferenceEquals(_tree, tree) && _bindingVersion == version && tree.Root.IsAttached);
    }

    public Task ExpandAsync(FileTreeRow row, bool reload = false)
    {
        if (!IsCurrentRow(row) || !row.CanExpand) return Task.CompletedTask;
        if (!reload && _expansions.TryGetValue(row, out var task)) return task;
        if (!reload && row.Node.IsExpanded && row.Node.Status == TreeLoadStatus.Loaded) return Task.CompletedTask;
        task = ExpandCoreAsync(row, reload);
        if (!task.IsCompleted) _expansions[row] = task;
        return task;
    }

    private async Task ExpandCoreAsync(FileTreeRow row, bool reload)
    {
        var tree = _tree!;
        var before = row.Node.Generation;
        var operation = tree.ExpandAsync(row.Node, reload);
        if (operation.IsCompletedSuccessfully && operation.Result.Status == OperationStatus.Failure && row.Node.Generation == before)
        {
            Notice = operation.Result.Error!.Code == ErrorCode.QueueFull ? UiStrings.TreeQueueFull : UiStrings.TreeExpandFailed;
            return;
        }
        var version = row.ProjectionVersion = checked(row.ProjectionVersion + 1);
        var generation = row.Node.Generation;
        RemoveDescendants(row);
        row.Refresh();
        Notice = "";
        try
        {
            var result = await operation;
            if (!CanAdopt() || result.Status == OperationStatus.Cancelled) return;
            row.Refresh();
            await InsertChildrenAsync(row.Node.Children, row, CanAdopt);
        }
        finally
        {
            if (row.ProjectionVersion == version) _expansions.Remove(row);
        }
        bool CanAdopt() => ReferenceEquals(_tree, tree) && IsCurrentRow(row) && row.Node.IsExpanded
            && row.Node.Generation == generation && row.ProjectionVersion == version;
    }

    public void Collapse(FileTreeRow row)
    {
        if (!IsCurrentRow(row) || !row.CanExpand) return;
        row.ProjectionVersion = checked(row.ProjectionVersion + 1);
        _tree!.Collapse(row.Node);
        _expansions.Remove(row);
        RemoveDescendants(row);
        row.Refresh();
    }

    private async Task InsertChildrenAsync(IReadOnlyList<TreeNodeState> children, FileTreeRow? parent, Func<bool> canAdopt)
    {
        var offset = 0;
        FileTreeRow? previous = parent;
        while (offset < children.Count)
        {
            if (!canAdopt()) return;
            var watch = Stopwatch.StartNew();
            var batch = new List<FileTreeRow>(Math.Min(256, children.Count - offset));
            do
            {
                var row = new FileTreeRow(children[offset++], parent);
                UpdateRowGitStatus(row);
                batch.Add(row);
            } while (offset < children.Count && batch.Count < 256 && watch.Elapsed.TotalMilliseconds < 4);
            var index = previous is null ? 0 : IndexAfterSubtree(previous);
            if (index < 0) return;
            foreach (var row in batch) _visible.Add(row.Node, row);
            Rows.InsertRange(index, batch);
            previous = batch[^1];
            Changed(nameof(HasRows));
            if (offset < children.Count) await _yieldToUi();
        }
    }

    private int IndexAfterSubtree(FileTreeRow row)
    {
        var index = Rows.IndexOf(row);
        if (index < 0) return -1;
        index++;
        while (index < Rows.Count && Rows[index].Depth > row.Depth) index++;
        return index;
    }

    private void RemoveDescendants(FileTreeRow row)
    {
        var start = Rows.IndexOf(row) + 1;
        var end = IndexAfterSubtree(row);
        for (var index = start; index < end; index++) _visible.Remove(Rows[index].Node);
        if (SelectedRow is { } selected && !IsCurrentRow(selected)) SelectedRow = row;
        if (end > start) Rows.RemoveRange(start, end - start);
        Changed(nameof(HasRows));
    }

    private static async Task YieldToDispatcherAsync() => await Dispatcher.Yield(DispatcherPriority.Background);
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}
