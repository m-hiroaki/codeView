using System.Text.Json;
using CodeView.Contracts;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Tests.Navigation;

internal sealed class CallHierarchyNormalizerTests
{
    private static readonly string TestRoot = LspFilePath.Resolve(Path.GetTempPath());
    private static readonly ExclusionPolicy DefaultPolicy = new([".git", "build", "bin"]);

    private static string MakeUri(string relativePath) =>
        new Uri(Path.Combine(TestRoot, relativePath)).AbsoluteUri;

    [Test]
    public void SelectPrepareItemPicksNarrowestRangeUnambiguouslyAndFlagsOnlyTies()
    {
        var uri = MakeUri("src/app.cpp");
        using var doc = JsonDocument.Parse($$"""
        [
          {
            "name": "Outer(int)",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 0, "character": 0 }, "end": { "line": 20, "character": 1 } },
            "selectionRange": { "start": { "line": 0, "character": 5 }, "end": { "line": 0, "character": 10 } }
          },
          {
            "name": "Inner(int)",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 4, "character": 2 }, "end": { "line": 8, "character": 3 } },
            "selectionRange": { "start": { "line": 4, "character": 6 }, "end": { "line": 4, "character": 11 } }
          }
        ]
        """);

        var (node, isAmbiguous) = CallHierarchyNormalizer.SelectPrepareItem(
            doc.RootElement, new LspPosition(5, 4), TestRoot, DefaultPolicy, sessionGeneration: 1);

        Assert.That(node, Is.Not.Null);
        Assert.That(node!.DisplayLabel, Is.EqualTo("Inner(...)"));
        Assert.That(isAmbiguous, Is.False);

        // True tie: same narrowest span -> isAmbiguous == true
        using var tieDoc = JsonDocument.Parse($$"""
        [
          {
            "name": "Alpha(int)",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 4, "character": 2 }, "end": { "line": 8, "character": 3 } },
            "selectionRange": { "start": { "line": 4, "character": 6 }, "end": { "line": 4, "character": 11 } }
          },
          {
            "name": "Beta(int)",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 4, "character": 2 }, "end": { "line": 8, "character": 3 } },
            "selectionRange": { "start": { "line": 4, "character": 6 }, "end": { "line": 4, "character": 11 } }
          }
        ]
        """);

        var (tieNode, tieAmbiguous) = CallHierarchyNormalizer.SelectPrepareItem(
            tieDoc.RootElement, new LspPosition(4, 7), TestRoot, DefaultPolicy, sessionGeneration: 1);
        Assert.That(tieNode, Is.Not.Null);
        Assert.That(tieAmbiguous, Is.True);
    }

    [Test]
    public void SelectPrepareItemTreatsLspRangeEndAsExclusive()
    {
        var uri = MakeUri("src/app.cpp");
        using var doc = JsonDocument.Parse($$"""
        [
          {
            "name": "First",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 1, "character": 0 }, "end": { "line": 1, "character": 5 } },
            "selectionRange": { "start": { "line": 1, "character": 0 }, "end": { "line": 1, "character": 5 } }
          },
          {
            "name": "Second",
            "kind": 12,
            "uri": "{{uri}}",
            "range": { "start": { "line": 1, "character": 5 }, "end": { "line": 1, "character": 11 } },
            "selectionRange": { "start": { "line": 1, "character": 5 }, "end": { "line": 1, "character": 11 } }
          }
        ]
        """);

        // Caret at (1, 5) is at First.end (exclusive) and Second.start (inclusive) -> must pick Second unambiguously
        var (node, isAmbiguous) = CallHierarchyNormalizer.SelectPrepareItem(
            doc.RootElement, new LspPosition(1, 5), TestRoot, DefaultPolicy, sessionGeneration: 1);

        Assert.That(node, Is.Not.Null);
        Assert.That(node!.DisplayLabel, Is.EqualTo("Second"));
        Assert.That(isAmbiguous, Is.False);
    }

    [Test]
    public void NormalizeSideFiltersNonCallableKindsExtractsSelfRecursionAndDeduplicatesBySymbolId()
    {
        var originUri = MakeUri("src/calc.cpp");
        var callerUri = MakeUri("src/main.cpp");

        using var originDoc = JsonDocument.Parse($$"""
        {
          "name": "Compute(int)",
          "kind": 12,
          "uri": "{{originUri}}",
          "range": { "start": { "line": 10, "character": 0 }, "end": { "line": 20, "character": 1 } },
          "selectionRange": { "start": { "line": 10, "character": 4 }, "end": { "line": 10, "character": 11 } }
        }
        """);
        Assert.That(CallHierarchyNormalizer.TryParseNode(originDoc.RootElement, TestRoot, DefaultPolicy, 1, null, out var origin), Is.True);

        // Same display name "Helper" at two different selection ranges (overloads) + 1 non-callable variable (kind 13) + 1 self recursion
        using var incomingDoc = JsonDocument.Parse($$"""
        [
          {
            "from": {
              "name": "Compute(int)",
              "kind": 12,
              "uri": "{{originUri}}",
              "range": { "start": { "line": 10, "character": 0 }, "end": { "line": 20, "character": 1 } },
              "selectionRange": { "start": { "line": 10, "character": 4 }, "end": { "line": 10, "character": 11 } }
            },
            "fromRanges": [
              { "start": { "line": 15, "character": 4 }, "end": { "line": 15, "character": 11 } },
              { "start": { "line": 16, "character": 4 }, "end": { "line": 16, "character": 11 } }
            ]
          },
          {
            "from": {
              "name": "g_var",
              "kind": 13,
              "uri": "{{callerUri}}",
              "range": { "start": { "line": 1, "character": 0 }, "end": { "line": 1, "character": 10 } },
              "selectionRange": { "start": { "line": 1, "character": 0 }, "end": { "line": 1, "character": 5 } }
            },
            "fromRanges": [
              { "start": { "line": 1, "character": 0 }, "end": { "line": 1, "character": 5 } }
            ]
          },
          {
            "from": {
              "name": "Helper(int)",
              "kind": 6,
              "uri": "{{callerUri}}",
              "range": { "start": { "line": 5, "character": 0 }, "end": { "line": 9, "character": 1 } },
              "selectionRange": { "start": { "line": 5, "character": 4 }, "end": { "line": 5, "character": 10 } }
            },
            "fromRanges": [
              { "start": { "line": 6, "character": 4 }, "end": { "line": 6, "character": 11 } }
            ]
          },
          {
            "from": {
              "name": "Helper(double)",
              "kind": 6,
              "uri": "{{callerUri}}",
              "range": { "start": { "line": 20, "character": 0 }, "end": { "line": 25, "character": 1 } },
              "selectionRange": { "start": { "line": 20, "character": 4 }, "end": { "line": 20, "character": 10 } }
            },
            "fromRanges": [
              { "start": { "line": 22, "character": 4 }, "end": { "line": 22, "character": 11 } }
            ]
          }
        ]
        """);

        var (side, selfCount) = CallHierarchyNormalizer.NormalizeSide(
            incomingDoc.RootElement,
            CallHierarchyDirection.Incoming,
            origin,
            TestRoot,
            DefaultPolicy,
            sessionGeneration: 1,
            CancellationToken.None);

        Assert.That(selfCount, Is.EqualTo(2));
        Assert.That(side.VisibleNodes.Count, Is.EqualTo(2));
        Assert.That(side.VisibleEdges.Count, Is.EqualTo(2));
        Assert.That(side.VisibleEdges[0].CallSiteUri, Is.EqualTo(callerUri));
        Assert.That(side.Completion, Is.EqualTo(CallHierarchyCompletionKind.Complete));
    }

    [Test]
    public void NormalizeSideSetsOriginUriAsCallSiteUriForOutgoingCalls()
    {
        var originUri = MakeUri("src/origin.cs");
        var calleeUri = MakeUri("src/callee.cs");

        using var originDoc = JsonDocument.Parse($$"""
        {
          "name": "Run()",
          "kind": 6,
          "uri": "{{originUri}}",
          "range": { "start": { "line": 1, "character": 0 }, "end": { "line": 10, "character": 1 } },
          "selectionRange": { "start": { "line": 1, "character": 4 }, "end": { "line": 1, "character": 7 } }
        }
        """);
        Assert.That(CallHierarchyNormalizer.TryParseNode(originDoc.RootElement, TestRoot, DefaultPolicy, 1, null, out var origin), Is.True);

        using var outgoingDoc = JsonDocument.Parse($$"""
        [
          {
            "to": {
              "name": "Execute()",
              "kind": 6,
              "uri": "{{calleeUri}}",
              "range": { "start": { "line": 3, "character": 0 }, "end": { "line": 8, "character": 1 } },
              "selectionRange": { "start": { "line": 3, "character": 4 }, "end": { "line": 3, "character": 11 } }
            },
            "fromRanges": [
              { "start": { "line": 5, "character": 8 }, "end": { "line": 5, "character": 15 } }
            ]
          }
        ]
        """);

        var (side, _) = CallHierarchyNormalizer.NormalizeSide(
            outgoingDoc.RootElement,
            CallHierarchyDirection.Outgoing,
            origin,
            TestRoot,
            DefaultPolicy,
            sessionGeneration: 1,
            CancellationToken.None);

        Assert.That(side.VisibleEdges.Count, Is.EqualTo(1));
        Assert.That(side.VisibleEdges[0].CallSiteUri, Is.EqualTo(originUri));
    }

    [Test]
    public void NormalizeSideDistinguishesDisplayCappedFromResponseTruncated()
    {
        var originUri = MakeUri("src/origin.cpp");
        using var originDoc = JsonDocument.Parse($$"""
        {
          "name": "Hub",
          "kind": 12,
          "uri": "{{originUri}}",
          "range": { "start": { "line": 0, "character": 0 }, "end": { "line": 5, "character": 1 } },
          "selectionRange": { "start": { "line": 0, "character": 4 }, "end": { "line": 0, "character": 7 } }
        }
        """);
        Assert.That(CallHierarchyNormalizer.TryParseNode(originDoc.RootElement, TestRoot, DefaultPolicy, 1, null, out var origin), Is.True);

        // 15 distinct callers -> DisplayCapped (12 visible, 3 overflow)
        var items15 = string.Join(",", Enumerable.Range(1, 15).Select(i => $$"""
        {
          "from": {
            "name": "Caller{{i}}",
            "kind": 12,
            "uri": "{{MakeUri($"src/f{i}.cpp")}}",
            "range": { "start": { "line": {{i}}, "character": 0 }, "end": { "line": {{i}}, "character": 20 } },
            "selectionRange": { "start": { "line": {{i}}, "character": 4 }, "end": { "line": {{i}}, "character": 12 } }
          },
          "fromRanges": [ { "start": { "line": {{i}}, "character": 4 }, "end": { "line": {{i}}, "character": 12 } } ]
        }
        """));
        using var doc15 = JsonDocument.Parse($"[{items15}]");
        var (capped, _) = CallHierarchyNormalizer.NormalizeSide(
            doc15.RootElement, CallHierarchyDirection.Incoming, origin, TestRoot, DefaultPolicy, 1, CancellationToken.None);

        Assert.That(capped.Completion, Is.EqualTo(CallHierarchyCompletionKind.DisplayCapped));
        Assert.That(capped.VisibleNodes.Count, Is.EqualTo(CallHierarchyLimits.MaxDisplayNodesPerSide));
        Assert.That(capped.OverflowCount, Is.EqualTo(3));
        Assert.That(capped.TotalMatchedCount, Is.EqualTo(15));

        // 305 distinct callers -> ResponseTruncated (> 300 scan cap)
        var items305 = string.Join(",", Enumerable.Range(1, 305).Select(i => $$"""
        {
          "from": {
            "name": "Caller{{i}}",
            "kind": 12,
            "uri": "{{MakeUri($"src/f{i}.cpp")}}",
            "range": { "start": { "line": {{i}}, "character": 0 }, "end": { "line": {{i}}, "character": 20 } },
            "selectionRange": { "start": { "line": {{i}}, "character": 4 }, "end": { "line": {{i}}, "character": 12 } }
          },
          "fromRanges": [ { "start": { "line": {{i}}, "character": 4 }, "end": { "line": {{i}}, "character": 12 } } ]
        }
        """));
        using var doc305 = JsonDocument.Parse($"[{items305}]");
        var (truncated, _) = CallHierarchyNormalizer.NormalizeSide(
            doc305.RootElement, CallHierarchyDirection.Incoming, origin, TestRoot, DefaultPolicy, 1, CancellationToken.None);

        Assert.That(truncated.Completion, Is.EqualTo(CallHierarchyCompletionKind.ResponseTruncated));
        Assert.That(truncated.VisibleNodes.Count, Is.EqualTo(CallHierarchyLimits.MaxDisplayNodesPerSide));
    }

    [Test]
    public void NormalizeSideDropsMissingFromRangesAsPartialAndPopulatesCallSiteStamp()
    {
        var originUri = MakeUri("src/origin.cs");
        var validCalleeUri = MakeUri("src/valid.cs");
        var missingRangeCalleeUri = MakeUri("src/missing.cs");
        var originStamp = new SourceStamp(100, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var callerStamp = new SourceStamp(200, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        using var originDoc = JsonDocument.Parse($$"""
        {
          "name": "Run()",
          "kind": 6,
          "uri": "{{originUri}}",
          "range": { "start": { "line": 1, "character": 0 }, "end": { "line": 10, "character": 1 } },
          "selectionRange": { "start": { "line": 1, "character": 4 }, "end": { "line": 1, "character": 7 } }
        }
        """);
        Assert.That(CallHierarchyNormalizer.TryParseNode(originDoc.RootElement, TestRoot, DefaultPolicy, 1, _ => originStamp, out var origin), Is.True);

        using var outgoingDoc = JsonDocument.Parse($$"""
        [
          {
            "to": {
              "name": "ValidTarget()",
              "kind": 6,
              "uri": "{{validCalleeUri}}",
              "range": { "start": { "line": 2, "character": 0 }, "end": { "line": 6, "character": 1 } },
              "selectionRange": { "start": { "line": 2, "character": 4 }, "end": { "line": 2, "character": 15 } }
            },
            "fromRanges": [
              { "start": { "line": 4, "character": 8 }, "end": { "line": 4, "character": 19 } }
            ]
          },
          {
            "to": {
              "name": "MissingRangesTarget()",
              "kind": 6,
              "uri": "{{missingRangeCalleeUri}}",
              "range": { "start": { "line": 9, "character": 0 }, "end": { "line": 12, "character": 1 } },
              "selectionRange": { "start": { "line": 9, "character": 4 }, "end": { "line": 9, "character": 23 } }
            },
            "fromRanges": []
          }
        ]
        """);

        var (outgoingSide, _) = CallHierarchyNormalizer.NormalizeSide(
            outgoingDoc.RootElement, CallHierarchyDirection.Outgoing, origin, TestRoot, DefaultPolicy, 1,
            CancellationToken.None, _ => callerStamp);

        Assert.That(outgoingSide.VisibleNodes.Count, Is.EqualTo(1));
        Assert.That(outgoingSide.VisibleNodes[0].DisplayLabel, Is.EqualTo("ValidTarget()"));
        Assert.That(outgoingSide.VisibleEdges[0].CallSiteUri, Is.EqualTo(originUri));
        Assert.That(outgoingSide.VisibleEdges[0].CallSiteStamp, Is.EqualTo(originStamp));
        Assert.That(outgoingSide.Completion, Is.EqualTo(CallHierarchyCompletionKind.Partial));

        // Incoming CallSiteStamp comes from the caller (neighbor) node
        using var incomingDoc = JsonDocument.Parse($$"""
        [
          {
            "from": {
              "name": "CallerFunc()",
              "kind": 6,
              "uri": "{{validCalleeUri}}",
              "range": { "start": { "line": 2, "character": 0 }, "end": { "line": 6, "character": 1 } },
              "selectionRange": { "start": { "line": 2, "character": 4 }, "end": { "line": 2, "character": 14 } }
            },
            "fromRanges": [
              { "start": { "line": 3, "character": 4 }, "end": { "line": 3, "character": 7 } }
            ]
          }
        ]
        """);
        var (incomingSide, _) = CallHierarchyNormalizer.NormalizeSide(
            incomingDoc.RootElement, CallHierarchyDirection.Incoming, origin, TestRoot, DefaultPolicy, 1,
            CancellationToken.None, _ => callerStamp);
        Assert.That(incomingSide.VisibleEdges[0].CallSiteStamp, Is.EqualTo(callerStamp));
    }

    [Test]
    public void NormalizeDisplayLabelStripsParametersAndReturnType()
    {
        Assert.That(CallHierarchyNormalizer.NormalizeDisplayLabel("void Foo::Bar(int x, double y)", null), Is.EqualTo("Foo::Bar(...)"));
        Assert.That(CallHierarchyNormalizer.NormalizeDisplayLabel("MyMethod(string)", null), Is.EqualTo("MyMethod(...)"));
        Assert.That(CallHierarchyNormalizer.NormalizeDisplayLabel("SimpleFunc", null), Is.EqualTo("SimpleFunc"));
    }
}
