using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;

namespace CodeView.Navigation.CallHierarchy;

internal static class CallHierarchyNormalizer
{
    internal const int SymbolKindMethod = 6;
    internal const int SymbolKindConstructor = 9;
    internal const int SymbolKindFunction = 12;

    internal static bool IsCallableKind(int kind) =>
        kind is SymbolKindMethod or SymbolKindConstructor or SymbolKindFunction;

    /// <summary>
    /// prepareCallHierarchy の複数返却アイテムから決定論的に 1 件を選択する。
    /// 優先順:
    /// 1. selectionRange がキャレット位置を包含するアイテム（次点: range 包含）
    /// 2. 呼び出し可能 SymbolKind (Method / Constructor / Function)
    /// 3. selectionRange の範囲幅が最も狭いアイテム
    /// 4. CanonicalPath → SelectionRange.Start の決定論的順序（同順位複数残存時は isAmbiguous = true）
    /// </summary>
    internal static (CallHierarchyNode? Selected, bool IsAmbiguous) SelectPrepareItem(
        JsonElement prepareResult,
        LspPosition caretPosition,
        string canonicalRoot,
        ExclusionPolicy policy,
        long sessionGeneration,
        Func<string, SourceStamp?>? stampResolver = null)
    {
        if (prepareResult.ValueKind != JsonValueKind.Array || prepareResult.GetArrayLength() == 0)
            return (null, false);

        var candidates = new List<CallHierarchyNode>();
        foreach (var element in prepareResult.EnumerateArray())
        {
            if (TryParseNode(element, canonicalRoot, policy, sessionGeneration, stampResolver, out var node))
                candidates.Add(node);
        }
        if (candidates.Count == 0) return (null, false);
        if (candidates.Count == 1) return (candidates[0], false);

        var selectionContaining = candidates.Where(n => Contains(n.SelectionRange, caretPosition)).ToList();
        var useSelectionSpan = selectionContaining.Count > 0;
        var pool = useSelectionSpan
            ? selectionContaining
            : candidates.Where(n => Contains(n.Range, caretPosition)).ToList();
        if (pool.Count == 0) pool = candidates;

        var callables = pool.Where(n => IsCallableKind(n.SymbolKind)).ToList();
        if (callables.Count > 0) pool = callables;

        var minSpan = pool.Min(n => RangeSpanScore(useSelectionSpan ? n.SelectionRange : n.Range));
        var narrowest = pool.Where(n => RangeSpanScore(useSelectionSpan ? n.SelectionRange : n.Range) == minSpan).ToList();
        if (!useSelectionSpan && narrowest.Count > 1)
        {
            var minSelSpan = narrowest.Min(n => RangeSpanScore(n.SelectionRange));
            narrowest = narrowest.Where(n => RangeSpanScore(n.SelectionRange) == minSelSpan).ToList();
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        narrowest.Sort((a, b) =>
        {
            var pathCmp = pathComparer.Compare(a.CanonicalPath, b.CanonicalPath);
            if (pathCmp != 0) return pathCmp;
            var lineCmp = a.SelectionRange.Start.Line.CompareTo(b.SelectionRange.Start.Line);
            if (lineCmp != 0) return lineCmp;
            return a.SelectionRange.Start.Character.CompareTo(b.SelectionRange.Start.Character);
        });

        return (narrowest[0], narrowest.Count > 1);
    }

    internal static bool TryParseNode(
        JsonElement element,
        string canonicalRoot,
        ExclusionPolicy policy,
        long sessionGeneration,
        Func<string, SourceStamp?>? stampResolver,
        out CallHierarchyNode node)
    {
        node = default!;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) return false;
        var name = nameProp.GetString();
        if (string.IsNullOrWhiteSpace(name)) return false;

        if (!element.TryGetProperty("uri", out var uriProp) || uriProp.ValueKind != JsonValueKind.String) return false;
        var rawUri = uriProp.GetString();
        if (string.IsNullOrWhiteSpace(rawUri)) return false;

        if (!element.TryGetProperty("kind", out var kindProp) || kindProp.ValueKind != JsonValueKind.Number
            || !kindProp.TryGetInt32(out var kind))
            return false;

        if (!element.TryGetProperty("range", out var rangeProp) || !TryParseRange(rangeProp, out var range))
            return false;

        var selectionRange = element.TryGetProperty("selectionRange", out var selProp)
            && TryParseRange(selProp, out var parsedSel)
            ? parsedSel
            : range;

        var detail = element.TryGetProperty("detail", out var detailProp) && detailProp.ValueKind == JsonValueKind.String
            ? detailProp.GetString()
            : null;

        var canonicalPath = rawUri;
        var relativePath = rawUri;
        var withinWorkspace = false;
        if (LspFilePath.TryFromUri(rawUri, out var localPath))
        {
            canonicalPath = LspFilePath.Resolve(localPath);
            if (LspFilePath.IsWithin(canonicalRoot, canonicalPath))
            {
                relativePath = Path.GetRelativePath(canonicalRoot, canonicalPath).Replace('\\', '/');
                var excluded = relativePath.Split('/').SkipLast(1).Any(policy.IsExcludedDirectory);
                withinWorkspace = !excluded;
            }
            else
            {
                relativePath = Path.GetFileName(canonicalPath);
            }
        }

        var fullLabel = NormalizeFullLabel(name, detail);
        var displayLabel = NormalizeDisplayLabel(name, detail);
        var symbolId = new CallHierarchySymbolId(canonicalPath, selectionRange, kind);
        var capturedStamp = withinWorkspace && stampResolver is not null ? stampResolver(canonicalPath) : null;

        node = new CallHierarchyNode(
            symbolId,
            displayLabel,
            fullLabel,
            detail,
            kind,
            rawUri,
            canonicalPath,
            relativePath,
            range,
            selectionRange,
            element.Clone(),
            sessionGeneration,
            capturedStamp,
            withinWorkspace);
        return true;
    }

    internal static (CallHierarchySideResult Side, int SelfRecursionCount) NormalizeSide(
        JsonElement callsArray,
        CallHierarchyDirection direction,
        CallHierarchyNode origin,
        string canonicalRoot,
        ExclusionPolicy policy,
        long sessionGeneration,
        CancellationToken ct,
        Func<string, SourceStamp?>? stampResolver = null,
        int maxRawItems = CallHierarchyLimits.MaxRawItemsPerDirection,
        int maxDisplayNodes = CallHierarchyLimits.MaxDisplayNodesPerSide)
    {
        if (callsArray.ValueKind != JsonValueKind.Array)
        {
            return (new CallHierarchySideResult([], [], 0, 0, CallHierarchyCompletionKind.Complete), 0);
        }

        var itemPropertyName = direction == CallHierarchyDirection.Incoming ? "from" : "to";
        var nodesById = new Dictionary<CallHierarchySymbolId, CallHierarchyNode>();
        var rangesById = new Dictionary<CallHierarchySymbolId, List<LspRange>>();
        var rangeSetsById = new Dictionary<CallHierarchySymbolId, HashSet<LspRange>>();
        var selfRecursionRanges = new HashSet<LspRange>();
        var scanned = 0;
        var truncated = false;
        var droppedInvalidRanges = false;

        foreach (var entry in callsArray.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (scanned >= maxRawItems)
            {
                truncated = true;
                break;
            }
            scanned++;

            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty(itemPropertyName, out var itemElement)) continue;
            if (!TryParseNode(itemElement, canonicalRoot, policy, sessionGeneration, stampResolver, out var neighbor))
                continue;

            if (!IsCallableKind(neighbor.SymbolKind)) continue;

            var fromRanges = ParseFromRanges(entry);
            if (fromRanges.Count == 0)
            {
                droppedInvalidRanges = true;
                continue;
            }

            if (neighbor.Id.Equals(origin.Id))
            {
                foreach (var r in fromRanges) selfRecursionRanges.Add(r);
                continue;
            }

            if (!nodesById.TryGetValue(neighbor.Id, out _))
            {
                nodesById[neighbor.Id] = neighbor;
                rangesById[neighbor.Id] = [];
                rangeSetsById[neighbor.Id] = [];
            }

            var list = rangesById[neighbor.Id];
            var set = rangeSetsById[neighbor.Id];
            foreach (var r in fromRanges)
            {
                if (set.Add(r)) list.Add(r);
            }
        }

        var entries = new List<(CallHierarchyNode Node, CallHierarchyEdge Edge)>(nodesById.Count);
        foreach (var (id, node) in nodesById)
        {
            var ranges = rangesById[id];
            if (ranges.Count == 0)
            {
                droppedInvalidRanges = true;
                continue;
            }
            ranges.Sort(CompareRange);

            var callSiteUri = direction == CallHierarchyDirection.Incoming ? node.RawUri : origin.RawUri;
            var callSitePath = direction == CallHierarchyDirection.Incoming ? node.CanonicalPath : origin.CanonicalPath;
            var callSiteStamp = direction == CallHierarchyDirection.Incoming ? node.CapturedStamp : origin.CapturedStamp;
            var sourceId = direction == CallHierarchyDirection.Incoming ? node.Id : origin.Id;
            var targetId = direction == CallHierarchyDirection.Incoming ? origin.Id : node.Id;

            var edge = new CallHierarchyEdge(direction, sourceId, targetId, callSiteUri, callSitePath, ranges, callSiteStamp);
            entries.Add((node, edge));
        }

        entries.Sort((a, b) =>
        {
            var countCmp = b.Edge.CallCount.CompareTo(a.Edge.CallCount);
            if (countCmp != 0) return countCmp;
            var wsCmp = b.Node.IsWithinWorkspace.CompareTo(a.Node.IsWithinWorkspace);
            if (wsCmp != 0) return wsCmp;
            var pathCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Node.RelativePath, b.Node.RelativePath);
            if (pathCmp != 0) return pathCmp;
            var lineCmp = a.Node.SelectionRange.Start.Line.CompareTo(b.Node.SelectionRange.Start.Line);
            if (lineCmp != 0) return lineCmp;
            return a.Node.SelectionRange.Start.Character.CompareTo(b.Node.SelectionRange.Start.Character);
        });

        var totalMatched = entries.Count;
        var visibleCount = Math.Min(totalMatched, maxDisplayNodes);
        var visibleNodes = new List<CallHierarchyNode>(visibleCount);
        var visibleEdges = new List<CallHierarchyEdge>(visibleCount);
        for (var i = 0; i < visibleCount; i++)
        {
            visibleNodes.Add(entries[i].Node);
            visibleEdges.Add(entries[i].Edge);
        }

        CallHierarchyCompletionKind completion;
        int overflowCount;
        string? notice = null;
        if (truncated)
        {
            completion = CallHierarchyCompletionKind.ResponseTruncated;
            overflowCount = 0;
            notice = "上限により一部表示";
        }
        else if (droppedInvalidRanges)
        {
            completion = CallHierarchyCompletionKind.Partial;
            overflowCount = totalMatched > maxDisplayNodes ? totalMatched - visibleCount : 0;
            notice = "一部の呼び出し位置情報が欠落していたため除外しました（部分結果）。";
        }
        else if (totalMatched > maxDisplayNodes)
        {
            completion = CallHierarchyCompletionKind.DisplayCapped;
            overflowCount = totalMatched - visibleCount;
        }
        else
        {
            completion = CallHierarchyCompletionKind.Complete;
            overflowCount = 0;
        }

        return (new CallHierarchySideResult(visibleNodes, visibleEdges, totalMatched, overflowCount, completion, notice),
            selfRecursionRanges.Count);
    }

    internal static string NormalizeFullLabel(string name, string? detail)
    {
        var trimmedName = name.Trim();
        var trimmedDetail = detail?.Trim();
        if (string.IsNullOrEmpty(trimmedDetail)) return trimmedName;
        if (trimmedName.Contains(trimmedDetail, StringComparison.Ordinal)) return trimmedName;
        var sep = trimmedDetail.Contains("::", StringComparison.Ordinal) ? "::" : ".";
        return $"{trimmedDetail}{sep}{trimmedName}";
    }

    internal static string NormalizeDisplayLabel(string name, string? detail)
    {
        var trimmedName = name.Trim();
        var parenIndex = trimmedName.IndexOf('(');
        var head = parenIndex >= 0 ? trimmedName[..parenIndex].Trim() : trimmedName;
        var lastSpace = head.LastIndexOf(' ');
        if (lastSpace >= 0 && lastSpace + 1 < head.Length)
            head = head[(lastSpace + 1)..];
        var shortName = parenIndex >= 0
            ? head + (HasNonEmptyArgs(trimmedName, parenIndex) ? "(...)" : "()")
            : head;

        // Strip namespace prefixes, keeping at most Type.Method
        var qualifier = ExtractShortContainer(detail);
        if (!string.IsNullOrEmpty(qualifier)
            && !shortName.StartsWith(qualifier + ".", StringComparison.Ordinal)
            && !shortName.StartsWith(qualifier + "::", StringComparison.Ordinal))
        {
            return $"{qualifier}.{shortName}";
        }
        return shortName;
    }

    private static bool HasNonEmptyArgs(string name, int parenIndex)
    {
        var closeIndex = name.LastIndexOf(')');
        if (closeIndex <= parenIndex + 1) return false;
        for (var i = parenIndex + 1; i < closeIndex; i++)
        {
            if (!char.IsWhiteSpace(name[i])) return true;
        }
        return false;
    }

    private static string? ExtractShortContainer(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        var trimmed = detail.Trim();
        // Take the last segment after '.' or '::'
        var lastDoubleColon = trimmed.LastIndexOf("::", StringComparison.Ordinal);
        var lastDot = trimmed.LastIndexOf('.');
        var cut = Math.Max(lastDoubleColon >= 0 ? lastDoubleColon + 2 : -1, lastDot >= 0 ? lastDot + 1 : -1);
        var last = cut >= 0 && cut < trimmed.Length ? trimmed[cut..].Trim() : trimmed;
        // Ignore obvious non-type details like file paths or return types with spaces
        if (last.Contains('/') || last.Contains('\\') || last.Contains(' ')) return null;
        return last;
    }

    private static List<LspRange> ParseFromRanges(JsonElement entry)
    {
        var list = new List<LspRange>();
        if (entry.TryGetProperty("fromRanges", out var rangesProp) && rangesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rangesProp.EnumerateArray())
            {
                if (TryParseRange(r, out var parsed)) list.Add(parsed);
            }
        }
        return list;
    }

    internal static bool TryParseRange(JsonElement element, out LspRange range)
    {
        range = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty("start", out var startEl) || !TryParsePosition(startEl, out var start)) return false;
        if (!element.TryGetProperty("end", out var endEl) || !TryParsePosition(endEl, out var end)) return false;
        range = new LspRange(start, end);
        return true;
    }

    private static bool TryParsePosition(JsonElement element, out LspPosition pos)
    {
        pos = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty("line", out var lineEl) || !lineEl.TryGetInt32(out var line) || line < 0) return false;
        if (!element.TryGetProperty("character", out var charEl) || !charEl.TryGetInt32(out var ch) || ch < 0) return false;
        pos = new LspPosition(line, ch);
        return true;
    }

    private static bool Contains(LspRange range, LspPosition pos)
    {
        if (ComparePosition(range.Start, range.End) == 0)
            return ComparePosition(pos, range.Start) == 0;
        return ComparePosition(range.Start, pos) <= 0 && ComparePosition(pos, range.End) < 0;
    }

    private static long RangeSpanScore(LspRange range)
    {
        var lineDelta = Math.Max(0, range.End.Line - range.Start.Line);
        var charDelta = lineDelta == 0 ? Math.Max(0, range.End.Character - range.Start.Character) : range.End.Character;
        return ((long)lineDelta << 20) + charDelta;
    }

    private static int ComparePosition(LspPosition a, LspPosition b)
    {
        var lineCmp = a.Line.CompareTo(b.Line);
        return lineCmp != 0 ? lineCmp : a.Character.CompareTo(b.Character);
    }

    private static int CompareRange(LspRange a, LspRange b)
    {
        var startCmp = ComparePosition(a.Start, b.Start);
        return startCmp != 0 ? startCmp : ComparePosition(a.End, b.End);
    }
}
