using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;

namespace CodeView.Navigation.CallHierarchy;

internal enum RoslynCallHierarchySupportMode
{
    Full,
    PartialWithNotice,
    Unsupported
}

internal sealed class RoslynCallHierarchyProvider(
    RoslynNavigation roslyn,
    FileReader files,
    RoslynCallHierarchySupportMode supportMode = RoslynCallHierarchySupportMode.PartialWithNotice) : ICallHierarchyProvider
{
    public async Task<CallHierarchyQueryResult> QueryFromPositionAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        SourcePath originPath,
        long revision,
        string originText,
        SourceStamp originStamp,
        int offset,
        CancellationToken ct)
    {
        if (supportMode == RoslynCallHierarchySupportMode.Unsupported)
        {
            return new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "Roslyn の解析制限により、現在 C# のコール階層表示には未対応です（C/C++ のみ対応）。");
        }

        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        var canonicalSource = LspFilePath.Resolve(originPath.FullPath);
        var uri = new Uri(canonicalSource).AbsoluteUri;
        var sourceText = new LspSourceText(originText);

        return await session.UseAsync(async (transport, hardToken) =>
        {
            if (!session.SupportsCallHierarchy)
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Unsupported, null, "Roslyn がコール階層に対応していません。");

            // プロジェクト初期化待機（最大 8 秒）は 12 秒ソフトタイムアウト予算から分離する
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            var loaded = await roslyn.WaitForProjectAsync(initCts.Token).ConfigureAwait(false);

            using var softCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            softCts.CancelAfter(CallHierarchyLimits.RequestTimeout);
            var softToken = softCts.Token;

            try
            {
                await session.SynchronizeAsync(transport, uri, "csharp", revision, originText, softToken).ConfigureAwait(false);
                var (context, label, contextIsPartial) = loaded
                    ? await RoslynNavigation.GetProjectContextAsync(transport, uri, softToken).ConfigureAwait(false)
                    : (null, null, true);

                var caretPos = sourceText.PositionAt(offset, session.PositionEncoding);
                var prepareJson = await CallHierarchyLspQuery.PrepareAsync(transport, uri, caretPos, context, softToken)
                    .ConfigureAwait(false);
                var (originNode, isAmbiguous) = CallHierarchyNormalizer.SelectPrepareItem(
                    prepareJson, caretPos, canonicalRoot, policy, session.SessionGeneration, TryReadStampSync);
                if (originNode is null)
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);

                originNode = originNode with { CapturedStamp = originStamp };
                return await FetchNeighborsAndBuildSnapshotAsync(
                    transport, session, originNode, canonicalRoot, policy, originStamp,
                    loaded, contextIsPartial, isAmbiguous, softToken).ConfigureAwait(false);
            }
            catch (LspMessageTooLargeException error)
            {
                AppLog.Warn("Semantic.Roslyn", $"call hierarchy response too large actualBytes={error.ActualLength}");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "LSP 応答がサイズ上限を超えたため表示を打ち切りました。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && softCts.IsCancellationRequested && !hardToken.IsCancellationRequested)
            {
                AppLog.Warn("Semantic.Roslyn", "call hierarchy request timed out after 12s");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "コール階層の取得が制限時間（12 秒）を超えたため打ち切りました。");
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<CallHierarchyQueryResult> QueryFromItemAsync(
        LanguageServerSession session,
        SourcePath root,
        ExclusionPolicy policy,
        CallHierarchyNode originItem,
        long expectedSessionGeneration,
        CancellationToken ct)
    {
        if (supportMode == RoslynCallHierarchySupportMode.Unsupported)
        {
            return new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "Roslyn の解析制限により、現在 C# のコール階層表示には未対応です（C/C++ のみ対応）。");
        }

        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        var targetFileChanged = false;
        SourceStamp currentStamp = originItem.CapturedStamp ?? default;
        string? refreshedText = null;
        if (originItem.IsWithinWorkspace && File.Exists(originItem.CanonicalPath))
        {
            var itemPath = SourcePath.Create(originItem.CanonicalPath, canonicalRoot);
            var stampResult = await files.CheckStampAsync(itemPath, ct).ConfigureAwait(false);
            if (stampResult.Status != OperationStatus.Success)
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, "対象ファイルを読み取れません。");
            currentStamp = stampResult.Value;
            if (originItem.CapturedStamp is null || originItem.CapturedStamp.Value != currentStamp)
            {
                targetFileChanged = true;
                var read = await CallHierarchyLspQuery.ReadTextWithStampAsync(files, itemPath, ct, expectedStamp: currentStamp).ConfigureAwait(false);
                if (read is null)
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, "対象ファイルを読み取れません。");
                refreshedText = read.Text;
                currentStamp = read.Stamp;
            }
        }
        else if (originItem.IsWithinWorkspace && !File.Exists(originItem.CanonicalPath))
        {
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, "対象ファイルが見つかりません。");
        }

        return await session.UseAsync(async (transport, hardToken) =>
        {
            if (!session.SupportsCallHierarchy)
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Unsupported, null, "Roslyn がコール階層に対応していません。");

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            var loaded = await roslyn.WaitForProjectAsync(initCts.Token).ConfigureAwait(false);

            using var softCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            softCts.CancelAfter(CallHierarchyLimits.RequestTimeout);
            var softToken = softCts.Token;

            try
            {
                var generationMismatch = session.SessionGeneration != expectedSessionGeneration
                    || session.SessionGeneration != originItem.SessionGeneration;
                var mustReprepare = generationMismatch || targetFileChanged;
                var activeNode = originItem;
                var isAmbiguous = false;
                var contextIsPartial = false;

                if (mustReprepare)
                {
                    var (prepared, ambiguous, ctxPartial) = await ReprepareFromNodeAsync(
                        transport, session, originItem, canonicalRoot, policy, refreshedText, currentStamp, loaded, softToken)
                        .ConfigureAwait(false);
                    if (prepared is null)
                        return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);
                    activeNode = prepared;
                    isAmbiguous = ambiguous;
                    contextIsPartial = ctxPartial;
                }

                try
                {
                    return await FetchNeighborsAndBuildSnapshotAsync(
                        transport, session, activeNode, canonicalRoot, policy, currentStamp,
                        loaded, contextIsPartial, isAmbiguous, softToken).ConfigureAwait(false);
                }
                catch (LspRequestException) when (!mustReprepare)
                {
                    var (prepared, ambiguous, ctxPartial) = await ReprepareFromNodeAsync(
                        transport, session, originItem, canonicalRoot, policy, refreshedText, currentStamp, loaded, softToken)
                        .ConfigureAwait(false);
                    if (prepared is null)
                        return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);
                    return await FetchNeighborsAndBuildSnapshotAsync(
                        transport, session, prepared, canonicalRoot, policy, currentStamp,
                        loaded, ctxPartial, ambiguous, softToken).ConfigureAwait(false);
                }
            }
            catch (LspMessageTooLargeException error)
            {
                AppLog.Warn("Semantic.Roslyn", $"call hierarchy response too large actualBytes={error.ActualLength}");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "LSP 応答がサイズ上限を超えたため表示を打ち切りました。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && softCts.IsCancellationRequested && !hardToken.IsCancellationRequested)
            {
                AppLog.Warn("Semantic.Roslyn", "call hierarchy request timed out after 12s");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "コール階層の取得が制限時間（12 秒）を超えたため打ち切りました。");
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<(CallHierarchyNode? Node, bool IsAmbiguous, bool ContextIsPartial)> ReprepareFromNodeAsync(
        LspTransport transport,
        LanguageServerSession session,
        CallHierarchyNode node,
        string canonicalRoot,
        ExclusionPolicy policy,
        string? alreadyLoadedText,
        SourceStamp currentStamp,
        bool loaded,
        CancellationToken ct)
    {
        var text = alreadyLoadedText;
        var stamp = currentStamp;
        if (text is null && File.Exists(node.CanonicalPath))
        {
            var read = await CallHierarchyLspQuery.ReadTextWithStampAsync(
                files, SourcePath.Create(node.CanonicalPath, canonicalRoot), ct,
                expectedStamp: stamp != default ? stamp : null).ConfigureAwait(false);
            if (read is not null)
            {
                text = read.Text;
                stamp = read.Stamp;
            }
        }
        var uri = File.Exists(node.CanonicalPath) ? new Uri(node.CanonicalPath).AbsoluteUri : node.RawUri;
        if (text is not null)
        {
            await session.SynchronizeAsync(
                transport, uri, "csharp", stamp.LastWriteUtc.Ticks, text, ct).ConfigureAwait(false);
        }
        var (context, _, contextIsPartial) = loaded
            ? await RoslynNavigation.GetProjectContextAsync(transport, uri, ct).ConfigureAwait(false)
            : (null, null, true);

        var prepareJson = await CallHierarchyLspQuery.PrepareAsync(transport, uri, node.SelectionRange.Start, context, ct)
            .ConfigureAwait(false);
        var (prepared, ambiguous) = CallHierarchyNormalizer.SelectPrepareItem(
            prepareJson, node.SelectionRange.Start, canonicalRoot, policy, session.SessionGeneration, TryReadStampSync);
        if (prepared is not null && stamp != default)
            prepared = prepared with { CapturedStamp = stamp };
        return (prepared, ambiguous, contextIsPartial);
    }

    private async Task<CallHierarchyQueryResult> FetchNeighborsAndBuildSnapshotAsync(
        LspTransport transport,
        LanguageServerSession session,
        CallHierarchyNode originNode,
        string canonicalRoot,
        ExclusionPolicy policy,
        SourceStamp originStamp,
        bool loaded,
        bool contextIsPartial,
        bool isAmbiguous,
        CancellationToken ct)
    {
        var incomingJson = await CallHierarchyLspQuery.GetIncomingCallsAsync(transport, originNode.RawItemJson, ct)
            .ConfigureAwait(false);
        var (incomingSide, selfIn) = CallHierarchyNormalizer.NormalizeSide(
            incomingJson, CallHierarchyDirection.Incoming, originNode, canonicalRoot, policy,
            session.SessionGeneration, ct, TryReadStampSync);

        var outgoingJson = await CallHierarchyLspQuery.GetOutgoingCallsAsync(transport, originNode.RawItemJson, ct)
            .ConfigureAwait(false);
        var (outgoingSide, selfOut) = CallHierarchyNormalizer.NormalizeSide(
            outgoingJson, CallHierarchyDirection.Outgoing, originNode, canonicalRoot, policy,
            session.SessionGeneration, ct, TryReadStampSync);

        var selfCount = Math.Max(selfIn, selfOut);
        var partialReason = roslyn.GetPartialReason(loaded, contextIsPartial);
        if (partialReason is null && isAmbiguous)
            partialReason = "複数候補からカーソル位置に最も狭く一致するシンボルを選択しました（部分結果）。";
        if (partialReason is null && (incomingSide.Completion == CallHierarchyCompletionKind.Partial || outgoingSide.Completion == CallHierarchyCompletionKind.Partial))
            partialReason = incomingSide.TruncationNotice ?? outgoingSide.TruncationNotice;
        if (partialReason is null && supportMode == RoslynCallHierarchySupportMode.PartialWithNotice)
            partialReason = "Roslyn の仕様により一部構文（ラムダ等）の呼び出しが表示されない場合があります。";

        var engineLabel = supportMode == RoslynCallHierarchySupportMode.PartialWithNotice
            ? "Roslyn（一部制限あり）"
            : "Roslyn";

        var snapshot = new CallGraphSnapshot(
            originNode,
            incomingSide,
            outgoingSide,
            selfCount > 0,
            selfCount,
            session.PositionEncoding,
            session.SessionGeneration,
            engineLabel,
            ClangdDatabaseOrigin.None,
            false,
            partialReason is not null,
            partialReason,
            DateTimeOffset.UtcNow,
            originStamp);

        var completion = ClangdCallHierarchyProvider.ResolveOverallCompletion(
            incomingSide.Completion, outgoingSide.Completion, snapshot.IsPartial);
        return new CallHierarchyQueryResult(completion, snapshot, partialReason);
    }

    private SourceStamp? TryReadStampSync(string canonicalPath)
    {
        try
        {
            if (!File.Exists(canonicalPath)) return null;
            var info = new FileInfo(canonicalPath);
            return new SourceStamp(info.Length, info.LastWriteTimeUtc);
        }
        catch { return null; }
    }
}
