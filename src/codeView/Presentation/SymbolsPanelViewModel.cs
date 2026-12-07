using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Collections;
using CodeView.Navigation;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed class SymbolRow(
    DocumentSymbol symbol,
    string kindLabel,
    string displayName,
    string lineLabel,
    Thickness indent,
    string tooltip,
    string accessibleName,
    string lineCountLabel = "")
{
    public DocumentSymbol Symbol { get; } = symbol;
    public string KindLabel { get; } = kindLabel;
    public string DisplayName { get; } = displayName;
    public string LineLabel { get; } = lineLabel;
    public Thickness Indent { get; } = indent;
    public string Tooltip { get; } = tooltip;
    public string AccessibleName { get; } = accessibleName;
    public string LineCountLabel { get; } = lineCountLabel;
    public bool HasLineCount => LineCountLabel.Length > 0;
}

internal sealed class SymbolsPanelViewModel : INotifyPropertyChanged
{
    private bool _isRequested = true;
    private bool _isSupported;
    private bool _isMarkdownPreview;
    private bool _isLoading;
    private bool _isCSharp;
    private string _filter = "";
    private string _statusMessage = "";
    private DocumentSymbolScanResult _result = new(DocumentSymbolStatus.Unsupported, []);
    private SymbolRow? _selectedRow;

    public bool IsRequested
    {
        get => _isRequested;
        set
        {
            if (_isRequested == value) return;
            _isRequested = value;
            Changed(nameof(IsRequested), nameof(IsVisible));
        }
    }

    public bool IsSupported
    {
        get => _isSupported;
        private set
        {
            if (_isSupported == value) return;
            _isSupported = value;
            Changed(nameof(IsSupported), nameof(IsVisible), nameof(CanToggle));
        }
    }

    public bool CanToggle => _isSupported && !_isMarkdownPreview;
    public bool IsVisible => _isRequested && _isSupported && !_isMarkdownPreview;

    public string Filter
    {
        get => _filter;
        set
        {
            value ??= "";
            if (_filter == value) return;
            _filter = value;
            RebuildRows();
            Changed(nameof(Filter));
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (_isLoading == value) return;
            _isLoading = value;
            Changed(nameof(IsLoading));
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (_statusMessage == value) return;
            _statusMessage = value;
            Changed(nameof(StatusMessage), nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => _statusMessage.Length > 0;
    public AvaloniaList<SymbolRow> Rows { get; } = [];

    public SymbolRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (ReferenceEquals(_selectedRow, value)) return;
            _selectedRow = value;
            Changed(nameof(SelectedRow));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetMarkdownPreview(bool active)
    {
        if (_isMarkdownPreview == active) return;
        _isMarkdownPreview = active;
        Changed(nameof(IsVisible), nameof(CanToggle));
    }

    internal void BeginDocument(string? path, bool supported, bool isLoading, bool clearFilter)
    {
        _isCSharp = DocumentSymbolScanner.IsCSharpPath(path);
        var filterChanged = clearFilter && _filter.Length > 0;
        if (clearFilter) _filter = "";
        _result = new(supported ? DocumentSymbolStatus.Success : DocumentSymbolStatus.Unsupported, []);
        IsSupported = supported;
        IsLoading = supported && isLoading;
        Rows.Clear();
        SelectedRow = null;
        StatusMessage = IsLoading ? UiStrings.SymbolsLoading : "";
        if (filterChanged) Changed(nameof(Filter));
    }

    internal void StartLoading()
    {
        if (!_isSupported) return;
        IsLoading = true;
        Rows.Clear();
        SelectedRow = null;
        StatusMessage = UiStrings.SymbolsLoading;
    }

    internal void ApplyResult(DocumentSymbolScanResult result)
    {
        IsLoading = false;
        _result = result;
        RebuildRows();
    }

    internal void Clear() => BeginDocument(null, supported: false, isLoading: false, clearFilter: true);

    private void RebuildRows()
    {
        var filter = _filter.Trim();
        var filtering = filter.Length > 0;
        var separator = _isCSharp ? "." : "::";
        var list = new List<SymbolRow>(_result.Symbols.Length);
        foreach (var symbol in _result.Symbols)
        {
            var qualified = string.IsNullOrEmpty(symbol.Qualifier)
                ? symbol.Name
                : symbol.Qualifier + separator + symbol.Name;
            if (filtering && !symbol.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !qualified.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            var kindLabel = FormatKind(symbol.Kind);
            var displayName = filtering || (symbol.Depth == 0 && !string.IsNullOrEmpty(symbol.Qualifier))
                ? qualified : symbol.Name;
            var indent = filtering ? default : new Thickness(Math.Clamp(symbol.Depth, 0, 6) * 14, 0, 0, 0);
            var lineLabel = symbol.Range.Start.Line.ToString(CultureInfo.InvariantCulture);
            var lineCountLabel = symbol.LineCount is > 0 && IsCallableKind(symbol.Kind)
                ? string.Format(CultureInfo.CurrentCulture, UiStrings.SymbolLineCount, symbol.LineCount.Value)
                : "";
            var tooltip = lineCountLabel.Length > 0
                ? $"{kindLabel} {qualified} (行 {lineLabel}・{lineCountLabel})"
                : $"{kindLabel} {qualified} (行 {lineLabel})";
            var accessibleName = lineCountLabel.Length > 0
                ? $"{kindLabel} {displayName} {lineCountLabel} 行 {lineLabel}"
                : $"{kindLabel} {displayName} 行 {lineLabel}";
            list.Add(new(symbol, kindLabel, displayName, lineLabel, indent, tooltip, accessibleName, lineCountLabel));
        }

        var previous = _selectedRow;
        Rows.Clear();
        Rows.AddRange(list);
        SelectedRow = previous is not null
            ? list.FirstOrDefault(row => row.Symbol == previous.Symbol) ?? (list.Count > 0 ? list[0] : null)
            : list.Count > 0 ? list[0] : null;

        StatusMessage = _isLoading ? UiStrings.SymbolsLoading
            : _result.Status switch
            {
                DocumentSymbolStatus.TooLarge => UiStrings.SymbolsTooLarge,
                DocumentSymbolStatus.LimitReached => list.Count == 0 && filtering
                    ? UiStrings.SymbolsNoMatches : UiStrings.SymbolsLimitReached,
                DocumentSymbolStatus.Incomplete => list.Count == 0 && filtering
                    ? UiStrings.SymbolsNoMatches : UiStrings.SymbolsIncomplete,
                DocumentSymbolStatus.Success => _result.Symbols.Length == 0 ? UiStrings.SymbolsEmpty
                    : list.Count == 0 ? UiStrings.SymbolsNoMatches : "",
                _ => ""
            };
    }

    private static bool IsCallableKind(DocumentSymbolKind kind) => kind is
        DocumentSymbolKind.Method or DocumentSymbolKind.Constructor or DocumentSymbolKind.Function;

    internal static string FormatKind(DocumentSymbolKind kind) => kind switch
    {
        DocumentSymbolKind.Class => "class",
        DocumentSymbolKind.Struct => "struct",
        DocumentSymbolKind.Interface => "iface",
        DocumentSymbolKind.Enum => "enum",
        DocumentSymbolKind.Record => "record",
        DocumentSymbolKind.Delegate => "del",
        DocumentSymbolKind.Union => "union",
        DocumentSymbolKind.Alias => "type",
        DocumentSymbolKind.Method => "method",
        DocumentSymbolKind.Constructor => "ctor",
        DocumentSymbolKind.Function => "func",
        _ => "symbol"
    };

    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
