using System.ComponentModel;
using System.Runtime.CompilerServices;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Presentation;

internal sealed class CallFlowPanelViewModel : INotifyPropertyChanged
{
    internal const double DefaultPanelHeight = 240.0;
    internal const double MinPanelHeight = 140.0;
    internal const double MaxPanelHeight = 900.0;
    private const int MaxHistoryDepth = 20;

    private readonly List<CallHierarchyNode> _history = [];
    private int _historyIndex = -1;

    private bool _isOpen;
    private bool _isMaximized;
    private double _savedPanelHeight = DefaultPanelHeight;
    private bool _isLoading;
    private CallGraphSnapshot? _snapshot;
    private string _originDisplayLabel = "";
    private string _engineBadgeText = "";
    private string _statusBannerText = "";
    private string _emptyMessage = "";
    private string _hoveredTooltip = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (SetField(ref _isOpen, value))
                OnPropertyChanged(nameof(ShowSplitter));
        }
    }

    public bool IsMaximized
    {
        get => _isMaximized;
        private set
        {
            if (SetField(ref _isMaximized, value))
            {
                OnPropertyChanged(nameof(ShowSplitter));
                OnPropertyChanged(nameof(MaximizeButtonText));
            }
        }
    }

    public bool ShowSplitter => _isOpen && !_isMaximized;
    public string MaximizeButtonText => _isMaximized ? "元に戻す" : "最大化";

    public double SavedPanelHeight
    {
        get => _savedPanelHeight;
        set => SetField(ref _savedPanelHeight, Math.Clamp(value, MinPanelHeight, MaxPanelHeight));
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetField(ref _isLoading, value))
                OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    public CallGraphSnapshot? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetField(ref _snapshot, value))
            {
                OnPropertyChanged(nameof(HasSnapshot));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(IncomingHeaderText));
                OnPropertyChanged(nameof(OutgoingHeaderText));
            }
        }
    }

    public bool HasSnapshot => _snapshot is not null;
    public bool ShowEmptyState => !_isLoading && _snapshot is null && !string.IsNullOrEmpty(_emptyMessage);

    public string OriginDisplayLabel
    {
        get => _originDisplayLabel;
        private set => SetField(ref _originDisplayLabel, value);
    }

    public string EngineBadgeText
    {
        get => _engineBadgeText;
        private set
        {
            if (SetField(ref _engineBadgeText, value))
                OnPropertyChanged(nameof(HasEngineBadge));
        }
    }

    public bool HasEngineBadge => !string.IsNullOrEmpty(_engineBadgeText);

    public string StatusBannerText
    {
        get => _statusBannerText;
        private set
        {
            if (SetField(ref _statusBannerText, value))
                OnPropertyChanged(nameof(HasStatusBanner));
        }
    }

    public bool HasStatusBanner => !string.IsNullOrEmpty(_statusBannerText);

    public string EmptyMessage
    {
        get => _emptyMessage;
        private set
        {
            if (SetField(ref _emptyMessage, value))
                OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    public string HoveredTooltip
    {
        get => _hoveredTooltip;
        set => SetField(ref _hoveredTooltip, value ?? "");
    }

    public string IncomingHeaderText => _snapshot is null
        ? "呼び出し元"
        : $"呼び出し元 ({_snapshot.Incoming.TotalMatchedCount})";

    public string OutgoingHeaderText => _snapshot is null
        ? "呼び出し先"
        : $"呼び出し先 ({_snapshot.Outgoing.TotalMatchedCount})";

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

    internal void BeginLoading(string? targetLabel = null)
    {
        IsOpen = true;
        IsLoading = true;
        EmptyMessage = "";
        StatusBannerText = "";
        if (!string.IsNullOrWhiteSpace(targetLabel))
            OriginDisplayLabel = targetLabel;
    }

    internal void ApplyResult(CallHierarchyQueryResult result, bool pushHistory = true)
    {
        IsLoading = false;
        if (result.Status == CallHierarchyCompletionKind.Cancelled)
        {
            if (!string.IsNullOrWhiteSpace(result.Notice))
            {
                if (_snapshot is not null)
                    StatusBannerText = result.Notice;
                else
                    EmptyMessage = result.Notice;
            }
            return;
        }

        if (result.Snapshot is { } snap)
        {
            Snapshot = snap;
            OriginDisplayLabel = snap.Origin.DisplayLabel;
            EngineBadgeText = snap.EngineLabel;
            EmptyMessage = "";
            StatusBannerText = BuildStatusBanner(result, snap);

            if (pushHistory)
                PushHistory(snap.Origin);
            return;
        }

        Snapshot = null;
        EngineBadgeText = "";
        StatusBannerText = "";
        EmptyMessage = result.Notice ?? result.Status switch
        {
            CallHierarchyCompletionKind.Empty => "カーソル位置にコール階層の対象となる関数・メソッドが見つかりませんでした。",
            CallHierarchyCompletionKind.Unsupported => "このファイルまたは現在の設定ではコール階層を表示できません。",
            CallHierarchyCompletionKind.ResponseTruncated => "応答サイズまたは制限時間を超過したため表示を打ち切りました。",
            _ => "コール階層の取得に失敗しました。"
        };
    }

    internal void ToggleMaximize()
    {
        if (!IsOpen) return;
        IsMaximized = !IsMaximized;
    }

    internal void RestoreFromMaximize()
    {
        if (IsMaximized)
            IsMaximized = false;
    }

    internal void Close()
    {
        IsOpen = false;
        IsMaximized = false;
        IsLoading = false;
        Snapshot = null;
        OriginDisplayLabel = "";
        EngineBadgeText = "";
        StatusBannerText = "";
        EmptyMessage = "";
        HoveredTooltip = "";
        ClearHistory();
    }

    internal void ClearForWorkspaceOrBranchChange()
    {
        Close();
    }

    internal bool TryStepBack(out CallHierarchyNode? node)
    {
        if (_historyIndex > 0)
        {
            _historyIndex--;
            node = _history[_historyIndex];
            NotifyHistoryChanged();
            return true;
        }
        node = null;
        return false;
    }

    internal bool TryStepForward(out CallHierarchyNode? node)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
        {
            _historyIndex++;
            node = _history[_historyIndex];
            NotifyHistoryChanged();
            return true;
        }
        node = null;
        return false;
    }

    private void PushHistory(CallHierarchyNode origin)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count && _history[_historyIndex].Id == origin.Id)
        {
            _history[_historyIndex] = origin;
            return;
        }

        if (_historyIndex < _history.Count - 1)
            _history.RemoveRange(_historyIndex + 1, _history.Count - (_historyIndex + 1));

        _history.Add(origin);
        if (_history.Count > MaxHistoryDepth)
            _history.RemoveAt(0);
        _historyIndex = _history.Count - 1;
        NotifyHistoryChanged();
    }

    private void ClearHistory()
    {
        _history.Clear();
        _historyIndex = -1;
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private static string BuildStatusBanner(CallHierarchyQueryResult result, CallGraphSnapshot snap)
    {
        if (!string.IsNullOrWhiteSpace(snap.StatusNotice))
            return snap.StatusNotice;
        if (!string.IsNullOrWhiteSpace(result.Notice))
            return result.Notice;
        if (snap.Incoming.Completion == CallHierarchyCompletionKind.ResponseTruncated
            || snap.Outgoing.Completion == CallHierarchyCompletionKind.ResponseTruncated)
            return "呼び出し件数が上限（片側 300 件）を超えたため一部を省略しています。";
        if (snap.Incoming.OverflowCount > 0 || snap.Outgoing.OverflowCount > 0)
            return $"表示上限（片側 {CallHierarchyLimits.MaxDisplayNodesPerSide} 件）により上位のみ表示しています。";
        return "";
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
