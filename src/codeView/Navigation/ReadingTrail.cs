using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Navigation;

internal enum TrailKind { Entry, Definition, Reference, Search }

internal readonly record struct TrailLocation(string Path, TextPosition Position, EncodingChoice Encoding,
    SourceStamp Stamp, string? Symbol = null);
internal readonly record struct TrailNode(int Parent, TrailKind Kind, TrailLocation Location);
internal readonly record struct TrailJump(int From, int To);

internal sealed class ReadingTrail
{
    internal const int NodeLimit = 2000;
    internal const int SymbolLimit = 512;
    private readonly List<TrailNode> _nodes = [];
    internal IReadOnlyList<TrailNode> Nodes => _nodes;
    internal int Current { get; private set; } = -1;
    internal bool IsRecording { get; private set; }
    internal bool AtLimit { get; private set; }
    internal long Version { get; private set; }

    internal void Load(IEnumerable<TrailNode> nodes)
    {
        _nodes.Clear();
        _nodes.AddRange(nodes);
        Current = -1;
        IsRecording = false;
        AtLimit = false;
        Version = checked(Version + 1);
    }

    internal void Start(TrailLocation location)
    {
        if (IsRecording) return;
        IsRecording = true;
        AtLimit = false;
        if (Current < 0 || !SamePosition(_nodes[Current].Location, location))
            Append(-1, TrailKind.Entry, location);
    }

    internal void Stop() => IsRecording = false;

    internal void SetCurrent(int node) => Current = (uint)node < (uint)_nodes.Count ? node : -1;

    internal void Open(TrailLocation? location)
    {
        if (IsRecording && location is { } target
            && (Current < 0 || !SamePath(_nodes[Current].Location.Path, target.Path)))
            Append(-1, TrailKind.Entry, target);
        else if (location is null)
            SetCurrent(-1);
    }

    internal TrailJump? Jump(TrailLocation? origin, TrailLocation? destination, TrailKind kind)
    {
        if (!IsRecording || origin is not { } from || destination is not { } to || SamePosition(from, to)) return null;
        var parent = Current;
        if (parent < 0 || !SamePath(_nodes[parent].Location.Path, from.Path))
            parent = Append(-1, TrailKind.Entry, from);
        if (parent < 0) return null;
        var target = Append(parent, kind, to);
        return target < 0 ? null : new(parent, target);
    }

    internal int[]? RemoveSubtree(int id)
    {
        if ((uint)id >= (uint)_nodes.Count) return null;
        var count = _nodes.Count;
        var removed = new bool[count];
        removed[id] = true;
        for (var i = id + 1; i < count; i++)
        {
            var parent = _nodes[i].Parent;
            if (parent >= 0 && removed[parent]) removed[i] = true;
        }
        var remap = new int[count];
        var write = 0;
        for (var i = 0; i < count; i++)
        {
            if (removed[i])
            {
                remap[i] = -1;
                continue;
            }
            remap[i] = write;
            var node = _nodes[i];
            var parent = node.Parent < 0 ? -1 : remap[node.Parent];
            _nodes[write++] = node with { Parent = parent };
        }
        _nodes.RemoveRange(write, count - write);
        if (Current >= 0) Current = remap[Current];
        if (_nodes.Count < NodeLimit) AtLimit = false;
        Version = checked(Version + 1);
        return remap;
    }

    internal bool Clear()
    {
        if (_nodes.Count == 0) return false;
        _nodes.Clear();
        Current = -1;
        AtLimit = false;
        Version = checked(Version + 1);
        return true;
    }

    private int Append(int parent, TrailKind kind, TrailLocation location)
    {
        if (_nodes.Count == NodeLimit)
        {
            Stop();
            AtLimit = true;
            return -1;
        }
        _nodes.Add(new(parent, kind, location));
        Version = checked(Version + 1);
        return Current = _nodes.Count - 1;
    }

    private static bool SamePosition(TrailLocation left, TrailLocation right) =>
        SamePath(left.Path, right.Path) && left.Position == right.Position;

    private static bool SamePath(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string? RelativePath(string root, string path)
    {
        if (!LspFilePath.IsWithin(root, path)) return null;
        var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        return ValidRelativePath(relative) ? relative : null;
    }

    internal static bool ValidRelativePath(string? path) => path is { Length: > 0 and <= 4096 }
        && !Path.IsPathRooted(path) && !path.Contains(':') && !path.Contains('\\') && !path.Any(char.IsControl)
        && path.Split('/').All(part => part.Length != 0 && part is not "." and not "..");

    internal static bool ValidSymbol(string? symbol) => symbol is null
        || symbol.Length is > 0 and <= SymbolLimit && !string.IsNullOrWhiteSpace(symbol) && !symbol.Any(char.IsControl);

    internal static string? NormalizeSymbol(string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return null;
        var trimmed = symbol.Trim();
        if (trimmed.Any(char.IsControl)) return null;
        if (trimmed.Length > SymbolLimit)
        {
            var end = SymbolLimit;
            if (char.IsHighSurrogate(trimmed[end - 1])) end--;
            trimmed = trimmed[..end];
        }
        return ValidSymbol(trimmed) ? trimmed : null;
    }

    internal static string ResolveTarget(string root, string relative)
    {
        if (!ValidRelativePath(relative)) throw new IOException("経路のファイルパスが不正です。");
        var target = LspFilePath.Resolve(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!LspFilePath.IsWithin(root, target)) throw new IOException("作業フォルダ外のファイルです。");
        return target;
    }
}
