using System.Diagnostics;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Operations;

internal sealed record CallHierarchyJumpTarget(
    SourcePath Path,
    int Line,
    int Column,
    int StartOffset,
    int Length,
    bool IsStale);

internal sealed record CallHierarchyJumpResolution(
    bool Succeeded,
    CallHierarchyJumpTarget? Target,
    string? Message = null);

internal enum CallHierarchyCancelReason
{
    None,
    PreemptedByNavigation,
    Superseded,
    UserClosed,
    WorkspaceChanged
}

internal sealed partial class AppOperations
{
    private sealed class CallHierarchyRequestState(CancellationTokenSource cts) : IDisposable
    {
        private int _reason;
        public CancellationTokenSource Cts { get; } = cts;
        public CallHierarchyCancelReason CancelReason => (CallHierarchyCancelReason)Volatile.Read(ref _reason);

        public void Cancel(CallHierarchyCancelReason reason)
        {
            Interlocked.CompareExchange(ref _reason, (int)reason, (int)CallHierarchyCancelReason.None);
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => Cts.Dispose();
    }

    private readonly SemaphoreSlim _callHierarchySlot = new(1, 1);
    private readonly OperationIdentity _callHierarchyRequestIds = new();
    private CallHierarchyRequestState? _callHierarchyRequest;
    private SemanticLanguage? _activeCallHierarchyLanguage;
    private Task _activeCallHierarchyWork = Task.CompletedTask;
    private readonly List<Task> _retiredCallHierarchyWork = [];

    internal Task PendingCallHierarchyWork => _retiredCallHierarchyWork.Count == 0
        ? _activeCallHierarchyWork
        : Task.WhenAll(_retiredCallHierarchyWork.Append(_activeCallHierarchyWork).ToArray());

    internal void CancelActiveCallHierarchy(SemanticLanguage? language = null, CallHierarchyCancelReason reason = CallHierarchyCancelReason.None)
    {
        if (language is not null && _activeCallHierarchyLanguage is { } active && active != language)
            return;
        var request = Interlocked.Exchange(ref _callHierarchyRequest, null);
        request?.Cancel(reason);
    }

    private static CallHierarchyQueryResult CreateCancelledResult(CallHierarchyRequestState request) =>
        new(CallHierarchyCompletionKind.Cancelled, null,
            request.CancelReason == CallHierarchyCancelReason.PreemptedByNavigation
                ? "定義ジャンプ／参照検索を優先したためコール階層取得を中断しました。更新または F2 で再取得できます。"
                : null);

    internal bool SupportsCallHierarchyForFile(string? filePath) =>
        filePath is not null && SemanticNavigationCoordinator.LanguageOf(filePath) is not null;

    internal Task<CallHierarchyQueryResult> QueryCallHierarchyAsync(
        WorkspaceState owner,
        LoadedFile file,
        int offset,
        long revision,
        Func<bool>? isPanelOpen = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(file);

        if (_tabs?.ActiveTab is { IsVirtual: true })
        {
            return Task.FromResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "仮想タブではコール階層を表示できません。実ファイルタブで実行してください。"));
        }

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner)
            || !owner.CanSearch || owner.ResolvedPath is not { } root)
        {
            return Task.FromResult(new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null));
        }

        if (SemanticNavigationCoordinator.LanguageOf(file.Path.FullPath) is not { } language)
        {
            return Task.FromResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "このファイル形式はコール階層に対応していません（C/C++・C# が対象です）。"));
        }

        if (SemanticOptions is not { } options || options.Executable(language) is not { } executable)
        {
            var hint = language == SemanticLanguage.Cpp
                ? "C/C++ のコール階層を表示するには clangd と compile_commands.json（または推定設定）を有効にしてください。"
                : "C# のコール階層を表示するには Roslyn 言語サーバーが利用可能である必要があります。";
            return Task.FromResult(new CallHierarchyQueryResult(CallHierarchyCompletionKind.Unsupported, null, hint));
        }

        string? csharpProject = null;
        if (language == SemanticLanguage.CSharp)
        {
            csharpProject = options.CSharpProject ?? SemanticNavigationCoordinator.FindProject(root.FullPath);
            if (csharpProject is null)
            {
                return Task.FromResult(new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.Unsupported, null,
                    "ワークスペース内に一意の C# ソリューションまたはプロジェクトが見つかりません。"));
            }
        }

        CancelActiveCallHierarchy(reason: CallHierarchyCancelReason.Superseded);
        var requestState = new CallHierarchyRequestState(CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct));
        _callHierarchyRequest = requestState;
        _activeCallHierarchyLanguage = language;
        var requestId = _callHierarchyRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunCallHierarchyFromPositionAsync(
            owner, root, file, offset, revision, language, executable, csharpProject,
            epoch, contentEpoch, requestId, isPanelOpen, requestState);
        TrackCallHierarchyWork(task);
        return task;
    }

    internal Task<CallHierarchyQueryResult> SwitchCallHierarchyOriginAsync(
        WorkspaceState owner,
        CallHierarchyNode node,
        long expectedSessionGeneration,
        Func<bool>? isPanelOpen = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(node);

        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner)
            || !owner.CanSearch || owner.ResolvedPath is not { } root)
        {
            return Task.FromResult(new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null));
        }

        var language = SemanticNavigationCoordinator.LanguageOf(node.CanonicalPath) ?? _activeCallHierarchyLanguage;
        if (language is null)
        {
            return Task.FromResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "対象シンボルの言語はコール階層に対応していません。"));
        }

        if (SemanticOptions is not { } options || options.Executable(language.Value) is not { } executable)
        {
            return Task.FromResult(new CallHierarchyQueryResult(
                CallHierarchyCompletionKind.Unsupported, null,
                "言語サーバーが構成されていないためコール階層を取得できません。"));
        }

        string? csharpProject = null;
        if (language.Value == SemanticLanguage.CSharp)
        {
            csharpProject = options.CSharpProject ?? SemanticNavigationCoordinator.FindProject(root.FullPath);
            if (csharpProject is null)
            {
                return Task.FromResult(new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.Unsupported, null,
                    "ワークスペース内に一意の C# ソリューションまたはプロジェクトが見つかりません。"));
            }
        }

        CancelActiveCallHierarchy(reason: CallHierarchyCancelReason.Superseded);
        var requestState = new CallHierarchyRequestState(CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct));
        _callHierarchyRequest = requestState;
        _activeCallHierarchyLanguage = language.Value;
        var requestId = _callHierarchyRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunCallHierarchyFromItemAsync(
            owner, root, node, expectedSessionGeneration, language.Value, executable, csharpProject,
            epoch, contentEpoch, requestId, isPanelOpen, requestState);
        TrackCallHierarchyWork(task);
        return task;
    }

    private void TrackCallHierarchyWork(Task task)
    {
        _retiredCallHierarchyWork.RemoveAll(static t => t.IsCompleted);
        if (!_activeCallHierarchyWork.IsCompleted)
            _retiredCallHierarchyWork.Add(_activeCallHierarchyWork);
        _activeCallHierarchyWork = task;
    }

    private async Task<CallHierarchyQueryResult> RunCallHierarchyFromPositionAsync(
        WorkspaceState owner,
        SourcePath root,
        LoadedFile file,
        int offset,
        long revision,
        SemanticLanguage language,
        string executable,
        string? csharpProject,
        long epoch,
        long contentEpoch,
        long requestId,
        Func<bool>? isPanelOpen,
        CallHierarchyRequestState requestState)
    {
        var watch = AppLog.IsEnabled(LogLevels.Info) || AppLog.IsEnabled(LogLevels.Warn) || AppLog.IsEnabled(LogLevels.Error) ? Stopwatch.StartNew() : null;
        var linked = requestState.Cts;
        var entered = false;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(CallHierarchyLimits.DebounceMilliseconds), _timeProvider, linked.Token).ConfigureAwait(false);
            await _callHierarchySlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            if (_semantic is { } semanticForRetired)
                await semanticForRetired.RetiredLanguageServers.WaitAsync(linked.Token).ConfigureAwait(false);
            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            string originText;
            using (var lease = documents.AcquireReadView(file.Document))
            {
                originText = lease.ReadRangeAsString(0, checked((int)lease.Length), linked.Token);
            }

            CallHierarchyQueryResult result;
            if (language == SemanticLanguage.CSharp)
            {
                if (_semantic is { } semanticForRoslyn)
                    await semanticForRoslyn.RoslynPreparation.WaitAsync(linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return CreateCancelledResult(requestState);

                var roslyn = GetOrCreateRoslyn(owner, root.FullPath, csharpProject!);
                var session = GetLanguageServer(owner, language, () => roslyn.CreateSession(executable));
                var provider = new RoslynCallHierarchyProvider(roslyn, reader);
                result = await provider.QueryFromPositionAsync(
                    session, root, owner.Policy, file.Path, revision, originText, file.Stamp, offset, linked.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                var syntheticMeta = owner.SyntheticDb is { Enabled: true } meta ? meta : null;
                var syntheticPath = syntheticMeta is not null ? owner.SyntheticDatabasePath : null;
                var clangd = GetOrCreateClangd(owner, root.FullPath, SemanticOptions?.CompilationDatabase,
                    syntheticPath, syntheticMeta);
                var session = GetLanguageServer(owner, language, () => clangd.CreateSession(executable));
                var provider = new ClangdCallHierarchyProvider(clangd, reader);
                result = await provider.QueryFromPositionAsync(
                    session, root, owner.Policy, file.Path, revision, originText, file.Stamp, offset, linked.Token)
                    .ConfigureAwait(false);
            }

            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            if (result.Snapshot?.PromotedToOfficial == true)
                HandleOfficialDbPromotion(owner);

            // 採用直前の SourceStamp 再検証（外部編集・削除を検出したら破棄）
            if (result.Snapshot is not null)
            {
                var postStamp = await reader.CheckStampAsync(file.Path, linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return CreateCancelledResult(requestState);
                if (postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                {
                    AppLog.Warn("Semantic.Search", $"call hierarchy result discarded due to external edit language={language} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
                    return new CallHierarchyQueryResult(
                        CallHierarchyCompletionKind.Failed, null,
                        "起点ファイルが外部で更新または削除されたため取得結果を破棄しました。再読込後に再取得してください。");
                }
            }

            AppLog.Info("Semantic.Search", $"call hierarchy finished mode=position language={language} status={result.Status} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            AppLog.Info("Semantic.Search", $"call hierarchy cancelled mode=position language={language} reason={requestState.CancelReason} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return CreateCancelledResult(requestState);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Error("Semantic.Search", ex, $"call hierarchy failed mode=position language={language} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, ex.Message);
        }
        finally
        {
            if (entered) _callHierarchySlot.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _callHierarchyRequest, null, requestState), requestState))
                _activeCallHierarchyLanguage = null;
            requestState.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _callHierarchyRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested
            && (isPanelOpen is null || isPanelOpen());
    }

    private async Task<CallHierarchyQueryResult> RunCallHierarchyFromItemAsync(
        WorkspaceState owner,
        SourcePath root,
        CallHierarchyNode node,
        long expectedSessionGeneration,
        SemanticLanguage language,
        string executable,
        string? csharpProject,
        long epoch,
        long contentEpoch,
        long requestId,
        Func<bool>? isPanelOpen,
        CallHierarchyRequestState requestState)
    {
        var watch = AppLog.IsEnabled(LogLevels.Info) || AppLog.IsEnabled(LogLevels.Warn) || AppLog.IsEnabled(LogLevels.Error) ? Stopwatch.StartNew() : null;
        var linked = requestState.Cts;
        var entered = false;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(CallHierarchyLimits.DebounceMilliseconds), _timeProvider, linked.Token).ConfigureAwait(false);
            await _callHierarchySlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            if (_semantic is { } semanticForRetired)
                await semanticForRetired.RetiredLanguageServers.WaitAsync(linked.Token).ConfigureAwait(false);
            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            CallHierarchyQueryResult result;
            if (language == SemanticLanguage.CSharp)
            {
                if (_semantic is { } semanticForRoslyn)
                    await semanticForRoslyn.RoslynPreparation.WaitAsync(linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return CreateCancelledResult(requestState);

                var roslyn = GetOrCreateRoslyn(owner, root.FullPath, csharpProject!);
                var session = GetLanguageServer(owner, language, () => roslyn.CreateSession(executable));
                var provider = new RoslynCallHierarchyProvider(roslyn, reader);
                result = await provider.QueryFromItemAsync(
                    session, root, owner.Policy, node, expectedSessionGeneration, linked.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                var syntheticMeta = owner.SyntheticDb is { Enabled: true } meta ? meta : null;
                var syntheticPath = syntheticMeta is not null ? owner.SyntheticDatabasePath : null;
                var clangd = GetOrCreateClangd(owner, root.FullPath, SemanticOptions?.CompilationDatabase,
                    syntheticPath, syntheticMeta);
                var session = GetLanguageServer(owner, language, () => clangd.CreateSession(executable));
                var provider = new ClangdCallHierarchyProvider(clangd, reader);
                result = await provider.QueryFromItemAsync(
                    session, root, owner.Policy, node, expectedSessionGeneration, linked.Token)
                    .ConfigureAwait(false);
            }

            if (!CanAdopt())
                return CreateCancelledResult(requestState);

            if (result.Snapshot?.PromotedToOfficial == true)
                HandleOfficialDbPromotion(owner);

            // 採用直前の SourceStamp 再検証（ワークスペース内ファイルの外部編集・削除を検出したら破棄）
            if (result.Snapshot is { Origin.IsWithinWorkspace: true } snap)
            {
                var itemPath = SourcePath.Create(snap.Origin.CanonicalPath, LspFilePath.Resolve(root.FullPath));
                var postStamp = await reader.CheckStampAsync(itemPath, linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return CreateCancelledResult(requestState);
                if (postStamp.Status != OperationStatus.Success || postStamp.Value != snap.OriginStamp)
                {
                    AppLog.Warn("Semantic.Search", $"call hierarchy result discarded due to external edit language={language} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
                    return new CallHierarchyQueryResult(
                        CallHierarchyCompletionKind.Failed, null,
                        "起点ファイルが外部で更新または削除されたため取得結果を破棄しました。再読込後に再取得してください。");
                }
            }

            AppLog.Info("Semantic.Search", $"call hierarchy finished mode=item language={language} status={result.Status} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            AppLog.Info("Semantic.Search", $"call hierarchy cancelled mode=item language={language} reason={requestState.CancelReason} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return CreateCancelledResult(requestState);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Error("Semantic.Search", ex, $"call hierarchy failed mode=item language={language} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, ex.Message);
        }
        finally
        {
            if (entered) _callHierarchySlot.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _callHierarchyRequest, null, requestState), requestState))
                _activeCallHierarchyLanguage = null;
            requestState.Dispose();
        }

        bool CanAdopt() => !_stopping
            && !_isBranchSwitching
            && ReferenceEquals(Workspace, owner)
            && owner.Epoch == epoch
            && owner.ContentEpoch == contentEpoch
            && _callHierarchyRequestIds.Current == requestId
            && !linked.IsCancellationRequested
            && !owner.Token.IsCancellationRequested
            && (isPanelOpen is null || isPanelOpen());
    }

    internal async Task<CallHierarchyJumpResolution> ResolveCallHierarchyJumpAsync(
        WorkspaceState owner,
        string targetUri,
        LspRange range,
        string positionEncoding,
        SourceStamp? expectedStamp = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_stopping || _isBranchSwitching || !ReferenceEquals(Workspace, owner) || owner.ResolvedPath is not { } root)
            return new CallHierarchyJumpResolution(false, null, "ワークスペースが利用できません。");

        if (!LspFilePath.TryFromUri(targetUri, out var rawPath))
            return new CallHierarchyJumpResolution(false, null, "参照先のパスを解決できませんでした。");

        var canonicalRoot = LspFilePath.Resolve(root.FullPath);
        var canonicalPath = LspFilePath.Resolve(rawPath);
        if (!LspFilePath.IsWithin(canonicalRoot, canonicalPath))
            return new CallHierarchyJumpResolution(false, null, "ワークスペース外のファイルにはジャンプできません。");

        var relPath = Path.GetRelativePath(canonicalRoot, canonicalPath);
        if (IsExcludedRelativePath(owner.Policy, relPath))
            return new CallHierarchyJumpResolution(false, null, "除外対象のファイルにはジャンプできません。");

        if (!File.Exists(canonicalPath))
            return new CallHierarchyJumpResolution(false, null, "対象ファイルが見つかりません。");

        var sourcePath = SourcePath.Create(canonicalPath, canonicalRoot);
        var stampResult = await reader.CheckStampAsync(sourcePath, ct).ConfigureAwait(false);
        if (stampResult.Status != OperationStatus.Success)
            return new CallHierarchyJumpResolution(false, null, "対象ファイルを読み取れません。");

        if (expectedStamp is { } expected && expected != stampResult.Value)
            return new CallHierarchyJumpResolution(
                false, null,
                "対象ファイルが外部で更新されたためジャンプを中止しました。コール階層を再取得してください。");

        var read = await CallHierarchyLspQuery.ReadTextWithStampAsync(
            reader, sourcePath, ct, expectedStamp: stampResult.Value).ConfigureAwait(false);
        if (read is null)
            return new CallHierarchyJumpResolution(
                false, null,
                "対象ファイルを読み取れないか、読込中に外部更新されました。コール階層を再取得してください。");

        var lspText = new LspSourceText(read.Text);
        if (lspText.TryRange(range.Start, range.End, positionEncoding, out var textRange))
        {
            return new CallHierarchyJumpResolution(
                true,
                new CallHierarchyJumpTarget(
                    sourcePath,
                    checked((int)textRange.Start.Line),
                    checked((int)textRange.Start.Column),
                    checked((int)textRange.Offset),
                    checked((int)textRange.Length),
                    IsStale: false));
        }

        return new CallHierarchyJumpResolution(
            false, null,
            "対象位置が現在のファイル範囲外のためジャンプを中止しました。コール階層を再取得してください。");
    }

    private static bool IsExcludedRelativePath(ExclusionPolicy policy, string relativePath)
    {
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (policy.IsExcludedDirectory(segments[i]))
                return true;
        }
        return false;
    }
}
