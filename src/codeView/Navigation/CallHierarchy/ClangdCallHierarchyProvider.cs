using System.Text.Json;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Resources;

namespace CodeView.Navigation.CallHierarchy;

internal sealed class ClangdCallHierarchyProvider(ClangdNavigation clangd, FileReader files, TimeSpan? indexWaitTimeout = null) : ICallHierarchyProvider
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
        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        var canonicalSource = LspFilePath.Resolve(originPath.FullPath);
        var uri = new Uri(canonicalSource).AbsoluteUri;
        var languageId = ResolveCppLanguageId(canonicalSource);
        var sourceText = new LspSourceText(originText);

        await clangd.RefreshCompilationForSessionAsync(session, ct).ConfigureAwait(false);

        return await session.UseAsync(async (transport, hardToken) =>
        {
            if (!session.SupportsCallHierarchy)
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Unsupported, null, "clangd がコール階層に対応していません。");

            // 索引準備完了待機（最大 8 秒）は 12 秒ソフトタイムアウト予算から分離する
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            await session.SynchronizeAsync(transport, uri, languageId, revision, originText, initCts.Token).ConfigureAwait(false);
            await clangd.WaitForIndexReadyAsync(indexWaitTimeout, initCts.Token).ConfigureAwait(false);

            using var softCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            softCts.CancelAfter(CallHierarchyLimits.RequestTimeout);
            var softToken = softCts.Token;

            try
            {
                var indexWasReady = clangd.IsIndexReady;
                var documentWasReady = clangd.HasCurrentDiagnostics(uri, session.DocumentVersion);
                var caretPos = sourceText.PositionAt(offset, session.PositionEncoding);

                var prepareJson = await CallHierarchyLspQuery.PrepareAsync(transport, uri, caretPos, null, softToken)
                    .ConfigureAwait(false);
                var (originNode, isAmbiguous) = CallHierarchyNormalizer.SelectPrepareItem(
                    prepareJson, caretPos, canonicalRoot, policy, session.SessionGeneration, TryReadStampSync);
                if (originNode is null)
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);

                originNode = originNode with { CapturedStamp = originStamp };
                return await FetchNeighborsAndBuildSnapshotAsync(
                    transport, session, originNode, canonicalRoot, canonicalSource, uri,
                    policy, originStamp, indexWasReady, documentWasReady, isAmbiguous, softToken).ConfigureAwait(false);
            }
            catch (LspMessageTooLargeException error)
            {
                AppLog.Warn("Semantic.Clangd", $"call hierarchy response too large actualBytes={error.ActualLength}");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "LSP 応答がサイズ上限を超えたため表示を打ち切りました。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && softCts.IsCancellationRequested && !hardToken.IsCancellationRequested)
            {
                AppLog.Warn("Semantic.Clangd", "call hierarchy request timed out after 12s");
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
        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        await clangd.RefreshCompilationForSessionAsync(session, ct).ConfigureAwait(false);

        // Verify target file freshness if within workspace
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
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Unsupported, null, "clangd がコール階層に対応していません。");

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardToken);
            await clangd.WaitForIndexReadyAsync(indexWaitTimeout, initCts.Token).ConfigureAwait(false);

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
                var indexWasReady = clangd.IsIndexReady;
                var documentWasReady = clangd.HasCurrentDiagnostics(originItem.RawUri, session.DocumentVersion);

                if (mustReprepare)
                {
                    var (prepared, ambiguous) = await ReprepareFromNodeAsync(
                        transport, session, originItem, canonicalRoot, policy, refreshedText, currentStamp, softToken)
                        .ConfigureAwait(false);
                    if (prepared is null)
                        return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);
                    activeNode = prepared;
                    isAmbiguous = ambiguous;
                }

                try
                {
                    return await FetchNeighborsAndBuildSnapshotAsync(
                        transport, session, activeNode, canonicalRoot, activeNode.CanonicalPath, activeNode.RawUri,
                        policy, currentStamp, indexWasReady, documentWasReady, isAmbiguous, softToken).ConfigureAwait(false);
                }
                catch (LspRequestException) when (!mustReprepare)
                {
                    var (prepared, ambiguous) = await ReprepareFromNodeAsync(
                        transport, session, originItem, canonicalRoot, policy, refreshedText, currentStamp, softToken)
                        .ConfigureAwait(false);
                    if (prepared is null)
                        return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Empty, null);
                    return await FetchNeighborsAndBuildSnapshotAsync(
                        transport, session, prepared, canonicalRoot, prepared.CanonicalPath, prepared.RawUri,
                        policy, currentStamp, indexWasReady, documentWasReady, ambiguous, softToken).ConfigureAwait(false);
                }
            }
            catch (LspMessageTooLargeException error)
            {
                AppLog.Warn("Semantic.Clangd", $"call hierarchy response too large actualBytes={error.ActualLength}");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "LSP 応答がサイズ上限を超えたため表示を打ち切りました。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && softCts.IsCancellationRequested && !hardToken.IsCancellationRequested)
            {
                AppLog.Warn("Semantic.Clangd", "call hierarchy request timed out after 12s");
                return new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.ResponseTruncated, null,
                    "コール階層の取得が制限時間（12 秒）を超えたため打ち切りました。");
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<(CallHierarchyNode? Node, bool IsAmbiguous)> ReprepareFromNodeAsync(
        LspTransport transport,
        LanguageServerSession session,
        CallHierarchyNode node,
        string canonicalRoot,
        ExclusionPolicy policy,
        string? alreadyLoadedText,
        SourceStamp currentStamp,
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
                transport, uri, ResolveCppLanguageId(node.CanonicalPath),
                stamp.LastWriteUtc.Ticks, text, ct).ConfigureAwait(false);
        }
        var prepareJson = await CallHierarchyLspQuery.PrepareAsync(transport, uri, node.SelectionRange.Start, null, ct)
            .ConfigureAwait(false);
        var (prepared, ambiguous) = CallHierarchyNormalizer.SelectPrepareItem(
            prepareJson, node.SelectionRange.Start, canonicalRoot, policy, session.SessionGeneration, TryReadStampSync);
        if (prepared is not null && stamp != default)
            prepared = prepared with { CapturedStamp = stamp };
        return (prepared, ambiguous);
    }

    private async Task<CallHierarchyQueryResult> FetchNeighborsAndBuildSnapshotAsync(
        LspTransport transport,
        LanguageServerSession session,
        CallHierarchyNode originNode,
        string canonicalRoot,
        string canonicalSource,
        string uri,
        ExclusionPolicy policy,
        SourceStamp originStamp,
        bool indexWasReady,
        bool documentWasReady,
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
        var (partialReason, partialCode) = clangd.GetPartialReasonWithCode(canonicalSource, uri, session.DocumentVersion, indexWasReady, documentWasReady);
        if (partialCode is not null)
            AppLog.Warn("Semantic.Clangd", $"partial result op=CallHierarchy reason={partialCode}");
        if (partialReason is null && isAmbiguous)
            partialReason = "複数候補からカーソル位置に最も狭く一致するシンボルを選択しました（部分結果）。";
        if (partialReason is null && (incomingSide.Completion == CallHierarchyCompletionKind.Partial || outgoingSide.Completion == CallHierarchyCompletionKind.Partial))
            partialReason = incomingSide.TruncationNotice ?? outgoingSide.TruncationNotice;

        var engineLabel = clangd.Compilation.Origin == ClangdDatabaseOrigin.Synthetic
            ? "clangd（推定設定）"
            : "clangd";

        var snapshot = new CallGraphSnapshot(
            originNode,
            incomingSide,
            outgoingSide,
            selfCount > 0,
            selfCount,
            session.PositionEncoding,
            session.SessionGeneration,
            engineLabel,
            clangd.Compilation.Origin,
            clangd.Compilation.PromotedToOfficial,
            partialReason is not null,
            partialReason,
            DateTimeOffset.UtcNow,
            originStamp);

        var completion = ResolveOverallCompletion(incomingSide.Completion, outgoingSide.Completion, snapshot.IsPartial);
        return new CallHierarchyQueryResult(completion, snapshot, partialReason);
    }

    internal static CallHierarchyCompletionKind ResolveOverallCompletion(
        CallHierarchyCompletionKind incoming,
        CallHierarchyCompletionKind outgoing,
        bool isPartial)
    {
        if (incoming == CallHierarchyCompletionKind.ResponseTruncated || outgoing == CallHierarchyCompletionKind.ResponseTruncated)
            return CallHierarchyCompletionKind.ResponseTruncated;
        if (isPartial)
            return CallHierarchyCompletionKind.Partial;
        if (incoming == CallHierarchyCompletionKind.DisplayCapped || outgoing == CallHierarchyCompletionKind.DisplayCapped)
            return CallHierarchyCompletionKind.DisplayCapped;
        return CallHierarchyCompletionKind.Complete;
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

    private static string ResolveCppLanguageId(string path) =>
        Path.GetExtension(path).Equals(".c", StringComparison.OrdinalIgnoreCase) ? "c" : "cpp";
}
