using CodeView.Contracts;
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

internal sealed partial class AppOperations
{
    private readonly SemaphoreSlim _callHierarchySlot = new(1, 1);
    private readonly OperationIdentity _callHierarchyRequestIds = new();
    private CancellationTokenSource? _callHierarchyCancellation;
    private SemanticLanguage? _activeCallHierarchyLanguage;
    private Task _activeCallHierarchyWork = Task.CompletedTask;
    private readonly List<Task> _retiredCallHierarchyWork = [];

    internal Task PendingCallHierarchyWork => _retiredCallHierarchyWork.Count == 0
        ? _activeCallHierarchyWork
        : Task.WhenAll(_retiredCallHierarchyWork.Append(_activeCallHierarchyWork).ToArray());

    internal void CancelActiveCallHierarchy(SemanticLanguage? language = null)
    {
        if (language is not null && _activeCallHierarchyLanguage is { } active && active != language)
            return;
        var cts = Interlocked.Exchange(ref _callHierarchyCancellation, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal bool SupportsCallHierarchyForFile(string? filePath) =>
        filePath is not null && LanguageOf(filePath) is not null;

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

        if (LanguageOf(file.Path.FullPath) is not { } language)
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
            csharpProject = options.CSharpProject ?? FindProject(root.FullPath);
            if (csharpProject is null)
            {
                return Task.FromResult(new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.Unsupported, null,
                    "ワークスペース内に一意の C# ソリューションまたはプロジェクトが見つかりません。"));
            }
        }

        CancelActiveCallHierarchy();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _callHierarchyCancellation = linked;
        _activeCallHierarchyLanguage = language;
        var requestId = _callHierarchyRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunCallHierarchyFromPositionAsync(
            owner, root, file, offset, revision, language, executable, csharpProject,
            epoch, contentEpoch, requestId, isPanelOpen, linked);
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

        var language = LanguageOf(node.CanonicalPath) ?? _activeCallHierarchyLanguage;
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
            csharpProject = options.CSharpProject ?? FindProject(root.FullPath);
            if (csharpProject is null)
            {
                return Task.FromResult(new CallHierarchyQueryResult(
                    CallHierarchyCompletionKind.Unsupported, null,
                    "ワークスペース内に一意の C# ソリューションまたはプロジェクトが見つかりません。"));
            }
        }

        CancelActiveCallHierarchy();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _callHierarchyCancellation = linked;
        _activeCallHierarchyLanguage = language.Value;
        var requestId = _callHierarchyRequestIds.Advance();
        var epoch = owner.Epoch;
        var contentEpoch = owner.ContentEpoch;

        var task = RunCallHierarchyFromItemAsync(
            owner, root, node, expectedSessionGeneration, language.Value, executable, csharpProject,
            epoch, contentEpoch, requestId, isPanelOpen, linked);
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
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(CallHierarchyLimits.DebounceMilliseconds), _timeProvider, linked.Token).ConfigureAwait(false);
            await _callHierarchySlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            await _retiredLanguageServers.WaitAsync(linked.Token).ConfigureAwait(false);
            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            string originText;
            using (var lease = documents.AcquireReadView(file.Document))
            {
                originText = lease.ReadRangeAsString(0, checked((int)lease.Length), linked.Token);
            }

            CallHierarchyQueryResult result;
            if (language == SemanticLanguage.CSharp)
            {
                await _roslynPreparation.WaitAsync(linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

                var roslyn = _roslyn ??= new(root.FullPath, csharpProject!);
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
                var clangd = _clangd ??= new(root.FullPath, SemanticOptions?.CompilationDatabase,
                    SemanticCacheRoot, syntheticPath, syntheticMeta);
                var session = GetLanguageServer(owner, language, () => clangd.CreateSession(executable));
                var provider = new ClangdCallHierarchyProvider(clangd, reader);
                result = await provider.QueryFromPositionAsync(
                    session, root, owner.Policy, file.Path, revision, originText, file.Stamp, offset, linked.Token)
                    .ConfigureAwait(false);
            }

            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            if (result.Snapshot?.PromotedToOfficial == true)
                HandleOfficialDbPromotion(owner);

            // 採用直前の SourceStamp 再検証（外部編集を検出したら破棄）
            if (result.Snapshot is not null)
            {
                var postStamp = await reader.CheckStampAsync(file.Path, linked.Token).ConfigureAwait(false);
                if (!CanAdopt() || postStamp.Status != OperationStatus.Success || postStamp.Value != file.Stamp)
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);
            }

            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, ex.Message);
        }
        finally
        {
            if (entered) _callHierarchySlot.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _callHierarchyCancellation, null, linked), linked))
                _activeCallHierarchyLanguage = null;
            linked.Dispose();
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
        CancellationTokenSource linked)
    {
        var entered = false;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(CallHierarchyLimits.DebounceMilliseconds), _timeProvider, linked.Token).ConfigureAwait(false);
            await _callHierarchySlot.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            await _retiredLanguageServers.WaitAsync(linked.Token).ConfigureAwait(false);
            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            CallHierarchyQueryResult result;
            if (language == SemanticLanguage.CSharp)
            {
                await _roslynPreparation.WaitAsync(linked.Token).ConfigureAwait(false);
                if (!CanAdopt())
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

                var roslyn = _roslyn ??= new(root.FullPath, csharpProject!);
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
                var clangd = _clangd ??= new(root.FullPath, SemanticOptions?.CompilationDatabase,
                    SemanticCacheRoot, syntheticPath, syntheticMeta);
                var session = GetLanguageServer(owner, language, () => clangd.CreateSession(executable));
                var provider = new ClangdCallHierarchyProvider(clangd, reader);
                result = await provider.QueryFromItemAsync(
                    session, root, owner.Policy, node, expectedSessionGeneration, linked.Token)
                    .ConfigureAwait(false);
            }

            if (!CanAdopt())
                return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);

            if (result.Snapshot?.PromotedToOfficial == true)
                HandleOfficialDbPromotion(owner);

            // 採用直前の SourceStamp 再検証（ワークスペース内ファイルが外部編集されたら破棄）
            if (result.Snapshot is { Origin.IsWithinWorkspace: true } snap && File.Exists(snap.Origin.CanonicalPath))
            {
                var itemPath = SourcePath.Create(snap.Origin.CanonicalPath, LspFilePath.Resolve(root.FullPath));
                var postStamp = await reader.CheckStampAsync(itemPath, linked.Token).ConfigureAwait(false);
                if (!CanAdopt() || postStamp.Status != OperationStatus.Success || postStamp.Value != snap.OriginStamp)
                    return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);
            }

            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || _stopping || owner.Token.IsCancellationRequested)
        {
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Cancelled, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new CallHierarchyQueryResult(CallHierarchyCompletionKind.Failed, null, ex.Message);
        }
        finally
        {
            if (entered) _callHierarchySlot.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _callHierarchyCancellation, null, linked), linked))
                _activeCallHierarchyLanguage = null;
            linked.Dispose();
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

        var isStale = expectedStamp is { } expected && expected != stampResult.Value;
        var text = await CallHierarchyLspQuery.ReadTextAsync(reader, sourcePath, ct).ConfigureAwait(false);
        if (text is null)
            return new CallHierarchyJumpResolution(false, null, "対象ファイルを読み取れません。");

        var lspText = new LspSourceText(text);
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
                    isStale));
        }

        // ファイル変更等で行/列が範囲外になった場合は先頭へクランプしつつ stale 通知
        return new CallHierarchyJumpResolution(
            true,
            new CallHierarchyJumpTarget(sourcePath, Math.Max(1, range.Start.Line + 1), 1, 0, 0, IsStale: true));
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
