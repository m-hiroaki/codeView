using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;
using CodeView.Operations;
using CodeView.Resources;
using CodeView.Settings;
using MarkView.Avalonia;

namespace CodeView.Presentation;

internal sealed partial class GuiPerformanceProbe
{
    private readonly bool _referenceChecks = Environment.GetEnvironmentVariable("CODEVIEW_GUI_REFERENCE_CHECKS") == "1";
    private object? _referenceResults;

    internal static SettingsLocations SelectSettingsLocations(SettingsLocations normal)
    {
        var output = Environment.GetEnvironmentVariable("CODEVIEW_GUI_PERF_REPORT");
        return (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("CODEVIEW_GUI_REFERENCE_CHECKS") == "1"
            || Environment.GetEnvironmentVariable("CODEVIEW_GUI_STICKY_MEASURE") == "1") &&
            !string.IsNullOrWhiteSpace(output)
            ? new(output + ".portable-settings.json", output + ".user-settings.json") : normal;
    }

    private static void ValidateReferenceMode(bool hasInput)
    {
        if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_REFERENCE_CHECKS") != "1") return;
        if (!hasInput || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            new[] { "CODEVIEW_GUI_ROWS", "CODEVIEW_GUI_WINDOWED", "CODEVIEW_GUI_INTERACTIVE", "CODEVIEW_GUI_READONLY_CHECKS",
                "CODEVIEW_GUI_SEARCH_PANEL_CHECKS", "CODEVIEW_GUI_ROW_VISUAL_CHECKS" }
                .Any(name => Environment.GetEnvironmentVariable(name) == "1"))
            throw new ArgumentException("参照検索の自動操作は入力ありの専用CIで単独実行してください。");
    }

    private async Task RunReferenceChecksAsync()
    {
        var checks = new List<string>();
        void Require(bool valid, string name)
        {
            if (!valid) throw new InvalidOperationException(name);
            checks.Add(name);
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_sampling.Token);
            if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_CPP_TAG_MEASURE") is { } tagMode)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(150));
                await MeasureCppTagsAsync(tagMode, deadline.Token);
                Finish();
                return;
            }
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_TRAIL_STAGE") is { } stage)
            {
                await CheckReadingTrailAsync(stage, Require, ct);
                _referenceResults = new { Passed = true, Checks = checks };
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("CODEVIEW_GUI_SEMANTIC_ROOT") is { } semanticRoot)
            {
                var semantic = await new GuiSemanticChecks(_window, _viewModel, _editor, RaiseSearchKey)
                    .RunAsync(semanticRoot, Require, ct);
                _referenceResults = new { Passed = true, Checks = checks, Semantic = semantic };
                Finish();
                return;
            }
            await CheckStartupArgumentsAsync(Require, ct);
            var chromeMenu = _window.FindControl<Menu>("MainMenu")!;
            var menuButton = _window.FindControl<Button>("ChromeMenuButton")!;
            Require(!chromeMenu.IsVisible && menuButton.IsVisible, "chrome-menu-hidden-until-requested");
            menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Frame(ct);
            Require(chromeMenu.IsVisible && chromeMenu.IsOpen && chromeMenu.Items.OfType<MenuItem>()
                .Select(item => item.Header).SequenceEqual(new[] { "ファイル", "表示", "検索", "移動" }), "chrome-menu-shared-groups");
            var menuGroups = chromeMenu.Items.OfType<MenuItem>();
            Require(Math.Abs(chromeMenu.Bounds.Height - 26) < 1 && menuGroups.All(item =>
                Math.Abs(item.Bounds.Height - chromeMenu.Bounds.Height) < 1 && item.Padding == new Thickness(12, 2)
                && item.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault(p =>
                    p.Name == "PART_HeaderPresenter" && ReferenceEquals(p.TemplatedParent, item))
                    is { FontSize: 12, FontWeight: Avalonia.Media.FontWeight.Medium } header
                && header.DesiredSize.Height <= item.Bounds.Height), "chrome-menu-compact-header-fits-row");
            chromeMenu.Close();
            await CheckSettingsDialogAsync(Require, ct);
            var root = _output + ".inputs";
            Directory.CreateDirectory(root);
            var body = Path.Combine(root, "body.cs");
            const string text = "class Target {}\r\n// Target target TargetSuffix\r\nvar x = \"Target\";";
            await File.WriteAllTextAsync(body, text, ct);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var cp932 = Path.Combine(root, "日本語.txt");
            await File.WriteAllBytesAsync(cp932, Encoding.GetEncoding(932).GetBytes("// 日本語 Target"), ct);
            var unicode = Path.Combine(root, "unicode.cs");
            await File.WriteAllTextAsync(unicode, "// 日本語 日本語列 日本語", ct);
            var subDir = Directory.CreateDirectory(Path.Combine(root, "nested", "sub")).FullName;
            var subTarget = Path.Combine(subDir, "SubSymbol.cs");
            var subCaller = Path.Combine(root, "CallSubSymbol.cs");
            await File.WriteAllTextAsync(subTarget, "namespace Nested { class SubSymbol {} }", ct);
            await File.WriteAllTextAsync(subCaller, "class Caller { Nested.SubSymbol s; }", ct);
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            var before = new[] { body, cp932, unicode, subTarget, subCaller }.ToDictionary(path => path, Hash);
            await _viewModel.OpenFilesAsync([root, body], OpenOrigin.Menu);
            await Frame(ct);
            var original = _editor.Document;
            Require(ReferenceEquals(original, _viewModel.Document) && original.Text == text && _editor.IsReadOnly, "original-readonly-document");
            await CheckIdentifierClicksAsync(Require, ct);
            await CheckEditorContextMenuAsync(Require, ct);
            await CheckGoToLineAsync(unicode, Require, ct);
            await CheckSplitViewAsync(unicode, Require, ct);
            _editor.TextArea.Focus();
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftAlt, KeyModifiers = KeyModifiers.Alt });
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftAlt, KeyModifiers = KeyModifiers.Alt });
            Require(!chromeMenu.IsOpen, "chrome-menu-alt-repeat-waits-for-release");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.LeftAlt });
            var fileMenu = (MenuItem)chromeMenu.Items[0]!;
            var viewMenu = (MenuItem)chromeMenu.Items[1]!;
            Require(chromeMenu.IsOpen && fileMenu.IsFocused, "chrome-menu-alt-releases-and-focuses-menu");
            RaiseSearchKey(fileMenu, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Require(viewMenu.IsFocused, "chrome-menu-arrow-selects-group");
            RaiseSearchKey(viewMenu, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Require(viewMenu.IsSubMenuOpen && _window.FocusManager?.GetFocusedElement() is MenuItem, "chrome-menu-enter-opens-group");
            await Frame(ct);
            var realizedViewItems = viewMenu.Items.OfType<MenuItem>()
                .Select(item => new
                {
                    Item = item,
                    Header = item.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault(p =>
                        p.Name == "PART_HeaderPresenter" && ReferenceEquals(p.TemplatedParent, item)),
                    Gesture = item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t =>
                        t.Name == "PART_InputGestureText" && ReferenceEquals(t.TemplatedParent, item))
                })
                .Where(x => x.Header is not null)
                .ToArray();
            var gestureItems = realizedViewItems.Where(x => x.Gesture is not null).ToArray();
            Require(realizedViewItems.Length > 0 && gestureItems.Length > 0
                && realizedViewItems.All(x => Math.Abs(x.Item.FontSize - 12) < 0.01
                    && Math.Abs(x.Header!.FontSize - 12) < 0.01
                    && x.Header.FontWeight == Avalonia.Media.FontWeight.Normal)
                && gestureItems.All(x => Math.Abs(x.Gesture!.FontSize - 12) < 0.01)
                && Math.Abs(_window.FindControl<MenuItem>("DarkThemeMenu")!.FontSize - 12) < 0.01
                && Math.Abs(_window.FindControl<MenuItem>("ReopenUtf8Menu")!.FontSize - 12) < 0.01,
                "chrome-menu-submenu-matches-bar-font-size");
            RaiseSearchKey((Control)_window.FocusManager!.GetFocusedElement()!, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            RaiseSearchKey(viewMenu, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Require(!chromeMenu.IsOpen && _editor.TextArea.IsFocused, "chrome-menu-escape-restores-editor-focus");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftAlt, KeyModifiers = KeyModifiers.Alt });
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Alt });
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.LeftAlt });
            Require(!chromeMenu.IsOpen && _editor.TextArea.IsFocused, "chrome-menu-alt-combination-keeps-editor-focus");
            _editor.Select(8, 0);
            _viewModel.SearchPanel.MatchCase = false;
            _viewModel.SearchPanel.WholeWord = false;
            _viewModel.SearchPanel.UseRegex = true;
            var key = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 };
            RaiseSearchKey(_editor.TextArea, key);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            var panel = _viewModel.SearchPanel;
            var textView = _editor.TextArea.TextView;
            textView.EnsureVisualLines();
            Require(_editor.Options.HighlightCurrentLine && textView.CurrentLineBackground is Avalonia.Media.LinearGradientBrush,
                "reading-current-line-uses-editor-layer");
            Require(textView.LineTransformers.OfType<SyntaxColorizer>().Count() == 1
                && textView.VisualLines.SelectMany(line => line.Elements)
                    .Select(element => element.TextRunProperties.ForegroundBrush?.ToString()).Distinct().Count() > 1,
                "syntax-colors-visible");
            Require(key.Handled && panel.Query == "Target"
                && _window.FindControl<MenuItem>("FindReferencesMenu")!.InputGesture is { Key: Key.F1, KeyModifiers: KeyModifiers.None },
                "f1-source-identifier");
            Require(panel.MatchCase && panel.WholeWord && !panel.UseRegex, "fixed-reference-options");
            Require(panel.Rows.Count == 4 && panel.Rows.All(panel.CanActivate), "all-text-case-sensitive-word-results");
            var description = _window.FindControl<TextBlock>("SearchDescription")!;
            Require(description.IsEffectivelyVisible && description.Text!.Contains("名前一致") && description.Text.Contains("意味解析は行いません"), "visible-name-match-disclaimer");
            Require(ReferenceEquals(original, _editor.Document) && original.Text == text, "search-preserves-source");
            _editor.Select(6, 6);
            _window.FindControl<MenuItem>("FindReferencesMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(panel.Query == "Target" && panel.Rows.Count == 4, "menu-selection-reference-search");
            var row = panel.Rows.Single(x => x.FullPath == cp932);
            var results = _window.FindControl<ListBox>("SearchResultsList")!;
            results.SelectedItem = row;
            RaiseSearchKey(results, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            Require(_viewModel.FilePath == cp932 && _editor.SelectedText == "Target" && _editor.SelectionStart == 7
                && _viewModel.FileTree.SelectedRow?.Node.Entry.Path.FullPath == cp932, "result-enter-original-cp932-selection");
            Require(!textView.LineTransformers.OfType<SyntaxColorizer>().Any() && _viewModel.SyntaxStatus.Length == 0,
                "syntax-detaches-for-unsupported-tab");
            Require(_editor.TextArea.IsFocused, "result-enter-editor-focus");
            var operation = panel.CurrentOperation;
            _editor.Select(0, 3);
            _window.FindControl<MenuItem>("FindReferencesMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(ReferenceEquals(operation, panel.CurrentOperation) && _viewModel.Status.Contains("識別子"), "invalid-selection-keeps-results");
            await _viewModel.OpenFilesAsync([unicode], OpenOrigin.Menu);
            await Frame(ct);
            _editor.Select(3, 3);
            _window.FindControl<MenuItem>("FindReferencesMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(panel.Query == "日本語" && _window.FindControl<TextBox>("SearchQuery")!.Text == "日本語"
                && panel.Rows.Count == 3 && panel.Rows.All(panel.CanActivate), "unicode-selection-and-word-boundaries");
            // Two matches in unicode.cs and one in the CP932 comment.
            await _viewModel.OpenFilesAsync([body], OpenOrigin.Menu);
            await Frame(ct);
            panel.IsVisible = false;
            await Frame(ct);
            var symbolPoint = EditorPointAt(8) + new Vector(1, 0);
            RaiseIdentifierGesture(symbolPoint, symbolPoint);
            await _viewModel.InFileSearch.PendingWork.WaitAsync(ct);
            Require(_viewModel.InFileSearch.IdentifierMatches.Count == 3, "identifier-before-f12-definition");
            var definitionKey = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F12 };
            RaiseSearchKey(_editor.TextArea, definitionKey);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            Require(definitionKey.Handled && !panel.IsVisible && !results.IsEffectivelyVisible
                && panel.Description.Contains("簡易") && panel.Rows.Count == 1
                && _editor.SelectedText == "Target" && _editor.SelectionStart == 6, "f12-single-definition-auto-selection");

            panel.IsVisible = true;
            await Frame(ct);
            var wasOpen = results.IsEffectivelyVisible;
            var repeatDefinitionKey = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F12 };
            RaiseSearchKey(_editor.TextArea, repeatDefinitionKey);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            Require(wasOpen && repeatDefinitionKey.Handled && !panel.IsVisible && !results.IsEffectivelyVisible
                && _editor.SelectedText == "Target" && _editor.TextArea.IsFocused, "f12-single-definition-closes-open-panel");

            var duplicate = Path.Combine(root, "duplicate.cs");
            await File.WriteAllTextAsync(duplicate, "namespace Other { class @Target {} }", ct);
            before.Add(duplicate, Hash(duplicate));
            _window.FindControl<MenuItem>("FindDefinitionsMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(panel.IsVisible && panel.Rows.Count == 2 && _viewModel.FilePath == body, "definition-menu-multiple-candidates");
            var beforeJumpCaret = _editor.CaretOffset;
            results.SelectedItem = panel.Rows.Single(x => x.FullPath == duplicate);
            RaiseSearchKey(results, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            Require(_viewModel.FilePath == duplicate && _editor.SelectedText == "@Target"
                && _editor.TextArea.IsFocused, "definition-enter-original-selection");
            var definitionSelection = (_editor.SelectionStart, _editor.SelectionLength, _editor.CaretOffset);
            var historyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Alt;
            KeyEventArgs HistoryKey(Key key) => new() { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = historyModifier };
            var historyBack = HistoryKey(Key.Left);
            RaiseSearchKey(_editor.TextArea, historyBack);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            Require(historyBack.Handled && _viewModel.FilePath == body && _editor.CaretOffset == beforeJumpCaret
                && _editor.TextArea.IsFocused, "jump-history-shortcut-restores-origin");
            var historyForward = HistoryKey(Key.Right);
            RaiseSearchKey(_editor.TextArea, historyForward);
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(historyForward.Handled && _viewModel.FilePath == duplicate, "jump-history-shortcut-restores-destination");
            RaiseSearchKey(_editor.TextArea, HistoryKey(Key.Left));
            await _viewModel.PendingWork.WaitAsync(ct);
            _window.FindControl<MenuItem>("JumpForwardMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            Require(_viewModel.FilePath == duplicate && _editor.CaretOffset == _editor.Document.Text.IndexOf("@Target", StringComparison.Ordinal)
                && !_viewModel.CanJumpForward, "jump-history-menu-restores-destination");
            _editor.Select(definitionSelection.SelectionStart, definitionSelection.SelectionLength);
            _editor.CaretOffset = definitionSelection.CaretOffset;
            var findModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            var query = _window.FindControl<TextBox>("InFileQuery")!;
            var folderQuery = _window.FindControl<TextBox>("SearchQuery")!;

            async Task CheckDeferredFocusAsync(TextBox input, KeyModifiers modifiers, string check)
            {
                // Disable the input only for the synchronous focus attempt. A later key press
                // on the editor must supersede the callback already queued at Loaded priority.
                _editor.TextArea.Focus();
                input.IsEnabled = false;
                var shortcut = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = modifiers };
                RaiseSearchKey(_editor.TextArea, shortcut);
                RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftShift });
                input.IsEnabled = true;
                await Frame(ct);
                Require(shortcut.Handled && _editor.TextArea.IsFocused && input.IsEffectivelyVisible, check);
            }

            await CheckDeferredFocusAsync(query, findModifier, "in-file-deferred-focus-preserves-newer-input");
            var findKey = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = findModifier };
            RaiseSearchKey(_editor.TextArea, findKey);
            await Frame(ct);
            if (!findKey.Handled || !query.IsFocused || !query.IsEffectivelyVisible)
                Console.Error.WriteLine($"In-file shortcut handled={findKey.Handled} open={_viewModel.InFileSearch.CanOpen} " +
                    $"shown={_viewModel.InFileSearch.IsVisible} visible={query.IsEffectivelyVisible} focused={query.IsFocused}");
            Require(findKey.Handled && query.IsFocused && query.IsEffectivelyVisible, "in-file-shortcut-focus");
            var client = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            query.RaiseEvent(client);
            Require(client.Client?.SupportsPreedit == true, "in-file-ime-client");
            client.Client!.SetPreeditText("変換中");
            RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await Frame(ct);
            Require(_viewModel.InFileSearch.IsVisible, "in-file-preedit-escape-keeps-panel");
            Require(string.IsNullOrEmpty(_viewModel.InFileSearch.Query), "in-file-preedit-does-not-search");
            client.Client.SetPreeditText(null);
            query.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Target" });
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(_viewModel.InFileSearch.Query == "Target" && _viewModel.InFileSearch.Matches.Count == 1,
                "in-file-committed-input-matches");
            RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            Require(_editor.SelectedText == "Target" && _viewModel.InFileSearch.Summary.Contains("折り返し"),
                "in-file-enter-selects-wrapped-match");
            _editor.Select(0, 0);
            _editor.CaretOffset = 0;
            query.Text = "arget";
            var inFile = _viewModel.InFileSearch;
            var laterInput = false;
            void SendLaterInput()
            {
                if (laterInput) return;
                laterInput = true;
                RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftShift });
            }
            inFile.MatchesChanged += SendLaterInput;
            try
            {
                RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await _viewModel.PendingWork.WaitAsync(ct);
                // The navigation can schedule a replacement scan after the first snapshot.
                await inFile.PendingWork.WaitAsync(ct);
                await Frame(ct);
            }
            finally { inFile.MatchesChanged -= SendLaterInput; }
            var preservedInput = laterInput && query.IsFocused && _editor.CaretOffset == 0 && _editor.SelectionLength == 0
                && inFile.Matches.Count == 1;
            if (!preservedInput)
                Console.Error.WriteLine($"Late move sent={laterInput} focused={query.IsFocused} caret={_editor.CaretOffset} " +
                    $"selection={_editor.SelectionLength} matches={inFile.Matches.Count}");
            Require(preservedInput, "in-file-late-move-preserves-newer-input");
            query.Text = "Target";
            RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Require(!_viewModel.InFileSearch.IsVisible && _editor.TextArea.IsFocused, "in-file-escape-restores-editor");
            await CheckDeferredFocusAsync(folderQuery, findModifier | KeyModifiers.Shift, "folder-deferred-focus-preserves-newer-input");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | KeyModifiers.Shift });
            await Frame(ct);
            Require(folderQuery.IsFocused, "folder-shortcut-focus");
            folderQuery.SelectAll();
            var folderClient = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
            folderQuery.RaiseEvent(folderClient);
            Require(folderClient.Client?.SupportsPreedit == true, "folder-ime-client");
            var originalOperation = panel.CurrentOperation;
            folderClient.Client!.SetPreeditText("変換中");
            RaiseSearchKey(folderQuery, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Require(ReferenceEquals(originalOperation, panel.CurrentOperation), "folder-preedit-enter-does-not-search");
            folderClient.Client.SetPreeditText(null);
            folderQuery.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "日本語" });
            var applied = _window.FindControl<TextBlock>("AppliedSearchConditions")!;
            var pending = _window.FindControl<TextBlock>("UnappliedSearchConditions")!;
            await Frame(ct);
            Require(pending.IsEffectivelyVisible && applied.Text?.Contains("「Target」") == true
                && ReferenceEquals(originalOperation, panel.CurrentOperation), "folder-edited-input-shows-applied-conditions");
            RaiseSearchKey(folderQuery, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Require(panel.IsRunning && panel.Query == "日本語", "folder-enter-starts-search");
            RaiseSearchKey(folderQuery, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(panel.IsVisible && panel.Summary.Contains("取り消し"), "folder-escape-cancels-with-panel-visible");
            RaiseSearchKey(folderQuery, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            var activeOperation = panel.CurrentOperation;
            KeyEventArgs HideResultsKey() => new()
                { RoutedEvent = InputElement.KeyDownEvent, Key = Key.J, KeyModifiers = findModifier };
            var hideFromQuery = HideResultsKey();
            RaiseSearchKey(folderQuery, hideFromQuery);
            Require(hideFromQuery.Handled && !panel.IsVisible && panel.IsRunning && _editor.TextArea.IsFocused
                && ReferenceEquals(activeOperation, panel.CurrentOperation), "folder-close-shortcut-keeps-running-search");
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(!panel.IsVisible && panel.Rows.Count == 3 && panel.Rows.All(panel.CanActivate), "folder-enter-retries-committed-query");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs
                { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = findModifier | KeyModifiers.Shift });
            await Frame(ct);
            Require(!pending.IsEffectivelyVisible && applied.Text?.Contains("「日本語」") == true,
                "folder-run-updates-applied-conditions");
            _viewModel.SymbolsPanel.IsRequested = false;
            await Frame(ct);
            var resultsPane = _window.FindControl<Border>("SearchResultsPane")!;
            var resultsSplitter = _window.FindControl<GridSplitter>("SearchResultsSplitter")!;
            var documentLayout = _window.FindControl<Grid>("DocumentLayout")!;
            var columns = documentLayout.ColumnDefinitions;
            var initialWidthOfResults = resultsPane.Bounds.Width;
            var documentWidth = columns[1].ActualWidth;
            var editorEnd = _editor.TranslatePoint(new Point(_editor.Bounds.Width, 0), documentLayout);
            var panelStart = resultsPane.TranslatePoint(default, documentLayout);
            Require(editorEnd is { } edge && panelStart is { } start && start.X >= edge.X + 5
                && resultsPane.Bounds.Height == documentLayout.Bounds.Height, "folder-results-docked-right");
            DragSplitter(resultsSplitter, new Vector(24, 0));
            await Frame(ct);
            var resizedWidthOfResults = resultsPane.Bounds.Width;
            Require(resizedWidthOfResults < initialWidthOfResults - 8 && columns[1].ActualWidth > documentWidth + 8
                && panel.Rows.Count == 3, "folder-drag-resizes-results");
            DragSplitter(resultsSplitter, new Vector(800, 0));
            await Frame(ct);
            var narrowWidth = resultsPane.Bounds.Width;
            var firstResult = (ListBoxItem)results.ContainerFromItem(panel.Rows[0])!;
            var captions = firstResult.GetVisualDescendants().OfType<TextBlock>().ToArray();
            Require(Math.Abs(narrowWidth - 246) < 1 && folderQuery.Bounds.Width > 80
                && captions.Any(x => x.Name == "ResultFileName" && x.Text == panel.Rows[0].FileName)
                && captions.Any(x => x.Name == "ResultCoordinates" && x.Text == panel.Rows[0].Coordinates)
                && captions.Any(x => x.Name == "ResultPreview" && x.Bounds.Width > 100
                    && x.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text == "日本語") == true),
                "folder-narrow-result-shows-file-position-and-match");
            DragSplitter(resultsSplitter, new Vector(narrowWidth - resizedWidthOfResults, 0));
            await Frame(ct);
            _editor.TextArea.Focus();
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs
                { RoutedEvent = InputElement.KeyDownEvent, Key = Key.H, KeyModifiers = findModifier | KeyModifiers.Shift });
            var hideMenu = _window.FindControl<MenuItem>("HideSearchMenu")!;
            var hideButton = _window.FindControl<Button>("HideSearchButton")!;
            Require(panel.IsVisible && hideMenu.InputGesture is { Key: Key.J } gesture && gesture.KeyModifiers == findModifier
                && ToolTip.GetTip(hideButton) is string tip && tip.Contains(OperatingSystem.IsMacOS() ? "Cmd+J" : "Ctrl+J"),
                "folder-close-shortcut-uses-two-keys-and-updates-labels");
            var hideFromEditor = HideResultsKey();
            RaiseSearchKey(_editor.TextArea, hideFromEditor);
            await Frame(ct);
            Require(hideFromEditor.Handled && !panel.IsVisible && _editor.TextArea.IsFocused
                && !resultsSplitter.IsEffectivelyVisible && panel.Rows.Count == 3
                && columns[2].ActualWidth == 0, "folder-hide-releases-column");
            RaiseSearchKey(_editor.TextArea, HideResultsKey());
            Require(!panel.IsVisible && panel.Rows.Count == 3, "folder-close-shortcut-does-not-reopen");
            panel.IsVisible = true;
            await Frame(ct);
            Require(Math.Abs(resultsPane.Bounds.Width - resizedWidthOfResults) < 1, "folder-show-restores-width");
            _viewModel.SymbolsPanel.IsRequested = true;
            await Frame(ct);

            var treePane = _window.FindControl<Border>("FileTreePane")!;
            var treeSplitter = _window.FindControl<GridSplitter>("FileTreeSplitter")!;
            var initialWidth = treePane.Bounds.Width;
            DragSplitter(treeSplitter, new Vector(24, 0));
            await Frame(ct);
            var resizedWidth = treePane.Bounds.Width;
            Require(resizedWidth > initialWidth + 8, "tree-drag-resizes-width");
            _viewModel.IsTreeVisible = false;
            await Frame(ct);
            Require(!treeSplitter.IsEffectivelyVisible
                && _window.FindControl<Grid>("DocumentLayout")!.ColumnDefinitions[0].ActualWidth == 0, "tree-hide-releases-column");
            _viewModel.IsTreeVisible = true;
            await Frame(ct);
            Require(Math.Abs(treePane.Bounds.Width - resizedWidth) < 1, "tree-show-restores-width");

            var treeToggleButton = _window.FindControl<Button>("FileTreeToggleButton")!;
            var fileTreeMenu = _window.FindControl<MenuItem>("FileTreeMenu")!;
            var quickOpenBox = _window.FindControl<TextBox>("QuickOpenFilterBox")!;
            var treeToggleModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            var toggleBoundsOpen = treeToggleButton.Bounds;
            Require(treeToggleButton.IsEffectivelyVisible
                && treeToggleButton.Classes.Contains("primary")
                && fileTreeMenu.IsChecked
                && fileTreeMenu.InputGesture?.Key == Key.B
                && fileTreeMenu.InputGesture.KeyModifiers == treeToggleModifier,
                "tree-toggle-button-and-menu-initial-state");
            treeToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Frame(ct);
            Require(!_viewModel.IsTreeVisible
                && !treePane.IsEffectivelyVisible
                && !treeSplitter.IsEffectivelyVisible
                && !treeToggleButton.Classes.Contains("primary")
                && !fileTreeMenu.IsChecked
                && Math.Abs(treeToggleButton.Bounds.X - toggleBoundsOpen.X) < 1,
                "tree-toggle-button-hides-and-keeps-position");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.B,
                KeyModifiers = treeToggleModifier
            });
            await Frame(ct);
            Require(_viewModel.IsTreeVisible
                && treePane.IsEffectivelyVisible
                && treeSplitter.IsEffectivelyVisible
                && treeToggleButton.Classes.Contains("primary")
                && fileTreeMenu.IsChecked
                && Math.Abs(treePane.Bounds.Width - resizedWidth) < 1,
                "tree-shortcut-reopens-and-restores-width");
            quickOpenBox.Focus();
            await Frame(ct);
            Require(treePane.IsKeyboardFocusWithin, "tree-quickopen-focus-before-shortcut-close");
            RaiseSearchKey(quickOpenBox, new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.B,
                KeyModifiers = treeToggleModifier
            });
            await Frame(ct);
            Require(!_viewModel.IsTreeVisible && _editor.TextArea.IsFocused, "tree-shortcut-close-restores-editor-focus");
            treeToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Frame(ct);
            Require(_viewModel.IsTreeVisible, "tree-toggle-reopens-for-following-checks");

            await _viewModel.OpenFilesAsync([subCaller], OpenOrigin.Menu);
            await Frame(ct);
            _editor.TextArea.Focus();
            _editor.Select(_editor.Document.Text.IndexOf("SubSymbol", StringComparison.Ordinal) + 1, 0);
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F12 });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            Require(_viewModel.FilePath == subTarget
                && _viewModel.FileTree.SelectedRow?.Node.Entry.Path.FullPath == subTarget
                && _viewModel.FileTree.Rows.Any(r => r.Name == "nested" && r.Node.IsExpanded)
                && _viewModel.FileTree.Rows.Any(r => r.Name == "sub" && r.Node.IsExpanded)
                && _editor.TextArea.IsFocused,
                "symbol-jump-syncs-file-tree-selection");
            _viewModel.CollapseTreeRow(_viewModel.FileTree.Rows.Single(r => r.Name == "nested"));
            _viewModel.FileTree.SelectedRow = null;
            _viewModel.CloseFile();
            _viewModel.CloseFile();
            await Frame(ct);

            _viewModel.CloseWorkspace();
            Require(!_window.FindControl<Button>("OpenParentWorkspaceButton")!.IsEnabled
                && !_window.FindControl<MenuItem>("OpenParentWorkspaceMenu")!.IsEnabled,
                "tree-parent-disabled-without-workspace");
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 });
            await _viewModel.PendingWork.WaitAsync(ct);
            Require(_viewModel.Status.Contains("フォルダを開いて"), "missing-workspace-guidance");
            var longLine = Path.Combine(root, "long-line.cs");
            var longText = "class Target {}\n" + new string(' ', 8193);
            await File.WriteAllTextAsync(longLine, longText, ct);
            before.Add(longLine, Hash(longLine));
            await _viewModel.OpenFilesAsync([longLine], OpenOrigin.Menu);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            Require(_viewModel.SyntaxStatus.Contains("長行") && _editor.Document.Text == longText
                && !textView.LineTransformers.OfType<SyntaxColorizer>().Any(), "syntax-long-line-stays-plain");
            await _viewModel.OpenFilesAsync([body], OpenOrigin.Menu);
            while (_viewModel.HasTabs) _viewModel.CloseFile();
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            Require(!_viewModel.HasDocument && !textView.LineTransformers.OfType<SyntaxColorizer>().Any()
                && !_window.FindControl<MenuItem>("RevealInFileManagerMenu")!.IsEnabled
                && !_window.FindControl<MenuItem>("OpenInDefaultTextEditorMenu")!.IsEnabled,
                "syntax-closed-tab-result-discarded");
            var immediateSyntax = Path.Combine(root, "immediate-syntax.cs");
            await File.WriteAllTextAsync(immediateSyntax, "class ImmediateSyntax { string text = \"ready\"; }", ct);
            before.Add(immediateSyntax, Hash(immediateSyntax));
            await _viewModel.OpenFilesAsync([immediateSyntax], OpenOrigin.Menu);
            var attachedImmediately = textView.LineTransformers.OfType<SyntaxColorizer>().Count() == 1;
            await Frame(ct);
            textView.EnsureVisualLines();
            var coloredFirstFrame = textView.VisualLines.SelectMany(line => line.Elements)
                .Select(element => element.TextRunProperties.ForegroundBrush?.ToString()).Distinct().Count() > 1;
            await _viewModel.OpenFilesAsync([unicode], OpenOrigin.Menu);
            _viewModel.SelectedTab = _viewModel.Tabs[0];
            var attachedOnTabReturn = textView.LineTransformers.OfType<SyntaxColorizer>().Count() == 1;
            var largeSyntax = Path.Combine(root, "immediate-large-syntax.cs");
            var largeLines = string.Concat(Enumerable.Range(0, 1000)
                .Select(i => $"class LargeItem{i}\n{{\n    string value = \"ready\";\n}}\n"));
            await File.WriteAllTextAsync(largeSyntax, largeLines, ct);
            before.Add(largeSyntax, Hash(largeSyntax));
            await _viewModel.OpenFilesAsync([largeSyntax], OpenOrigin.Menu);
            var largeAttachedImmediately = textView.LineTransformers.OfType<SyntaxColorizer>().Count() == 1;
            await Frame(ct);
            textView.EnsureVisualLines();
            var largeColoredFirstFrame = textView.VisualLines.SelectMany(line => line.Elements)
                .Select(element => element.TextRunProperties.ForegroundBrush?.ToString()).Distinct().Count() > 1;
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            var largeCompletedWithFolds = textView.LineTransformers.OfType<SyntaxColorizer>().Count() == 1
                && _viewModel.SelectedTab!.State.File!.Syntax?.IsComplete == true
                && ((MainWindow)_window).ActiveBracketFolding?.AllFoldings.Any() == true;
            Require(attachedImmediately && coloredFirstFrame && attachedOnTabReturn
                && largeAttachedImmediately && largeColoredFirstFrame && largeCompletedWithFolds,
                "syntax-colored-immediately-on-open-and-tab-switch");
            while (_viewModel.HasTabs) _viewModel.CloseFile();
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            await CheckReloadAsync(root, before, Hash, Require, ct);
            await CheckTreeAsync(root, before, Hash, Require, ct);
            await CheckTabsAsync(root, before, Hash, Require, ct);
            await CheckTabViewStateAsync(root, before, Hash, Require, ct);
            await CheckWorkspaceSwitchAsync(root, before, Hash, Require, ct);
            await CheckTreeLinksAsync(root, before, Hash, Require, ct);
            await CheckFileDropAsync(root, before, Hash, Require, ct);
            await CheckSingleFileDisplayAsync(root, before, Hash, Require, ct);
            await CheckLargePlainDocumentAsync(root, before, Hash, Require, ct);
            await CheckMethodNavigationAsync(root, before, Hash, Require, ct);
            await CheckCppNavigationAsync(root, before, Hash, Require, ct);
            await CheckOriginalCopyAsync(root, before, Hash, Require, ct);
            await CheckBracketFoldingAsync(root, before, Hash, Require, ct);
            await CheckDocumentFontAsync(root, before, Hash, Require, ct);
            await CheckMarkdownSearchAsync(root, before, Hash, Require, ct);
            await CheckMarkdownContentsAsync(root, before, Hash, Require, ct);
            await CheckMarkdownLightboxAsync(root, before, Hash, Require, ct);
            await CheckSymbolsPanelAsync(root, before, Hash, Require, ct);
            await CheckFileTreeStickyScrollAsync(root, Require, ct);
            Require(before.All(pair => Hash(pair.Key) == pair.Value), "all-input-sha256-unchanged");
            if (Environment.GetEnvironmentVariable("CODEVIEW_CHROME_CAPTURE") == "1")
            {
                await CheckStickyScrollAsync(Require, ct);
                await CheckCppStickyScrollAsync(Require, ct);
                await CaptureChromeAsync(ct);
            }
            _referenceResults = new { Passed = true, Checks = checks, Scope = "Native routed keys/menu/bindings and original-source selection; not physical keys/IME or performance acceptance." };
            Finish();
        }
        catch (Exception error)
        {
            _referenceResults = new { Passed = false, Checks = checks, Error = error.ToString() };
            Console.Error.WriteLine(error);
            Finish("reference-check-failed: " + error.Message);
        }
    }

    private async Task CheckStartupArgumentsAsync(Action<bool, string> require, CancellationToken ct)
    {
        var fixture = Path.ChangeExtension(_output, ".cli");
        var firstRoot = Path.Combine(fixture, "first root");
        var first = Path.Combine(firstRoot, "最初.txt");
        var last = Path.Combine(fixture, "second root", "最後.txt");
        await Frame(ct);
        require(_viewModel.WorkspacePath == firstRoot
            && _viewModel.Tabs.Select(tab => tab.FullPath).SequenceEqual([first, last])
            && _editor.Document.Text == "日本語の本文" && _editor.IsReadOnly,
            "cli-first-folder-and-both-files-open");
        var status = _window.FindControl<TextBlock>("DocumentStatus")!;
        require(status.Text?.Contains("開けなかった項目 1件") == true
            && status.Text.Contains("パスが見つかりません")
            && status.Text.Contains("後続のフォルダ1件"), "cli-status-reports-missing-and-skipped-folder");
        _editor.CaretOffset = 3;
        await Frame(ct);
        require(_window.Title == $"{last} — codeView"
            && _window.FindControl<TextBlock>("CaretPositionStatus")!.Text == "行 1, 列 4"
            && _window.FindControl<Button>("ActiveEncoding")!.Content is string encoding && encoding.Contains("CP932"),
            "cli-original-path-position-and-encoding-visible");
        _viewModel.CloseWorkspace();
        while (_viewModel.HasTabs) _viewModel.CloseFile();
    }

    private async Task CheckReloadAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var path = Path.Combine(root, "reload.txt");
        const string initial = "最初の本文";
        const string replacement = "日本語の本文";
        var cp932 = Encoding.GetEncoding(932);
        await File.WriteAllTextAsync(path, initial, ct);
        await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
        await Frame(ct);
        var first = _editor.Document;
        var tab = _viewModel.SelectedTab!.State;
        var version = tab.DocumentVersion;
        var epoch = tab.LoadEpoch;
        var reload = _window.FindControl<MenuItem>("ReloadMenu")!;

        async Task ClickAsync(MenuItem menu)
        {
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
        }

        await File.WriteAllBytesAsync(path, cp932.GetBytes(replacement), ct);
        require(first.Text == initial && ReferenceEquals(_editor.Document, first), "reload-external-update-keeps-open-snapshot");
        await ClickAsync(_window.FindControl<MenuItem>("ReopenUtf8Menu")!);
        require(ReferenceEquals(_editor.Document, first) && tab.DocumentVersion == version && tab.LoadEpoch > epoch
            && tab.Error is not null && _viewModel.EncodingName == "UTF-8", "reload-wrong-encoding-keeps-document");
        epoch = tab.LoadEpoch;
        await ClickAsync(_window.FindControl<MenuItem>("ReopenCp932Menu")!);
        var second = _editor.Document;
        require(!ReferenceEquals(second, first) && second.Text == replacement && tab.DocumentVersion > version
            && tab.LoadEpoch > epoch && tab.Error is null && _viewModel.EncodingName.Contains("CP932"),
            "reload-cp932-replaces-document");
        version = tab.DocumentVersion;
        epoch = tab.LoadEpoch;
        _editor.TextArea.Caret.Offset = replacement.Length;
        await Frame(ct);

        File.Delete(path);
        await ClickAsync(reload);
        require(ReferenceEquals(_editor.Document, second) && tab.DocumentVersion == version && tab.LoadEpoch > epoch
            && tab.Error?.Code == CodeView.Contracts.ErrorCode.NotFound
            && _editor.TextArea.Caret.Offset == replacement.Length, "reload-deleted-file-keeps-document-and-caret");

        const string shorter = "短";
        epoch = tab.LoadEpoch;
        await File.WriteAllBytesAsync(path, cp932.GetBytes(shorter), ct);
        inputs.Add(path, hash(path));
        await ClickAsync(reload);
        require(_editor.Document.Text == shorter && _editor.TextArea.Caret.Offset == shorter.Length
            && _viewModel.Position == "行 1, 列 2" && tab.DocumentVersion > version && tab.LoadEpoch > epoch
            && tab.Error is null && _viewModel.EncodingName.Contains("CP932"), "reload-shorter-document-clamps-caret");
    }

    private async Task CheckTreeAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var workspace = Path.Combine(root, "tree");
        var branch = Directory.CreateDirectory(Path.Combine(workspace, "branch"));
        Directory.CreateDirectory(Path.Combine(workspace, "empty"));
        Directory.CreateDirectory(Path.Combine(workspace, "node_modules"));
        var path = Path.Combine(branch.FullName, "nested.txt");
        await File.WriteAllTextAsync(path, "tree body", ct);
        inputs.Add(path, hash(path));
        var codePath = Path.Combine(branch.FullName, "language.cs");
        await File.WriteAllTextAsync(codePath, "class Language {}", ct);
        inputs.Add(codePath, hash(codePath));
        var existing = _editor.Document;
        await _viewModel.OpenFilesAsync([workspace], OpenOrigin.Menu);
        await Frame(ct);
        var tree = _window.FindControl<ListBox>("FileTreeList")!;
        var rows = _viewModel.FileTree.Rows;
        require(rows.Select(row => row.Name).SequenceEqual(["branch", "empty"]) && ReferenceEquals(existing, _editor.Document),
            "tree-root-direct-filtered-and-tab-preserved");
        var columns = _window.FindControl<Grid>("DocumentLayout")!.ColumnDefinitions;
        var savedWidth = columns[0].Width;
        var treePane = _window.FindControl<Border>("FileTreePane")!;
        var parentButton = _window.FindControl<Button>("OpenParentWorkspaceButton")!;
        var reloadButton = _window.FindControl<Button>("ReloadTreeButton")!;
        columns[0].Width = new GridLength(160);
        await Frame(ct);
        var tooltip = ToolTip.GetTip(parentButton) as string;
        var parentOrigin = parentButton.TranslatePoint(default, treePane);
        var reloadOrigin = reloadButton.TranslatePoint(default, treePane);
        require(parentButton.IsEffectivelyVisible && parentButton.IsEnabled
            && reloadButton.IsEffectivelyVisible
            && parentButton.Bounds.Width > 0 && parentButton.Bounds.Height > 0
            && parentOrigin is { } pOrigin && reloadOrigin is { } rOrigin
            && pOrigin.X >= 0 && pOrigin.X + parentButton.Bounds.Width <= rOrigin.X + 0.5
            && rOrigin.X + reloadButton.Bounds.Width <= treePane.Bounds.Width + 0.5
            && tooltip is not null && tooltip.Contains("1つ上の階層を開く") && tooltip.Contains(root),
            "tree-parent-button-fits-minimum-width-and-tooltip");
        columns[0].Width = savedWidth;
        await Frame(ct);

        parentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(_viewModel.WorkspacePath == root
            && ReferenceEquals(existing, _editor.Document)
            && _viewModel.FileTree.SelectedRow?.Name == "tree",
            "tree-parent-button-opens-parent-and-selects-child");

        await _viewModel.OpenFilesAsync([workspace], OpenOrigin.Menu);
        await Frame(ct);
        var folder = rows[0];
        tree.SelectedItem = folder;
        tree.Focus();

        async Task PressAsync(Key key)
        {
            RaiseSearchKey(tree, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
        }

        await PressAsync(Key.Right);
        var file = rows.Single(row => row.Name == "nested.txt");
        require(ReferenceEquals(file.Parent, folder), "tree-right-expands-selected-folder");
        var code = rows.Single(row => row.Name == "language.cs");
        var codeItem = (ListBoxItem)tree.ContainerFromItem(code)!;
        var icon = codeItem.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "TreeFileIcon");
        require(icon.IsEffectivelyVisible && icon.Text == "C#" && !icon.IsHitTestVisible
            && !codeItem.GetVisualDescendants().OfType<Button>().Single().IsEffectivelyVisible,
            "tree-language-icon-visible-without-disclosure-button");
        var folderItem = (ListBoxItem)tree.ContainerFromItem(folder)!;
        var fileItem = (ListBoxItem)tree.ContainerFromItem(file)!;
        var accentColor = _window.TryFindResource("ReadingAccent", _window.ActualThemeVariant, out var accentResource)
            && accentResource is Avalonia.Media.ISolidColorBrush accentBrush
            ? accentBrush.Color
            : (Avalonia.Media.Color?)null;
        var folderIcon = folderItem.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().SingleOrDefault(p => p.Name == "TreeFolderIcon");
        var folderName = folderItem.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(p => p.Name == "TreeEntryName");
        var codeFolderIcon = codeItem.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().SingleOrDefault(p => p.Name == "TreeFolderIcon");
        var codeEntryName = codeItem.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(p => p.Name == "TreeEntryName");
        var folderIconCenter = folderIcon?.TranslatePoint(new Point(folderIcon.Bounds.Width / 2, 0), tree);
        var fileIconCenter = icon.TranslatePoint(new Point(icon.Bounds.Width / 2, 0), tree);
        var expectedIndentDelta = (code.Depth - folder.Depth) * 14.0;
        require(accentColor is { } expectedAccent
                && folderIcon is not null
                && folderName is not null
                && codeEntryName is not null
                && folderIconCenter is { } fCenter
                && fileIconCenter is { } cCenter
                && Math.Abs(cCenter.X - fCenter.X - expectedIndentDelta) < 1.0
                && folderIcon.IsEffectivelyVisible
                && folderIcon.Classes.Contains("expanded")
                && !folderIcon.IsHitTestVisible
                && folderIcon.Data is not null
                && folderIcon.Stroke is Avalonia.Media.ISolidColorBrush expandedIconBrush
                && expandedIconBrush.Color == expectedAccent
                && folderName.Classes.Contains("expanded")
                && folderName.Foreground is Avalonia.Media.ISolidColorBrush expandedNameBrush
                && expandedNameBrush.Color == expectedAccent
                && folderIcon.Bounds.Width > 0 && folderIcon.Bounds.Height > 0
                && codeFolderIcon is not { IsEffectivelyVisible: true }
                && !codeEntryName.Classes.Contains("expanded")
                && codeEntryName.Foreground is Avalonia.Media.ISolidColorBrush codeNameBrush
                && codeNameBrush.Color != expectedAccent,
            "tree-folder-icon-visible-and-expanded-for-folders-only");
        require(Math.Abs(folderItem.Bounds.Height - 22) < 1 && Math.Abs(codeItem.Bounds.Height - 22) < 1
            && codeItem.TranslatePoint(default, tree) is { } codeTop
            && fileItem.TranslatePoint(default, tree) is { } fileTop
            && Math.Abs(fileTop.Y - codeTop.Y - 22) < 1, "tree-compact-row-spacing");
        tree.SelectedItem = file;
        await PressAsync(Key.Left);
        require(ReferenceEquals(tree.SelectedItem, folder), "tree-left-selects-parent");
        await PressAsync(Key.Left);
        require(rows.Count == 2 && !folder.Node.IsExpanded, "tree-left-collapses-folder");
        var collapsedFolderItem = (ListBoxItem)tree.ContainerFromItem(folder)!;
        var collapsedFolderIcon = collapsedFolderItem.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().SingleOrDefault(p => p.Name == "TreeFolderIcon");
        var collapsedFolderName = collapsedFolderItem.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(p => p.Name == "TreeEntryName");
        require(accentColor is { } collapsedAccent
                && collapsedFolderIcon is not null
                && collapsedFolderName is not null
                && collapsedFolderIcon.IsEffectivelyVisible
                && !collapsedFolderIcon.Classes.Contains("expanded")
                && collapsedFolderIcon.Stroke is Avalonia.Media.ISolidColorBrush collapsedIconBrush
                && collapsedIconBrush.Color != collapsedAccent
                && !collapsedFolderName.Classes.Contains("expanded")
                && collapsedFolderName.Foreground is Avalonia.Media.ISolidColorBrush collapsedNameBrush
                && collapsedNameBrush.Color != collapsedAccent,
            "tree-folder-icon-switches-to-closed-on-collapse");

        var empty = rows[1];
        var container = (ListBoxItem)tree.ContainerFromItem(empty)!;
        var disclosure = container.GetVisualDescendants().OfType<Button>().Single();
        var emptyTap = await DoubleTapAsync(tree, ct);
        var disclosureTap = await DoubleTapAsync(disclosure, ct);
        require(!emptyTap.Handled && !disclosureTap.Handled && rows.Count == 2
            && !folder.Node.IsExpanded && !empty.Node.IsExpanded, "tree-background-and-disclosure-double-tap-ignored");

        // The render thread can still have the old hit-test geometry for a recycled row.
        var disclosureHit = false;
        Visual? lastTarget = null;
        Point? lastEdge = null;
        for (var frame = 0; frame < 30 && !disclosureHit; frame++)
        {
            if (frame > 0) disclosure.InvalidateVisual();
            await Frame(ct);
            if (ElementComposition.GetElementVisual(_window)?.Compositor is { } compositor)
            {
                await compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
            }
            lastEdge = disclosure.TranslatePoint(new Point(30, 2), _window);
            lastTarget = lastEdge is { } point ? _window.InputHitTest(point) as Visual : null;
            disclosureHit = ReferenceEquals(lastTarget, disclosure) || lastTarget?.GetVisualAncestors().Contains(disclosure) == true;
        }
        if (disclosure.Bounds.Height < 21 || !disclosureHit)
            Console.WriteLine($"GUI-PROBE disclosure-hit-failed bounds={disclosure.Bounds} visible={disclosure.IsEffectivelyVisible} edge={lastEdge} target={lastTarget?.GetType().Name}({lastTarget?.Name})");
        require(disclosure.Bounds.Height >= 21 && disclosureHit, "tree-disclosure-edge-hits-button");

        await DoubleTapAsync(container, ct);
        require(ReferenceEquals(tree.SelectedItem, empty) && empty.Node.IsExpanded && empty.Detail == "空"
            && !folder.Node.IsExpanded, "tree-double-tap-uses-hit-row-and-shows-empty");
        tree.SelectedItem = folder;
        await PressAsync(Key.Right);
        tree.SelectedItem = rows.Single(row => row.Name == "nested.txt");
        await PressAsync(Key.Enter);
        require(_viewModel.FilePath == path && _editor.Document.Text == "tree body", "tree-enter-opens-source");
        require(_editor.TextArea.IsFocused, "tree-enter-focuses-editor");

        _viewModel.CloseFile();
        var query = _window.FindControl<TextBox>("SearchQuery")!;
        var searchModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var movedFocus = false;
        void OnStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (movedFocus || args.PropertyName != nameof(MainWindowViewModel.Status)
                || !_viewModel.Status.StartsWith("読み込み中…", StringComparison.Ordinal)) return;
            movedFocus = true;
            RaiseSearchKey(tree, new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = searchModifier | KeyModifiers.Shift
            });
        }
        _viewModel.PropertyChanged += OnStatusChanged;
        try { await PressAsync(Key.Enter); }
        finally { _viewModel.PropertyChanged -= OnStatusChanged; }
        await Frame(ct);
        require(movedFocus && query.IsFocused && _viewModel.FilePath == path && _editor.Document.Text == "tree body",
            "tree-open-preserves-newer-search-focus");

        const int extraFiles = 300;
        for (var number = 0; number < extraFiles; number++)
            await File.WriteAllTextAsync(Path.Combine(branch.FullName, $"item-{number:D3}.txt"), "", ct);
        tree.SelectedItem = folder;
        tree.Focus();
        await PressAsync(Key.F5);
        require(rows.Count == extraFiles + 4 && rows[1].Name == "item-000.txt"
            && _editor.Document.Text == "tree body", "tree-f5-refreshes-branch-and-keeps-document");
        var lastFile = rows[^2];
        var realized = tree.GetVisualDescendants().OfType<ListBoxItem>().Count();
        require(realized > 0 && realized < rows.Count && tree.ContainerFromItem(lastFile) is null,
            "tree-virtualizes-offscreen-items");
        tree.ScrollIntoView(lastFile);
        await Frame(ct);
        await Frame(ct);
        require(tree.ContainerFromItem(lastFile) is { IsVisible: true }, "tree-scroll-realizes-offscreen-file");
    }

    private async Task CheckTabsAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        while (_viewModel.HasTabs) _viewModel.CloseFile();
        var firstPath = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "first")).FullName, "shared.txt");
        var secondPath = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "second")).FullName, "shared.txt");
        await File.WriteAllTextAsync(firstPath, "first body", ct);
        await File.WriteAllTextAsync(secondPath, "second body", ct);
        inputs.Add(firstPath, hash(firstPath));
        inputs.Add(secondPath, hash(secondPath));
        await _viewModel.OpenFilesAsync([firstPath, secondPath], OpenOrigin.Menu);
        await Frame(ct);
        var list = _window.FindControl<ListBox>("TabList")!;
        var first = _viewModel.Tabs[0];
        var second = _viewModel.Tabs[1];
        require(list.IsEffectivelyVisible && first.Label.Contains("first") && second.Label.Contains("second")
            && _viewModel.Tabs.Count == 2 && _editor.Document.Text == "second body", "tabs-same-name-distinct-labels");
        list.ScrollIntoView(second);
        await Frame(ct);
        var item = (ListBoxItem)list.ContainerFromItem(second)!;
        var close = item.GetVisualDescendants().OfType<Button>().Single();
        var closeOrigin = close.TranslatePoint(default, item);
        var tabScrollBar = list.GetVisualDescendants().OfType<ScrollBar>()
            .Single(scrollBar => scrollBar.Orientation == Avalonia.Layout.Orientation.Horizontal);
        var tabScrollHeight = tabScrollBar.IsEffectivelyVisible ? tabScrollBar.Bounds.Height : 0;
        require(Math.Abs(list.Bounds.Height - 28 - tabScrollHeight) < 1 && tabScrollHeight <= 8.5
            && close.Bounds.Height >= 23
            && closeOrigin is { Y: >= 0 } origin && origin.Y + close.Bounds.Height <= item.Bounds.Height + 0.5,
            "tabs-compact-height-and-close-button");
        var visibleIndicators = list.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("tab-indicator") && border.IsEffectivelyVisible).ToArray();
        require(visibleIndicators.Length == 1 && visibleIndicators[0].GetVisualAncestors().Contains(item)
            && visibleIndicators[0].Bounds.Height == 2, "reading-only-selected-tab-has-underline");
        var secondDocument = _editor.Document;

        list.SelectedItem = first;
        await Frame(ct);
        require(_viewModel.FilePath == firstPath && _editor.Document.Text == "first body"
            && _window.Title == $"{firstPath} — codeView", "tabs-selection-attaches-document");
        await _viewModel.OpenFilesAsync([secondPath], OpenOrigin.Menu);
        await Frame(ct);
        require(_viewModel.Tabs.Count == 2 && ReferenceEquals(_editor.Document, secondDocument), "tabs-repeat-open-reuses-document");

        async Task<KeyEventArgs> PressAsync(Key key, KeyModifiers modifiers)
        {
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
            RaiseSearchKey(_editor.TextArea, args);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            return args;
        }

        var next = await PressAsync(Key.Tab, KeyModifiers.Control);
        require(next.Handled && ReferenceEquals(list.SelectedItem, first) && _editor.TextArea.IsFocused,
            "tabs-ctrl-tab-wraps-and-focuses-editor");
        var previous = await PressAsync(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
        require(previous.Handled && ReferenceEquals(list.SelectedItem, second)
            && ReferenceEquals(_editor.Document, secondDocument), "tabs-ctrl-shift-tab-wraps-back");

        list.ScrollIntoView(first);
        await Frame(ct);
        var container = (ListBoxItem)list.ContainerFromItem(first)!;
        container.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        require(_viewModel.Tabs.Count == 1 && ReferenceEquals(list.SelectedItem, second)
            && ReferenceEquals(_editor.Document, secondDocument), "tabs-close-button-keeps-active-document");
        var closeModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        await _viewModel.OpenFilesAsync([firstPath], OpenOrigin.Menu);
        await Frame(ct);
        var search = _window.FindControl<TextBox>("SearchQuery")!;
        _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);
        search.Focus();
        var searchFocused = search.IsFocused;
        var closeKey = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, KeyModifiers = closeModifier, Handled = true
        };
        RaiseSearchKey(search, closeKey);
        await Frame(ct);
        require(searchFocused && _window.IsVisible && _viewModel.Tabs.Count == 1 && _viewModel.FilePath == secondPath,
            "tabs-close-shortcut-from-search-closes-only-active-tab");
        _viewModel.SearchPanel.IsVisible = false;
        var lastClose = await PressAsync(Key.W, closeModifier);
        require(lastClose.Handled && _window.IsVisible && !_viewModel.HasTabs && !_viewModel.HasDocument
            && !_editor.TextArea.IsEffectivelyVisible && !list.IsEffectivelyVisible && _window.Title == "codeView",
            "tabs-close-shortcut-clears-last-tab");
        var openFile = _window.FindControl<Button>("WorkspaceEmptyOpenFileButton")!;
        var openFolder = _window.FindControl<Button>("WorkspaceEmptyOpenFolderButton")!;
        var searchWorkspace = _window.FindControl<Button>("WorkspaceEmptySearchButton")!;
        require(openFile is { IsEffectivelyVisible: true, IsEnabled: true }
            && openFolder is { IsEffectivelyVisible: true, IsEnabled: true }
            && searchWorkspace is { IsEffectivelyVisible: true, IsEnabled: true }
            && string.Equals(Avalonia.Automation.AutomationProperties.GetName(openFile), UiStrings.OpenFile, StringComparison.Ordinal)
            && string.Equals(Avalonia.Automation.AutomationProperties.GetName(openFolder), UiStrings.OpenFolder, StringComparison.Ordinal)
            && openFile.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == UiStrings.OpenFile)
            && openFolder.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == UiStrings.OpenFolder),
            "empty-view-offers-file-and-folder");
        var fileRing = openFile.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "FocusRing");
        var folderRing = openFolder.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "FocusRing");
        var primaryButton = _window.FindControl<Button>("GoToLineSubmit")!;
        require(openFile.Background is Avalonia.Media.ISolidColorBrush { Color: var fileFill }
            && fileFill == Avalonia.Media.Color.Parse("#15181E")
            && openFolder.Background is Avalonia.Media.ISolidColorBrush { Color: var folderFill }
            && folderFill == Avalonia.Media.Color.Parse("#15181E")
            && openFile.BorderThickness == new Thickness(1) && openFolder.BorderThickness == new Thickness(1)
            && primaryButton.Classes.Contains("primary")
            && !fileRing.IsVisible && !folderRing.IsVisible,
            "ink-open-buttons-show-primary-and-secondary");
        require(openFile.Focus(NavigationMethod.Tab) && fileRing.IsVisible
            && openFolder.Focus(NavigationMethod.Tab) && folderRing.IsVisible && !fileRing.IsVisible,
            "ink-button-ring-follows-keyboard-focus");

        var overflowPaths = new List<string>();
        for (var index = 0; index < 10; index++)
        {
            var path = Path.Combine(root, $"Tab-{index:D2}-LongFileNameForHorizontalScrolling.txt");
            await File.WriteAllTextAsync(path, "tab body", ct);
            inputs.Add(path, hash(path));
            overflowPaths.Add(path);
        }
        await _viewModel.OpenFilesAsync(overflowPaths, OpenOrigin.Menu);
        await Frame(ct);
        require(_editor.TextArea.IsEffectivelyVisible && _editor.ShowLineNumbers
            && !openFile.IsEffectivelyVisible && !openFolder.IsEffectivelyVisible,
            "document-view-hides-empty-actions");
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>()
            .Single(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal);
        var barTop = bar.TranslatePoint(default, list);
        var items = list.GetVisualDescendants().OfType<ListBoxItem>().Where(item => item.IsEffectivelyVisible).ToArray();
        require(bar.IsEffectivelyVisible && Math.Abs(bar.Bounds.Height - 8) < 0.5 && scroll.Extent.Width > scroll.Viewport.Width
            && items.Length > 0 && barTop is { } top
            && items.All(item => item.TranslatePoint(new Point(0, item.Bounds.Height), list) is { } bottom && bottom.Y <= top.Y + 0.5),
            "tabs-overflow-scrollbar-below-items");
        var offsetBeforeScroll = scroll.Offset.X;
        if (offsetBeforeScroll > bar.Maximum / 2) bar.ScrollToHome();
        else bar.ScrollToEnd();
        require(Math.Abs(scroll.Offset.X - offsetBeforeScroll) > 0.5, "tabs-overflow-compact-bar-scrolls");

        while (_viewModel.Tabs.Count > 1) _viewModel.CloseFile();
        await Frame(ct);
        require(!bar.IsEffectivelyVisible && Math.Abs(list.Bounds.Height - 28) < 1,
            "tabs-overflow-restores-compact-height");
        _viewModel.CloseFile();
    }

    private async Task CheckTabViewStateAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var firstPath = Path.Combine(root, "view-first.txt");
        var secondPath = Path.Combine(root, "view-second.txt");
        static string Body(string word) => word + "\n" + string.Concat(Enumerable.Repeat(new string('a', 600) + "\n", 160));
        await File.WriteAllTextAsync(firstPath, Body("FirstToken"), ct);
        await File.WriteAllTextAsync(secondPath, Body("SecondToken"), ct);
        inputs.Add(firstPath, hash(firstPath));
        inputs.Add(secondPath, hash(secondPath));
        await _viewModel.OpenFilesAsync([firstPath, secondPath], OpenOrigin.Menu);
        await Frame(ct);
        var tabs = _window.FindControl<ListBox>("TabList")!;
        var search = _viewModel.InFileSearch;
        var query = _window.FindControl<TextBox>("InFileQuery")!;
        var scrollable = (IScrollable)_editor.TextArea.TextView;
        var first = _viewModel.Tabs[0];
        var second = _viewModel.Tabs[1];

        async Task SelectAsync(TabViewModel tab)
        {
            tabs.SelectedItem = tab;
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            await Frame(ct);
        }

        async Task<Vector> SetAsync(TabViewModel tab, string word, bool wholeWord, int line, int column, Vector offset)
        {
            await SelectAsync(tab);
            search.IsVisible = true;
            search.WholeWord = wholeWord;
            query.Text = word;
            await _viewModel.PendingWork.WaitAsync(ct);
            _editor.TextArea.Caret.Line = line;
            _editor.TextArea.Caret.Column = column;
            await Frame(ct);
            scrollable.Offset = offset;
            await Frame(ct);
            return scrollable.Offset;
        }

        var firstOffset = await SetAsync(first, "FirstToken", true, 55, 120, new(560, 720));
        var secondOffset = await SetAsync(second, "SecondToken", false, 91, 200, new(920, 1220));
        require(firstOffset.X > 0 && firstOffset.Y > 0 && secondOffset.X > firstOffset.X
            && secondOffset.Y > firstOffset.Y, "tab-view-distinct-scroll-offsets");
        var area = _editor.TextArea;
        var numbers = area.LeftMargins.OfType<LineNumberMargin>().Single();
        var gitMargin = area.LeftMargins.OfType<GitDiffMargin>().Single();
        var expectedGitWidth = _viewModel.IsGitRepositoryActive ? CodeView.Git.GitLimits.GutterWidth : 0;
        var actualGitWidth = gitMargin.IsVisible ? gitMargin.Bounds.Width : 0;
        require(!area.LeftMargins.Any(DottedLineMargin.IsDottedLineMargin)
            && Math.Abs(actualGitWidth - expectedGitWidth) <= 0.5
            && numbers.TranslatePoint(new Point(numbers.Bounds.Width, 0), area) is { } numbersEnd
            && area.TextView.TranslatePoint(default, area) is { } textStart
            && Math.Abs(textStart.X - numbersEnd.X - (16 + actualGitWidth)) <= 1,
            "line-number-gap-without-separator-after-horizontal-scroll");

        static bool SameOffset(Vector left, Vector right) => Math.Abs(left.X - right.X) <= 1
            && Math.Abs(left.Y - right.Y) <= 1;
        await SelectAsync(first);
        require(_editor.TextArea.Caret.Line == 55 && _editor.TextArea.Caret.Column == 120
            && SameOffset(scrollable.Offset, firstOffset), "tab-view-restores-first-caret-and-scroll");
        require(query.Text == "FirstToken" && search.WholeWord && search.Matches.Count == 1,
            "tab-view-restores-first-search-conditions");

        await SelectAsync(second);
        require(_editor.TextArea.Caret.Line == 91 && _editor.TextArea.Caret.Column == 200
            && SameOffset(scrollable.Offset, secondOffset), "tab-view-restores-second-caret-and-scroll");
        require(query.Text == "SecondToken" && !search.WholeWord && search.Matches.Count == 1,
            "tab-view-restores-second-search-conditions");
        var secondHandle = second.State.File!.Document;
        query.Text = "unused first query";
        query.Text = "unused second query";
        query.Text = "SecondToken";
        tabs.SelectedItem = first;
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(ReferenceEquals(tabs.SelectedItem, first) && query.Text == "FirstToken"
            && search.Matches.Count == 1 && secondHandle.ActiveReadLeases == 0,
            "tab-view-rapid-query-change-then-switch-keeps-current-results");
        await SelectAsync(second);
        require(query.Text == "SecondToken" && search.Matches.Count == 1,
            "tab-view-reopened-search-uses-last-query");

        query.Text = "closing query";
        var handle = second.State.File!.Document;
        _viewModel.CloseFile();
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(handle.IsReleased && handle.ActiveReadLeases == 0 && query.Text == "FirstToken"
            && search.Matches.Count == 1, "tab-view-close-releases-source-and-restores-search");
    }

    private async Task CheckWorkspaceSwitchAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var oldRoot = Directory.CreateDirectory(Path.Combine(root, "workspace-old")).FullName;
        var newRoot = Directory.CreateDirectory(Path.Combine(root, "workspace-new")).FullName;
        var oldPath = Path.Combine(oldRoot, "old.txt");
        var newPath = Path.Combine(newRoot, "new.txt");
        var branch = Directory.CreateDirectory(Path.Combine(oldRoot, "branch"));
        await File.WriteAllTextAsync(oldPath, "WorkspaceMarker", ct);
        await File.WriteAllTextAsync(newPath, "WorkspaceMarker", ct);
        inputs.Add(oldPath, hash(oldPath));
        inputs.Add(newPath, hash(newPath));
        var panel = _viewModel.SearchPanel;

        await _viewModel.OpenFilesAsync([oldRoot], OpenOrigin.Menu);
        await _viewModel.OpenFilesAsync([oldPath], OpenOrigin.Menu);
        await Frame(ct);
        var oldBranch = _viewModel.FileTree.Rows.Single(row => row.Node.Entry.Path.FullPath == branch.FullName);
        panel.Query = "WorkspaceMarker";
        panel.UseRegex = false;
        await panel.StartAsync().WaitAsync(ct);
        var oldResult = panel.Rows.Single();
        require(_viewModel.WorkspacePath == oldRoot && _viewModel.Tabs.Count == 1 && _viewModel.FilePath == oldPath
            && oldResult.FullPath == oldPath && panel.CanActivate(oldResult),
            "workspace-first-root-search-results");

        await _viewModel.OpenFilesAsync([newRoot], OpenOrigin.Menu);
        await Frame(ct);
        require(_viewModel.WorkspacePath == newRoot && _viewModel.FileTree.Rows.Single().Path == newPath
            && !_viewModel.FileTree.IsCurrentRow(oldBranch), "workspace-switch-replaces-tree");
        require(_viewModel.Tabs.Count == 0 && !_viewModel.HasDocument && _editor.Document is null
            && _viewModel.IsEmptyWorkspaceVisible, "workspace-switch-closes-open-tabs");
        require(panel.Rows.Count == 0 && !panel.CanActivate(oldResult) && _viewModel.CanSearchWorkspace,
            "workspace-switch-invalidates-previous-results");
        await _viewModel.ExpandTreeRowAsync(oldBranch);
        await _viewModel.ActivateSearchResultAsync(oldResult);
        require(_viewModel.Tabs.Count == 0 && _editor.Document is null
            && _viewModel.FileTree.Rows.Count == 1, "workspace-old-row-cannot-replace-current-view");
        await panel.StartAsync().WaitAsync(ct);
        var superseded = panel.CurrentOperation;
        panel.Query = "missing-A";
        var firstSearch = panel.StartAsync();
        var firstOperation = panel.CurrentOperation;
        panel.Query = "missing-B";
        var secondSearch = panel.StartAsync();
        var secondOperation = panel.CurrentOperation;
        panel.Query = "WorkspaceMarker";
        var lastSearch = panel.StartAsync();
        await Task.WhenAll(firstSearch, secondSearch, lastSearch).WaitAsync(ct);
        require(!ReferenceEquals(superseded, panel.CurrentOperation)
            && firstOperation?.CancellationCause == SearchCancellationCause.Replaced
            && secondOperation?.CancellationCause == SearchCancellationCause.Replaced
            && panel.Rows.Count == 1 && panel.Rows[0].FullPath == newPath,
            "workspace-rapid-replacement-publishes-last-search-only");
        var currentResult = panel.Rows.Single();
        require(currentResult.FullPath == newPath && panel.CanActivate(currentResult), "workspace-search-uses-new-root");

        var resultList = _window.FindControl<ListBox>("SearchResultsList")!;
        await Frame(ct);
        resultList.SelectedItem = currentResult;
        var backgroundTap = await DoubleTapAsync(resultList, ct);
        require(!backgroundTap.Handled && _editor.Document is null,
            "search-double-tap-background-does-not-open-selection");
        var resultContainer = (ListBoxItem)resultList.ContainerFromItem(currentResult)!;
        var snippet = resultContainer.GetVisualDescendants().OfType<TextBlock>().Last();
        var resultTap = await DoubleTapAsync(snippet, ct);
        await Frame(ct);
        if (!resultTap.Handled || _viewModel.FilePath != newPath || _editor.SelectedText != "WorkspaceMarker"
            || !_editor.TextArea.IsFocused)
            Console.Error.WriteLine($"Search result move handled={resultTap.Handled}, path={_viewModel.FilePath}, "
                + $"selection={_editor.SelectionStart}+{_editor.SelectionLength}, focused={_editor.TextArea.IsFocused}, status={_viewModel.Status}");
        require(resultTap.Handled && _viewModel.FilePath == newPath && _editor.SelectedText == "WorkspaceMarker"
            && _editor.TextArea.IsFocused, "search-double-tap-opens-hit-and-selects-text");

        await File.WriteAllTextAsync(newPath, "External edit", ct);
        inputs[newPath] = hash(newPath);
        await DoubleTapAsync(snippet, ct);
        require(_viewModel.FilePath == newPath && _editor.SelectionLength == 0
            && _viewModel.Status.Contains("再検索") && _editor.Document?.Text == "WorkspaceMarker",
            "search-double-tap-stale-hit-keeps-document-without-selection");
        var openTabs = _viewModel.Tabs.ToArray();
        var openDocument = _editor.Document;

        _viewModel.CloseWorkspace();
        await Frame(ct);
        require(!_viewModel.HasWorkspace && !_viewModel.CanSearchWorkspace && !panel.CanStart
            && panel.Rows.Count == 0 && !_viewModel.FileTree.HasRows && _viewModel.Tabs.SequenceEqual(openTabs)
            && ReferenceEquals(openDocument, _editor.Document), "workspace-close-preserves-open-tabs");
    }

    private async Task CheckTreeLinksAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "link-workspace")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(root, "link-target")).FullName;
        var target = Path.Combine(external, "source.txt");
        var fileLink = Path.Combine(workspace, "file-link.txt");
        var folderLink = Path.Combine(workspace, "folder-link");
        var regular = Path.Combine(workspace, "regular.txt");
        const string body = "LinkedOnlyMarker";
        await File.WriteAllTextAsync(target, body, ct);
        await File.WriteAllTextAsync(regular, "plain text", ct);
        File.CreateSymbolicLink(fileLink, target);
        Directory.CreateSymbolicLink(folderLink, external);
        Directory.CreateSymbolicLink(Path.Combine(external, "cycle"), workspace);
        inputs.Add(target, hash(target));
        inputs.Add(regular, hash(regular));

        await _viewModel.OpenFilesAsync([workspace], OpenOrigin.Menu);
        await Frame(ct);
        var rows = _viewModel.FileTree.Rows;
        require(rows.Select(row => row.Name).SequenceEqual(["folder-link", "file-link.txt", "regular.txt"])
            && rows[0].Detail == "リンク" && rows[1].Detail == "リンク", "tree-links-visible-in-name-order");
        var tree = _window.FindControl<ListBox>("FileTreeList")!;
        var existing = _editor.Document;

        async Task OpenSelectedAsync(FileTreeRow row)
        {
            tree.SelectedItem = row;
            RaiseSearchKey(tree, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
        }

        await OpenSelectedAsync(rows[0]);
        require(rows.Count == 3 && !rows[0].CanExpand && _viewModel.WorkspacePath == workspace
            && ReferenceEquals(_editor.Document, existing), "tree-folder-link-does-not-expand");
        var panel = _viewModel.SearchPanel;
        panel.Query = body;
        await panel.StartAsync().WaitAsync(ct);
        require(panel.Rows.Count == 0 && !panel.IsRunning, "tree-links-not-followed-by-workspace-search");

        await OpenSelectedAsync(rows[1]);
        require(_viewModel.FilePath == fileLink && _editor.Document.Text == body && _editor.TextArea.IsFocused,
            "tree-file-link-explicitly-opens");
        await _viewModel.OpenFilesAsync([folderLink], OpenOrigin.Menu);
        await Frame(ct);
        require(_viewModel.WorkspacePath == folderLink && rows.Select(row => row.Name).SequenceEqual(["cycle", "source.txt"])
            && !rows[0].CanExpand && _viewModel.Tabs.Count == 0 && _editor.Document is null,
            "tree-folder-link-explicit-root-and-cycle-blocked");
        await panel.StartAsync().WaitAsync(ct);
        require(panel.Rows.Single().FullPath == target, "tree-search-resolves-explicit-root");
    }

    private async Task CheckFileDropAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        var firstRoot = Directory.CreateDirectory(Path.Combine(root, "drop-first")).FullName;
        var secondRoot = Directory.CreateDirectory(Path.Combine(root, "drop-second")).FullName;
        var path = Path.Combine(firstRoot, "日本語 空白 #.txt");
        const string content = "first line\r\n本文";
        await File.WriteAllTextAsync(path, content, ct);
        var overlayDropPath = Path.Combine(secondRoot, "overlay-drop.cs");
        await File.WriteAllTextAsync(overlayDropPath, "class OverlayDrop {}\n", ct);
        inputs.Add(path, hash(path));
        inputs.Add(overlayDropPath, hash(overlayDropPath));
        var storage = _window.StorageProvider;
        using var file = await storage.TryGetFileFromPathAsync(new Uri(path)) ?? throw new IOException(path);
        using var overlayFile = await storage.TryGetFileFromPathAsync(new Uri(overlayDropPath)) ?? throw new IOException(overlayDropPath);
        using var first = await storage.TryGetFolderFromPathAsync(new Uri(firstRoot)) ?? throw new IOException(firstRoot);
        using var second = await storage.TryGetFolderFromPathAsync(new Uri(secondRoot)) ?? throw new IOException(secondRoot);

        async Task<DragEventArgs> DropAsync(DragDropEffects effects, params DataTransferItem[] items)
        {
            using var data = new DataTransfer();
            foreach (var item in items) data.Add(item);
            var area = _editor.TextArea;
            var args = new DragEventArgs(DragDrop.DropEvent, data, area, new Point(12, 12), KeyModifiers.None)
            { DragEffects = effects };
            area.RaiseEvent(args);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            return args;
        }

        var existing = _editor.Document;
        var workspace = _viewModel.WorkspacePath;
        var move = await DropAsync(DragDropEffects.Move, DataTransferItem.CreateFile(file));
        require(move.Handled && move.DragEffects == DragDropEffects.None && ReferenceEquals(existing, _editor.Document),
            "drop-move-only-rejected");
        var invalidFile = new DataTransferItem();
        invalidFile.Set<IStorageItem>(DataFormat.File, () => null!);
        var mixed = await DropAsync(DragDropEffects.Copy, DataTransferItem.CreateFile(first), invalidFile);
        require(mixed.Handled && mixed.DragEffects == DragDropEffects.None && _viewModel.WorkspacePath == workspace
            && ReferenceEquals(existing, _editor.Document), "drop-mixed-invalid-rejected-atomically");

        var tooMany = await DropAsync(DragDropEffects.Copy,
            Enumerable.Range(0, StartupOpenQueue.MaxPaths + 1).Select(_ => DataTransferItem.CreateFile(file)).ToArray());
        require(tooMany.Handled && tooMany.DragEffects == DragDropEffects.None && _viewModel.WorkspacePath == workspace
            && ReferenceEquals(existing, _editor.Document) && _viewModel.Status.Contains("ドロップの項目数またはパス文字数が上限"),
            "drop-over-limit-reports-rejection");

        var accepted = await DropAsync(DragDropEffects.Copy | DragDropEffects.Move,
            DataTransferItem.CreateFile(first), DataTransferItem.CreateFile(file), DataTransferItem.CreateFile(second));
        require(accepted.Handled && accepted.DragEffects == DragDropEffects.Copy && _viewModel.WorkspacePath == firstRoot
            && _viewModel.FilePath == path && _editor.Document.Text == content && _editor.IsReadOnly
            && _viewModel.Status.Contains("後続のフォルダ1件"), "drop-file-and-first-folder-open-read-only");

        var dropOverlay = _window.FindControl<Border>("FileDropOverlay")!;
        var searchQuery = _window.FindControl<TextBox>("SearchQuery")!;
        var wasSearchVisible = _viewModel.SearchPanel.IsVisible;
        if (!wasSearchVisible && _viewModel.CanSearchWorkspace) _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);

        using var fileAndMetadata = new DataTransfer();
        fileAndMetadata.Add(DataTransferItem.CreateFile(overlayFile));
        fileAndMetadata.Add(DataTransferItem.CreateText("explorer-metadata"));

        var dragEnter = new DragEventArgs(DragDrop.DragEnterEvent, fileAndMetadata, _editor.TextArea, new Point(12, 12), KeyModifiers.None)
        { DragEffects = DragDropEffects.Copy };
        _editor.TextArea.RaiseEvent(dragEnter);
        await Frame(ct);
        var overlayShownOnEnter = dragEnter.Handled && dragEnter.DragEffects == DragDropEffects.Copy
            && dropOverlay.IsVisible && !dropOverlay.IsHitTestVisible;

        var dragOverSearch = new DragEventArgs(DragDrop.DragOverEvent, fileAndMetadata, searchQuery, new Point(12, 12), KeyModifiers.None)
        { DragEffects = DragDropEffects.Copy };
        searchQuery.RaiseEvent(dragOverSearch);
        await Frame(ct);
        var overlayShownOverSearch = dragOverSearch.Handled && dragOverSearch.DragEffects == DragDropEffects.Copy
            && dropOverlay.IsVisible;

        var dragLeave = new DragEventArgs(DragDrop.DragLeaveEvent, fileAndMetadata, searchQuery, new Point(12, 12), KeyModifiers.None);
        searchQuery.RaiseEvent(dragLeave);
        await Frame(ct);
        var overlayHiddenOnLeave = !dropOverlay.IsVisible;

        using var textOnly = new DataTransfer();
        textOnly.Add(DataTransferItem.CreateText("not-a-file"));
        var textDragOver = new DragEventArgs(DragDrop.DragOverEvent, textOnly, _editor.TextArea, new Point(12, 12), KeyModifiers.None)
        { DragEffects = DragDropEffects.Copy };
        _editor.TextArea.RaiseEvent(textDragOver);
        await Frame(ct);
        var textDragRejected = textDragOver.Handled && textDragOver.DragEffects == DragDropEffects.None && !dropOverlay.IsVisible;

        var dropOnSearch = new DragEventArgs(DragDrop.DropEvent, fileAndMetadata, searchQuery, new Point(12, 12), KeyModifiers.None)
        { DragEffects = DragDropEffects.Copy };
        searchQuery.RaiseEvent(dropOnSearch);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        if (!wasSearchVisible) _viewModel.SearchPanel.IsVisible = false;
        await Frame(ct);
        require(overlayShownOnEnter && overlayShownOverSearch && overlayHiddenOnLeave && textDragRejected
            && dropOnSearch.Handled && dropOnSearch.DragEffects == DragDropEffects.Copy
            && !dropOverlay.IsVisible && _viewModel.FilePath == overlayDropPath,
            "drop-overlay-shows-on-drag-and-ignores-nonfile-items");
    }

    private async Task CheckSingleFileDisplayAsync(string root, Dictionary<string, string> inputs, Func<string, string> hash,
        Action<bool, string> require, CancellationToken ct)
    {
        while (_viewModel.HasTabs) _viewModel.CloseFile();
        _viewModel.CloseWorkspace();
        var empty = Path.Combine(root, "empty.txt");
        var binary = Path.Combine(root, "binary.dat");
        var text = Path.Combine(root, "small.txt");
        const string content = "先頭\r\n最終行";
        await File.WriteAllTextAsync(empty, "", ct);
        await File.WriteAllBytesAsync(binary, [0, 1, 2, 0, 3], ct);
        await File.WriteAllTextAsync(text, content, ct);
        foreach (var path in new[] { empty, binary, text }) inputs.Add(path, hash(path));
        var status = _window.FindControl<TextBlock>("DocumentStatus")!;
        var sawLoading = false;
        void ObserveLoading(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainWindowViewModel.Status)
                && _viewModel.SelectedTab?.State.Status == TabStatus.Loading
                && status.Text?.StartsWith("読み込み中…", StringComparison.Ordinal) == true)
                sawLoading = true;
        }

        _viewModel.PropertyChanged += ObserveLoading;
        try { await _viewModel.OpenFilesAsync([empty], OpenOrigin.Menu); }
        finally { _viewModel.PropertyChanged -= ObserveLoading; }
        await Frame(ct);
        require(sawLoading, "single-file-loading-status-is-bound");
        require(_viewModel.HasDocument && _editor.Document.TextLength == 0 && _editor.IsReadOnly
            && _editor.TextArea.IsEffectivelyVisible && !status.IsEffectivelyVisible, "single-file-empty-is-readable");

        await _viewModel.OpenFilesAsync([binary], OpenOrigin.Menu);
        await Frame(ct);
        require(!_viewModel.HasDocument && _viewModel.SelectedTab?.State.Status == TabStatus.Failed
            && !_editor.TextArea.IsEffectivelyVisible && status.IsEffectivelyVisible
            && status.Text?.Contains("バイナリのため表示できません") == true,
            "single-file-binary-is-rejected-with-status");

        await _viewModel.OpenFilesAsync([text], OpenOrigin.Menu);
        await Frame(ct);
        var readOnly = _window.FindControl<TextBlock>("ReadOnlyStatus")!;
        require(!_viewModel.HasWorkspace && _viewModel.FilePath == text && _editor.Document.Text == content
            && _editor.IsReadOnly && !status.IsEffectivelyVisible
            && readOnly.IsEffectivelyVisible && readOnly.Text == "読み取り専用",
            "single-file-valid-open-recovers-after-failure");

        var statusBar = _window.FindControl<Border>("StatusBar")!;
        var footerHeight = statusBar.Bounds.Height;
        var editorHeight = _editor.Bounds.Height;
        _viewModel.SetStatus("検索結果へ移動しました。");
        await Frame(ct);
        require(status.IsEffectivelyVisible && status.Text == "検索結果へ移動しました。"
            && status.TranslatePoint(new Point(0, status.Bounds.Height / 2), statusBar) is { } messageCenter
            && readOnly.TranslatePoint(new Point(0, readOnly.Bounds.Height / 2), statusBar) is { } readOnlyCenter
            && Math.Abs(messageCenter.Y - readOnlyCenter.Y) < 1
            && statusBar.Bounds.Height == footerHeight && _editor.Bounds.Height == editorHeight,
            "status-message-shares-single-row-with-readonly");

        var longMessage = new string('長', 180) + "\n再読み込みしてください。";
        _viewModel.SetStatus(longMessage);
        await Frame(ct);
        ToolTip.SetIsOpen(status, true);
        try
        {
            await Frame(ct);
            var position = _window.FindControl<TextBlock>("CaretPositionStatus")!;
            var encoding = _window.FindControl<Button>("ActiveEncoding")!;
            require(statusBar.Bounds.Height == footerHeight && _editor.Bounds.Height == editorHeight
                && status.Text == longMessage && ToolTip.GetTip(status) is TextBlock tip && tip.Text == longMessage
                && status.TranslatePoint(new Point(status.Bounds.Width, 0), statusBar) is { } messageEnd
                && position.TranslatePoint(default, statusBar) is { } positionStart && messageEnd.X <= positionStart.X
                && encoding.IsEffectivelyVisible && encoding.IsEnabled,
                "status-long-message-preserves-editor-and-tooltip");
        }
        finally
        {
            ToolTip.SetIsOpen(status, false);
            _viewModel.SetStatus("");
        }
    }

    private async Task CheckLargePlainDocumentAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        const int size = 10 * 1024 * 1024;
        const string marker = "EndOfLargeSource";
        var workspace = Directory.CreateDirectory(Path.Combine(root, "large-search")).FullName;
        var path = Path.Combine(workspace, "large-source.cs");
        var row = "//" + new string('a', 509) + "\n";
        var matchRow = "// needle " + new string('a', 501) + "\n";
        var content = string.Concat(Enumerable.Range(0, size / row.Length)
            .Select(index => index % 16 == 0 ? matchRow : row)) + marker;
        await File.WriteAllTextAsync(path, content, ct);
        inputs.Add(path, hash(path));

        await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(_editor.Document.TextLength == size + marker.Length && _editor.IsReadOnly
            && _viewModel.SyntaxStatus.Contains("本文上限")
            && !_editor.TextArea.TextView.LineTransformers.OfType<SyntaxColorizer>().Any(),
            "syntax-large-source-visible-without-color");
        if (Environment.GetEnvironmentVariable("CODEVIEW_CHROME_CAPTURE") == "1")
            await MeasureIdentifierAsync("10-MiB", offset: 4, horizontal: false, ct);

        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = modifier });
        await Frame(ct);
        var query = _window.FindControl<TextBox>("InFileQuery")!;
        query.Text = marker;
        await _viewModel.PendingWork.WaitAsync(ct);
        RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(_editor.SelectedText == marker && _editor.SelectionStart == size,
            "syntax-large-source-search-selects-original-tail");
        RaiseSearchKey(query, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        var existing = _editor.Document;
        var tabCount = _viewModel.Tabs.Count;
        await _viewModel.OpenFilesAsync([workspace], OpenOrigin.Menu);
        var panel = _viewModel.SearchPanel;
        panel.Query = "^" + marker + "$";
        panel.MatchCase = true;
        panel.UseRegex = true;
        await panel.StartAsync().WaitAsync(ct);
        await Frame(ct);
        var hit = panel.Rows.SingleOrDefault();
        require(hit is not null && hit.FullPath == path && panel.CanActivate(hit)
            && hit.Hit.Range.Offset == size && hit.Hit.Range.Start.Line == size / row.Length + 1
            && hit.Hit.Range.Start.Column == 1 && panel.Summary.Contains("検索完了"),
            "workspace-large-regex-result-is-committed-at-original-tail");

        var results = _window.FindControl<ListBox>("SearchResultsList")!;
        results.SelectedItem = hit;
        RaiseSearchKey(results, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        await Frame(ct);
        require(_viewModel.Tabs.Count == tabCount && ReferenceEquals(existing, _editor.Document)
            && _editor.SelectedText == marker && _editor.SelectionStart == size && _editor.TextArea.IsFocused,
            "workspace-large-result-reuses-tab-and-selects-original-tail");
        panel.Clear();
        await Frame(ct);
        require(panel.IsVisible && panel.Rows.Count == 0 && panel.AppliedConditions.Length == 0
            && ReferenceEquals(existing, _editor.Document), "workspace-large-results-clear-keeps-document");

        _viewModel.CloseWorkspace();
        _viewModel.CloseFile();
        await _viewModel.PendingWork.WaitAsync(ct);
    }

    private async Task CheckMethodNavigationAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "methods")).FullName;
        var caller = Path.Combine(workspace, "caller.cs");
        var declaration = Path.Combine(workspace, "method.cs");
        var incomplete = Path.Combine(workspace, "incomplete.cs");
        const string call = """
            class Caller {
                void Call(Worker worker, ClassTarget c, StructTarget s, InterfaceTarget i,
                    EnumTarget e, RecordTarget r, DelegateTarget d) {
                    worker.Compute();
                    var values = (worker.PropertyTarget, worker.FieldTarget);
                    MissingTarget();
                }
            }
            """;
        const string method = """
            class Worker {
                // int Compute() => 0;
                string description = "int Compute() => 0;";
                public int Compute() => 42;
                public int PropertyTarget { get; init; }
                public int FirstField = 1, FieldTarget = 2;
            }
            // class ClassTarget {}
            class ClassTarget {}
            struct StructTarget {}
            interface InterfaceTarget {}
            enum EnumTarget { A }
            record RecordTarget(int Value);
            delegate void DelegateTarget();
            """;
        await File.WriteAllTextAsync(caller, call, ct);
        await File.WriteAllTextAsync(declaration, method, ct);
        await File.WriteAllTextAsync(incomplete, "class Unfinished { int Compute;", ct);
        inputs.Add(caller, hash(caller));
        inputs.Add(declaration, hash(declaration));

        await _viewModel.OpenFilesAsync([workspace, caller], OpenOrigin.Menu);
        await Frame(ct);
        var panel = _viewModel.SearchPanel;
        var callOffset = call.IndexOf("Compute", StringComparison.Ordinal);
        async Task PressAsync(Key symbolKey)
        {
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs
                { RoutedEvent = InputElement.KeyDownEvent, Key = symbolKey });
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct);
            await Frame(ct);
        }

        _editor.Select(callOffset + 1, 0);
        await PressAsync(Key.F12);
        require(panel.Rows.Count == 1 && panel.Rows[0].FullPath == declaration && panel.CanActivate(panel.Rows[0])
            && panel.Summary.Contains("部分結果") && _viewModel.FilePath == caller && _editor.SelectionLength == 0,
            "method-definition-partial-search-does-not-auto-jump");
        File.Delete(incomplete);
        await PressAsync(Key.F12);
        var expected = method.LastIndexOf("Compute", StringComparison.Ordinal);
        require(panel.Rows.Count == 1 && panel.Rows[0].After.Contains("メソッド")
            && _viewModel.FilePath == declaration && _editor.SelectionStart == expected && _editor.SelectedText == "Compute",
            "method-definition-excludes-comment-and-string");

        await PressAsync(Key.F1);
        require(panel.Rows.Count == 4 && panel.Rows.All(panel.CanActivate)
            && panel.Rows.Count(row => row.FullPath == declaration) == 3
            && panel.Rows.Count(row => row.FullPath == caller) == 1, "method-reference-includes-comment-and-string");

        (string Name, string Kind)[] declarations =
        [
            ("ClassTarget", "型"), ("StructTarget", "型"), ("InterfaceTarget", "型"), ("EnumTarget", "型"),
            ("RecordTarget", "型"), ("DelegateTarget", "デリゲート"), ("PropertyTarget", "プロパティ"), ("FieldTarget", "フィールド")
        ];
        foreach (var (name, kind) in declarations)
        {
            await _viewModel.OpenFilesAsync([caller], OpenOrigin.Menu);
            await Frame(ct);
            _editor.Select(call.IndexOf(name, StringComparison.Ordinal) + 1, 0);
            await PressAsync(Key.F12);
            var offset = method.LastIndexOf(name, StringComparison.Ordinal);
            require(panel.Rows.Count == 1 && panel.CanActivate(panel.Rows[0]) && panel.Rows[0].After.Contains(kind)
                && _viewModel.FilePath == declaration && _editor.SelectionStart == offset
                && _editor.SelectedText == name && _editor.TextArea.IsFocused, $"basic-definition-{name}");
        }

        await _viewModel.OpenFilesAsync([caller], OpenOrigin.Menu);
        await Frame(ct);
        var missing = call.IndexOf("MissingTarget", StringComparison.Ordinal) + 1;
        _editor.Select(missing, 0);
        await PressAsync(Key.F12);
        require(panel.Rows.Count == 0 && panel.Summary.Contains("定義が見つかりません")
            && _viewModel.FilePath == caller && _editor.SelectionStart == missing && _editor.SelectionLength == 0,
            "basic-definition-missing-keeps-source");
    }

    private async Task CheckCppNavigationAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        const string cCall = "#include \"common.h\"\nint main(void) { return Compute(2); }\n";
        const string cBody = "/* int Compute(int n) {} */\r\nint Compute(int n) { return n; }\n";
        const string cppCall = "int main() { return api::Compute(2.0); }\n";
        const string cppBody = "namespace api { int Compute(double n) { return 1; } }\n";
        var workspace = Directory.CreateDirectory(Path.Combine(root, "cpp-navigation")).FullName;
        var c = await WriteAsync("c-launch.c", cCall);
        var implementation = await WriteAsync("c-implementation.c", cBody);
        await WriteAsync("common.h", "int Compute(int);\n");
        await WriteAsync("unrelated.cs", "class InvalidForCpp { int Compute(int n) => n; }\n");
        var panel = _viewModel.SearchPanel;
        await _viewModel.OpenFilesAsync([workspace], OpenOrigin.Menu);
        panel.IsVisible = false;
        await OpenAndSelectAsync(c, cCall);
        var key = await PressAsync();
        require(key.Handled && !panel.IsVisible && _viewModel.FilePath == implementation
            && _editor.SelectionStart == cBody.LastIndexOf("Compute", StringComparison.Ordinal)
            && _editor.SelectedText == "Compute" && _editor.TextArea.IsFocused
            && panel.Rows.Single().After.Contains("関数"),
            "c-f12-jumps-to-body-without-opening-panel");

        var cpp = await WriteAsync("cpp-launch.cpp", cppCall);
        var header = await WriteAsync("api.hpp", cppBody);
        await OpenAndSelectAsync(cpp, cppCall);
        key = await PressAsync();
        require(key.Handled && panel.IsVisible && panel.Rows.Count == 2 && panel.Rows.All(panel.CanActivate)
            && _viewModel.FilePath == cpp, "cpp-f12-chooses-among-c-and-cpp-definitions");
        var results = _window.FindControl<ListBox>("SearchResultsList")!;
        results.SelectedItem = panel.Rows.Single(row => row.FullPath == header);
        RaiseSearchKey(results, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct); await Frame(ct);
        require(_viewModel.FilePath == header && _editor.SelectionStart == cppBody.IndexOf("Compute", StringComparison.Ordinal)
            && _editor.SelectedText == "Compute" && _editor.TextArea.IsFocused,
            "cpp-candidate-enter-opens-original-header-position");

        var tagMenu = _window.FindControl<MenuItem>("UpdateCppTagsMenu")!;
        require(tagMenu.IsEnabled && panel.Description.Contains("簡易", StringComparison.Ordinal), "cpp-tags-wait-for-menu");
        tagMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(_viewModel.Status.Contains("タグを保存しました", StringComparison.Ordinal), "cpp-tags-created-by-menu");
        await OpenAndSelectAsync(cpp, cppCall);
        key = await PressAsync();
        require(key.Handled && panel.Description.Contains("定義タグ", StringComparison.Ordinal)
            && panel.Rows.Count == 2 && panel.Rows[0].FullPath == header && panel.IsVisible
            && _viewModel.FilePath == cpp, "cpp-tags-rank-explicit-qualifiers");
        await _viewModel.RefreshWorkspaceAsync();
        await _viewModel.PendingWork.WaitAsync(ct);
        await OpenAndSelectAsync(cpp, cppCall);
        key = await PressAsync();
        require(key.Handled && panel.Description.Contains("定義タグ", StringComparison.Ordinal)
            && panel.Rows.Count == 2 && panel.Rows[0].FullPath == header, "cpp-tags-reused-after-workspace-reopen");

        async Task<string> WriteAsync(string file, string contents)
        {
            var path = Path.Combine(workspace, file);
            await File.WriteAllTextAsync(path, contents, ct);
            inputs.Add(path, hash(path));
            return path;
        }

        async Task OpenAndSelectAsync(string path, string contents)
        {
            await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
            await Frame(ct);
            _editor.Select(contents.IndexOf("Compute", StringComparison.Ordinal) + 1, 0);
        }

        async Task<KeyEventArgs> PressAsync()
        {
            var key = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F12 };
            RaiseSearchKey(_editor.TextArea, key);
            await _viewModel.PendingWork.WaitAsync(ct);
            await Frame(ct); await Frame(ct);
            return key;
        }
    }

    private async Task CheckDocumentFontAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var source = Path.Combine(root, "reading-font.cs");
        var markdown = Path.Combine(root, "reading-font.md");
        await File.WriteAllTextAsync(source, string.Concat(Enumerable.Repeat("internal class Reader {}\n", 180)), ct);
        await File.WriteAllTextAsync(markdown, "# Reading size\n\nBody of the document\n\n```\nexample text\n```\n", ct);
        inputs.Add(source, hash(source));
        inputs.Add(markdown, hash(markdown));
        await _viewModel.OpenFilesAsync([source], OpenOrigin.Menu);
        await Frame(ct);
        var view = _editor.TextArea.TextView;
        var scrollable = (IScrollable)view;
        scrollable.Offset = new Vector(0, view.DefaultLineHeight * 40);
        await Frame(ct);
        view.EnsureVisualLines();
        var startLine = view.VisualLines[0].FirstDocumentLine.LineNumber;
        var initial = _editor.FontSize;
        require(initial == MainWindow.DefaultDocumentFontSize && initial == 13, "reading-font-defaults-to-13-dip");
        using var pointer = new Pointer(100023, PointerType.Mouse, true);
        var wheelUp = Wheel(view, KeyModifiers.Control, new Vector(0, 1));
        await Frame(ct);
        await Frame(ct);
        view.EnsureVisualLines();
        require(wheelUp.Handled && _editor.FontSize == initial + 1 &&
            Math.Abs(view.VisualLines[0].FirstDocumentLine.LineNumber - startLine) <= 1,
            "reading-font-control-wheel-enlarges-and-keeps-source-position");
        Wheel(view, KeyModifiers.Control, new Vector(0, -1));
        await Frame(ct);
        require(_editor.FontSize == initial, "reading-font-control-wheel-reduces-source");
        var offset = view.VerticalOffset;
        Wheel(view, KeyModifiers.None, new Vector(0, -1));
        await Frame(ct);
        require(_editor.FontSize == initial && view.VerticalOffset > offset, "reading-font-normal-wheel-still-scrolls");
        Click("IncreaseDocumentFontMenu");
        Click("IncreaseDocumentFontMenu");
        Click("DecreaseDocumentFontMenu");
        require(_editor.FontSize == initial + 1, "reading-font-view-menu-adjusts-source");
        Click("ResetDocumentFontMenu");
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var increase = Press(_editor.TextArea, Key.OemCloseBrackets, modifier);
        var decreaseMenu = _window.FindControl<MenuItem>("DecreaseDocumentFontMenu")!;
        var increaseMenu = _window.FindControl<MenuItem>("IncreaseDocumentFontMenu")!;
        require(increase.Handled && _editor.FontSize == initial + 1 && increaseMenu.InputGesture is { } increaseHint
            && increaseHint.Matches(increase) && increaseHint.ToString("p", null).EndsWith(']'),
            "reading-font-shortcut-enlarges-source-and-is-listed");
        var decrease = Press(_editor.TextArea, Key.OemOpenBrackets, modifier);
        require(decrease.Handled && _editor.FontSize == initial && decreaseMenu.InputGesture is { } decreaseHint
            && decreaseHint.Matches(decrease) && decreaseHint.ToString("p", null).EndsWith('['),
            "reading-font-shortcut-reduces-source-and-is-listed");
        await _viewModel.OpenFilesAsync([markdown], OpenOrigin.Menu);
        var surface = _window.FindControl<Border>("MarkdownSurface")!;
        while (surface.Child is not MarkdownPreview { Child: MarkdownViewer }) await Frame(ct);
        var viewer = (MarkdownViewer)((MarkdownPreview)surface.Child).Child!;
        await Frame(ct);
        var markdownBlocks = viewer.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var heading = markdownBlocks.First(block => block.Classes.Contains("markdown-h1"));
        var paragraph = markdownBlocks.First(block => block.Classes.Contains("markdown-paragraph"));
        var code = markdownBlocks.First(block => block.Text?.TrimEnd() == "example text"
            || block.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text?.TrimEnd() == "example text") == true);
        var sizes = (Heading: heading.FontSize, Paragraph: paragraph.FontSize, Code: code.FontSize);
        Wheel(viewer, KeyModifiers.Control, new Vector(0, 1));
        await Frame(ct);
        require(surface.IsVisible && heading.FontSize > sizes.Heading && paragraph.FontSize > sizes.Paragraph
            && code.FontSize > sizes.Code && _editor.FontSize == initial + 1, "reading-font-enlarges-markdown-text");
        Click("ResetDocumentFontMenu");
        await Frame(ct);
        require(surface.IsVisible && (heading.FontSize, paragraph.FontSize, code.FontSize) == sizes
            && _editor.FontSize == initial, "reading-font-reset-restores-markdown-and-source");
        var markdownIncrease = Press(viewer, Key.OemCloseBrackets, modifier);
        await Frame(ct);
        var changed = surface.IsVisible && heading.FontSize > sizes.Heading && paragraph.FontSize > sizes.Paragraph;
        var markdownDecrease = Press(viewer, Key.OemOpenBrackets, modifier);
        await Frame(ct);
        require(markdownIncrease.Handled && changed && markdownDecrease.Handled && surface.IsVisible
            && (heading.FontSize, paragraph.FontSize, code.FontSize) == sizes, "reading-font-shortcuts-adjust-rendered-markdown");

        void Click(string name) => _window.FindControl<MenuItem>(name)!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        static KeyEventArgs Press(Control target, Key key, KeyModifiers modifiers)
        {
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
            RaiseSearchKey(target, args);
            return args;
        }

        PointerWheelEventArgs Wheel(Control target, KeyModifiers modifiers, Vector delta)
        {
            var rootPoint = target.TranslatePoint(new Point(12, 12), _window)!.Value;
            var args = new PointerWheelEventArgs(target, pointer, _window, rootPoint, 0,
                new PointerPointProperties(), modifiers, delta);
            _scriptedRowPointer = args;
            try { target.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
            return args;
        }
    }

    private async Task CheckMarkdownSearchAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var path = Path.Combine(root, "find-preview.md");
        const string heading = "# Match **me**\n\n[Visible link](https://example.invalid/hidden-target)\n\n";
        var body = heading + string.Concat(Enumerable.Repeat("Paragraph for scrolling.\n\n", 80))
            + "## Match **me**\n\nMatching\n";
        await File.WriteAllTextAsync(path, body, ct);
        inputs.Add(path, hash(path));
        await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
        var surface = _window.FindControl<Border>("MarkdownSurface")!;
        while (surface.Child is not MarkdownPreview { Child: MarkdownViewer }) await Frame(ct);
        var viewer = (MarkdownViewer)((MarkdownPreview)surface.Child).Child!;
        await Frame(ct);
        viewer.Focus();
        var input = _window.FindControl<TextBox>("InFileQuery")!;
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var find = Press(viewer, Key.F, modifier);
        await WaitUntilAsync(() => _viewModel.InFileSearch.IsVisible && input.IsFocused);
        input.Text = "Match me";
        await WaitUntilAsync(() => input.IsFocused && viewer.FindMatchCount == 2);
        require(find.Handled && surface.IsVisible && ReferenceEquals(((MarkdownPreview)surface.Child).Child, viewer)
            && _viewModel.InFileSearch.IsVisible && input.IsFocused && viewer.FindMatchCount == 2,
            "markdown-find-highlights-rendered-text");
        Press(input, Key.Enter);
        await Frame(ct);
        var first = viewer.CurrentFindMatchIndex;
        Press(input, Key.Enter);
        await Frame(ct);
        require(first == 0 && viewer.CurrentFindMatchIndex == 1, "markdown-find-next-navigates-matches");
        Press(input, Key.Enter, KeyModifiers.Shift);
        await Frame(ct);
        require(viewer.CurrentFindMatchIndex == 0, "markdown-find-previous-navigates-matches");
        input.Text = "hidden-target";
        await WaitUntilAsync(() => viewer.FindMatchCount == 0);
        require(viewer.FindMatchCount == 0 && surface.IsVisible, "markdown-find-omits-hidden-link-target");
        input.Text = "Match me";
        await WaitUntilAsync(() => viewer.FindMatchCount == 2);
        if (viewer.FindMatchCount != 2) throw new InvalidOperationException("Markdown matches were not restored before closing.");
        Press(input, Key.Escape);
        await WaitUntilAsync(() => !_viewModel.InFileSearch.IsVisible && viewer.FindMatchCount == 0 && viewer.IsFocused);
        require(!_viewModel.InFileSearch.IsVisible && viewer.FindMatchCount == 0 && surface.IsVisible && viewer.IsFocused,
            "markdown-find-escape-preserves-preview");

        Press(viewer, Key.V, modifier | KeyModifiers.Shift);
        _window.FindControl<MenuItem>("InFileSearchMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        input.Text = "hidden-target";
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(!surface.IsVisible && _viewModel.InFileSearch.IsVisible
            && _viewModel.InFileSearch.Matches.Count == 1, "markdown-source-find-retains-original-search");
        Press(input, Key.Escape);

        var sourceSurface = _window.FindControl<Grid>("SourceSurface")!;
        var noFlickerPath = Path.Combine(root, "no-flicker.md");
        await File.WriteAllTextAsync(noFlickerPath, "# No Flicker\n\nRendered immediately before paint.\n", ct);
        inputs.Add(noFlickerPath, hash(noFlickerPath));
        var sourceHiddenOnAttach = false;
        var previewReadyAtRender = false;
        var renderChecked = false;
        void OnDocumentChanged(object? _, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName != nameof(MainWindowViewModel.Document)
                || _viewModel.FilePath != noFlickerPath
                || _viewModel.Document is null)
                return;
            sourceHiddenOnAttach = !sourceSurface.IsVisible;
            Dispatcher.UIThread.Post(() =>
            {
                previewReadyAtRender = surface.IsVisible
                    && surface.Child is MarkdownPreview { Child: MarkdownViewer }
                    && !sourceSurface.IsVisible;
                renderChecked = true;
            }, DispatcherPriority.Render);
        }
        _viewModel.PropertyChanged += OnDocumentChanged;
        try
        {
            await _viewModel.OpenFilesAsync([noFlickerPath], OpenOrigin.Menu);
            await WaitUntilAsync(() => renderChecked);
            await Frame(ct);
            require(sourceHiddenOnAttach && previewReadyAtRender && surface.IsVisible && !sourceSurface.IsVisible,
                "markdown-open-avoids-source-surface-flicker");
        }
        finally
        {
            _viewModel.PropertyChanged -= OnDocumentChanged;
        }

        async Task WaitUntilAsync(Func<bool> ready)
        {
            for (var tick = 0; tick < 100 && !ready(); tick++)
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
                await Frame(ct);
            }
        }

        KeyEventArgs Press(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None)
        {
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
            RaiseSearchKey(target, args);
            return args;
        }
    }

    private async Task CheckMarkdownContentsAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var path = Path.Combine(root, "contents-preview.md");
        var empty = Path.Combine(root, "contents-empty.md");
        await File.WriteAllTextAsync(path, "# はじめに\n\n" + string.Concat(Enumerable.Repeat("本文です。\n\n", 80))
            + "## ファイル内検索\n\n" + string.Concat(Enumerable.Repeat("検索の説明です。\n\n", 40)), ct);
        await File.WriteAllTextAsync(empty, "見出しのないMarkdownです。", ct);
        inputs.Add(path, hash(path));
        inputs.Add(empty, hash(empty));
        _viewModel.SearchPanel.IsVisible = false;
        await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
        var surface = _window.FindControl<Border>("MarkdownSurface")!;
        while (surface.Child is not MarkdownPreview { Child: MarkdownViewer }) await Frame(ct);
        var viewer = (MarkdownViewer)((MarkdownPreview)surface.Child).Child!;
        var pane = _window.FindControl<Border>("MarkdownContentsPane")!;
        var button = _window.FindControl<Button>("MarkdownContentsButton")!;
        var list = _window.FindControl<ListBox>("MarkdownContentsList")!;
        var searchResults = _window.FindControl<Border>("SearchResultsPane")!;
        var sidebar = _window.FindControl<Grid>("RightSidebar")!;
        var heightSplitter = _window.FindControl<GridSplitter>("RightSidebarHeightSplitter")!;
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        while (list.ItemCount < 2) await Frame(ct);
        await Frame(ct);
        var width = surface.Bounds.Width;
        require(pane.IsVisible && button.IsVisible && !list.IsKeyboardFocusWithin
            && Origin(pane).X >= Origin(surface).X + width, "markdown-contents-visible-beside-document-by-default");
        _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);
        require(searchResults.IsVisible && pane.IsVisible && pane.Bounds.Height > 0 && searchResults.Bounds.Height > 0
            && Origin(pane).X == Origin(searchResults).X && Origin(pane).Y + pane.Bounds.Height <= Origin(searchResults).Y
            && surface.Bounds.Width == width, "markdown-contents-shares-right-column-with-results");
        var searchButton = _window.FindControl<Button>("ChromeSearch")!;
        var trailButton = _window.FindControl<Button>("TrailButton")!;
        var accent = Avalonia.Media.Color.Parse("#91AAFF");
        var activeFg = Avalonia.Media.Color.Parse("#101216");
        var quietFg = Avalonia.Media.Color.Parse("#AAB4C2");
        bool HasColors(Button target, bool expectedActive, Avalonia.Media.Color expectedFg) =>
            target.Classes.Contains("primary") == expectedActive
            && (!expectedActive
                || (target.Background is Avalonia.Media.ISolidColorBrush { Color: var fill } && fill == accent))
            && target.Foreground is Avalonia.Media.ISolidColorBrush { Color: var fg } && fg == expectedFg;
        string Describe(Button target) =>
            $"{target.Name}[classes=({string.Join(",", target.Classes)}),bg={target.Background},fg={target.Foreground}]";
        var initialToggleValid = HasColors(button, true, activeFg)
            && HasColors(searchButton, true, activeFg)
            && HasColors(trailButton, false, quietFg);
        trailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        var trailActiveValid = _viewModel.IsTrailVisible && HasColors(trailButton, true, activeFg);
        trailButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        var trailRestoredValid = !_viewModel.IsTrailVisible && HasColors(trailButton, false, quietFg);
        if (!initialToggleValid || !trailActiveValid || !trailRestoredValid)
            throw new InvalidOperationException(
                $"header-toggle-buttons-show-readable-active-state: init={initialToggleValid}, active={trailActiveValid}, restored={trailRestoredValid}; {Describe(button)}; {Describe(searchButton)}; {Describe(trailButton)}");
        require(true, "header-toggle-buttons-show-readable-active-state");
        var originalContentsHeight = pane.Bounds.Height;
        var originalSearchHeight = searchResults.Bounds.Height;
        DragSplitter(heightSplitter, new Vector(0, 44));
        await Frame(ct);
        var adjustedContentsHeight = pane.Bounds.Height;
        require(heightSplitter.IsVisible && adjustedContentsHeight > originalContentsHeight + 30
            && searchResults.Bounds.Height < originalSearchHeight - 30 && surface.Bounds.Width == width,
            "right-sidebar-height-splitter-redistributes-space");
        Press(viewer, Key.J, modifier);
        await Frame(ct);
        require(pane.IsVisible && !searchResults.IsVisible && !heightSplitter.IsVisible && viewer.IsFocused
            && pane.Bounds.Height == sidebar.Bounds.Height && surface.Bounds.Width == width,
            "markdown-contents-kept-when-search-results-closed");
        _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);
        require(Math.Abs(pane.Bounds.Height - adjustedContentsHeight) < 1, "right-sidebar-height-restored-after-reopening");
        DragSplitter(heightSplitter, new Vector(0, -1000));
        await Frame(ct);
        var minimumContentsHeight = pane.Bounds.Height;
        DragSplitter(heightSplitter, new Vector(0, 1000));
        await Frame(ct);
        require(Math.Abs(minimumContentsHeight - 80) < 1 && Math.Abs(searchResults.Bounds.Height - 160) < 1,
            "right-sidebar-height-splitter-keeps-both-panes-usable");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        require(!pane.IsVisible && !heightSplitter.IsVisible && viewer.IsFocused && searchResults.IsVisible
            && searchResults.Bounds.Height == sidebar.Bounds.Height && surface.Bounds.Width == width,
            "markdown-contents-button-keeps-search-results");
        _viewModel.SearchPanel.IsVisible = false;
        await Frame(ct);
        require(surface.Bounds.Width > width, "markdown-contents-closing-right-column-restores-document-width");
        Press(viewer, Key.T, modifier);
        await Frame(ct);
        require(pane.IsVisible && list.IsKeyboardFocusWithin, "markdown-contents-shortcut-opens-and-focuses");
        var first = list.SelectedIndex;
        Press(list, Key.Down);
        await Frame(ct);
        require(first == 0 && list.SelectedIndex == 1, "markdown-contents-arrow-selects-heading");
        Press(list, Key.Enter);
        var scroll = viewer.GetVisualDescendants().OfType<ScrollViewer>().First();
        while (scroll.Offset.Y < 100) await Frame(ct);
        require(pane.IsVisible && surface.IsVisible && surface.Bounds.Width == width
            && list.IsKeyboardFocusWithin && list.SelectedIndex == 1, "markdown-contents-enter-jumps-and-keeps-sidebar");
        var firstHeading = (ListBoxItem)list.ContainerFromIndex(0)!;
        var point = firstHeading.TranslatePoint(new Rect(firstHeading.Bounds.Size).Center, _window)!.Value;
        using var pointer = new Pointer(100011, PointerType.Mouse, true);
        RaisePointer(new PointerPressedEventArgs(firstHeading, pointer, _window, point, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
        var click = new PointerReleasedEventArgs(firstHeading, pointer, _window, point, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left);
        RaisePointer(click);
        for (var tick = 0; tick < 100 && scroll.Offset.Y > 48; tick++) await Task.Delay(16, ct);
        if (scroll.Offset.Y > 48 || list.SelectedIndex != 0)
            throw new InvalidOperationException($"markdown-contents-click: handled={click.Handled}, offset={scroll.Offset.Y}, selected={list.SelectedIndex}");
        require(scroll.Offset.Y <= 48 && pane.IsVisible && surface.IsVisible
            && surface.Bounds.Width == width && list.SelectedIndex == 0,
            "markdown-contents-click-jumps-and-keeps-sidebar");
        Press(list, Key.Escape);
        require(!pane.IsVisible && viewer.IsFocused, "markdown-contents-escape-hides");
        Press(viewer, Key.T, modifier);
        await Frame(ct);
        Press(list, Key.T, modifier);
        require(!pane.IsVisible, "markdown-contents-shortcut-also-hides");
        var hadTree = _viewModel.IsTreeVisible;
        if (hadTree)
        {
            _viewModel.IsTreeVisible = false;
            await Frame(ct);
        }
        var presenter = viewer.GetVisualDescendants().OfType<ContentPresenter>()
            .First(c => c.GetType() == typeof(ContentPresenter) && c.Name == "PART_ContentPresenter");
        var expectedPadding = MarkdownPreview.ComputeContentPadding(surface.Bounds.Width);
        var rendered = viewer.Content as Control;
        var wideColumnValid = presenter.Padding == expectedPadding
            && Math.Abs(viewer.Bounds.Width - surface.Bounds.Width) < 1
            && presenter.Padding.Left == presenter.Padding.Right
            && presenter.Padding.Left > MarkdownPreview.MinHorizontalPadding
            && rendered is not null && rendered.Bounds.Width <= MarkdownPreview.MaxReadableWidth + 1;
        if (!wideColumnValid)
            throw new InvalidOperationException(
                $"markdown-wide-view-centers-readable-column: surfaceW={surface.Bounds.Width}, viewerW={viewer.Bounds.Width}, pad={presenter.Padding}, expected={expectedPadding}, renderedW={rendered?.Bounds.Width}");
        require(wideColumnValid, "markdown-wide-view-centers-readable-column");
        if (hadTree)
        {
            _viewModel.IsTreeVisible = true;
            await Frame(ct);
        }
        await _viewModel.OpenFilesAsync([empty], OpenOrigin.Menu);
        for (var tick = 0; tick < 100 && (!surface.IsVisible || surface.Child is not MarkdownPreview { Child: MarkdownViewer }); tick++)
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
            await Frame(ct);
        }
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
        await Frame(ct);
        require(surface.IsVisible && !button.IsVisible && !pane.IsVisible && list.ItemCount == 0,
            "markdown-contents-hidden-without-headings");

        void Press(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            RaiseSearchKey(target, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

        Point Origin(Control control) => control.TranslatePoint(new Point(), _window)!.Value;

        void RaisePointer(PointerEventArgs args)
        {
            _scriptedRowPointer = args;
            try { firstHeading.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
        }
    }

    private async Task CheckMarkdownLightboxAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var imagePath = Path.Combine(root, "lightbox-sample.png");
        var docPath = Path.Combine(root, "lightbox-preview.md");
        // Valid 1x1 PNG (1x1 transparent/blue pixel) so Bitmap.DecodeToWidth loads immediately.
        var pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(imagePath, pngBytes, ct);
        await File.WriteAllTextAsync(docPath,
            """
            # Lightbox

            ```mermaid
            sequenceDiagram
              Alice->>Bob: Hello Lightbox
            ```

            ![Sample](lightbox-sample.png)
            """, ct);
        inputs.Add(imagePath, hash(imagePath));
        inputs.Add(docPath, hash(docPath));

        await _viewModel.OpenFilesAsync([docPath], OpenOrigin.Menu);
        var surface = _window.FindControl<Border>("MarkdownSurface")!;
        for (var tick = 0; tick < 100 && (!string.Equals(_viewModel.FilePath, docPath, StringComparison.OrdinalIgnoreCase)
            || !surface.IsVisible || surface.Child is not MarkdownPreview { Child: MarkdownViewer }); tick++)
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
            await Frame(ct);
        }
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
        await Frame(ct);
        var viewer = (MarkdownViewer)((MarkdownPreview)surface.Child!).Child!;

        Image? FindLoadedImage(Func<Image, bool> predicate) => viewer.GetVisualDescendants().OfType<Image>()
            .FirstOrDefault(img => img.Source is { Size: { Width: > 0, Height: > 0 } }
                && img.Bounds is { Width: > 0, Height: > 0 }
                && predicate(img));

        Image? mermaidImage = null;
        Image? localImage = null;
        var waitWatch = Stopwatch.StartNew();
        for (var tick = 0; waitWatch.Elapsed < TimeSpan.FromSeconds(8) && (mermaidImage is null || localImage is null); tick++)
        {
            if (localImage is null && tick >= 5 && tick % 5 == 0)
            {
                viewer.InvalidateArrange();
                viewer.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.InvalidateArrange();
                viewer.UpdateLayout();
            }
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
            await Frame(ct);
            mermaidImage ??= FindLoadedImage(img => img.GetVisualAncestors().OfType<Border>()
                .Any(b => b.Classes.Contains("markdown-mermaid")));
            localImage ??= FindLoadedImage(img => img.Classes.Contains("markdown-image"));
            if (mermaidImage is not null && localImage is not null) break;
            await Task.Delay(25, ct);
        }
        if (mermaidImage is null || localImage is null)
        {
            var imageDiag = string.Join("; ", viewer.GetVisualDescendants().OfType<Image>().Select(img =>
                $"classes=({string.Join(",", img.Classes)}),srcType={img.Source?.GetType().Name ?? "null"},srcSize={img.Source?.Size},bounds={img.Bounds},ancBorders=({string.Join("|", img.GetVisualAncestors().OfType<Border>().Where(b => b.Classes.Count > 0).Select(b => string.Join(",", b.Classes)))})"));
            var fallbackDiag = string.Join("; ", viewer.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Any(c => c.StartsWith("markdown-mermaid", StringComparison.Ordinal) || c == "markdown-image-failed"))
                .Select(b => $"classes=({string.Join(",", b.Classes)}),child={b.Child?.GetType().Name ?? "null"}"));
            throw new InvalidOperationException(
                $"markdown-lightbox-setup: mermaid={mermaidImage is not null}, local={localImage is not null}, file={_viewModel.FilePath}, mdLen={viewer.Markdown?.Length}, visible={surface.IsVisible}, viewerBounds={viewer.Bounds}, images=[{imageDiag}], fallbacks=[{fallbackDiag}]");
        }

        var overlay = _window.FindControl<Grid>("MarkdownLightboxOverlay")!;
        var stage = _window.FindControl<Canvas>("MarkdownLightboxStage")!;
        var card = _window.FindControl<Border>("MarkdownLightboxCard")!;
        var lightboxImage = _window.FindControl<Image>("MarkdownLightboxImage")!;
        var closeButton = _window.FindControl<Button>("MarkdownLightboxCloseButton")!;
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var fontBefore = _editor.FontSize;

        using var pointer = new Pointer(100021, PointerType.Mouse, true);
        void ClickTarget(Control target)
        {
            var point = target.TranslatePoint(new Rect(target.Bounds.Size).Center, _window)!.Value;
            Raise(target, new PointerPressedEventArgs(target, pointer, _window, point, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            Raise(target, new PointerReleasedEventArgs(target, pointer, _window, point, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
        }

        ClickTarget(mermaidImage);
        await Frame(ct);
        var openedWidth = lightboxImage.Width;
        var wheelPoint = stage.TranslatePoint(new Rect(stage.Bounds.Size).Center, _window)!.Value;
        Raise(overlay, new PointerWheelEventArgs(overlay, pointer, _window, wheelPoint, 0,
            new PointerPointProperties(), modifier, new Vector(0, 1)));
        await Frame(ct);
        var zoomedWidth = lightboxImage.Width;
        var beforePanLeft = Canvas.GetLeft(card);
        RaiseSearchKey(overlay, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.None });
        await Frame(ct);
        var afterPanLeft = Canvas.GetLeft(card);
        var openedOk = overlay.IsVisible && lightboxImage.Source is not null && zoomedWidth > openedWidth
            && Math.Abs(_editor.FontSize - fontBefore) < 0.01 && double.IsFinite(beforePanLeft) && double.IsFinite(afterPanLeft);
        RaiseSearchKey(overlay, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, KeyModifiers = KeyModifiers.None });
        await Frame(ct);
        require(openedOk && !overlay.IsVisible && lightboxImage.Source is null && surface.IsVisible && viewer.IsFocused,
            "markdown-lightbox-opens-zooms-and-closes-on-mermaid");

        ClickTarget(localImage);
        await Frame(ct);
        var localOpened = overlay.IsVisible && lightboxImage.Source is not null;
        closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        require(localOpened && !overlay.IsVisible && lightboxImage.Source is null && surface.IsVisible && viewer.IsFocused,
            "markdown-lightbox-opens-local-image-and-closes-via-button");

        ClickTarget(localImage);
        await Frame(ct);
        var reopenedForDrop = overlay.IsVisible && lightboxImage.Source is not null;
        using var storageDoc = await _window.StorageProvider.TryGetFileFromPathAsync(new Uri(docPath))
            ?? throw new IOException(docPath);
        using var dropData = new DataTransfer();
        dropData.Add(DataTransferItem.CreateFile(storageDoc));
        dropData.Add(DataTransferItem.CreateText("explorer-metadata"));
        var dropArgs = new DragEventArgs(DragDrop.DropEvent, dropData, overlay, new Point(12, 12), KeyModifiers.None)
        {
            DragEffects = DragDropEffects.Copy
        };
        overlay.RaiseEvent(dropArgs);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        require(reopenedForDrop && dropArgs.Handled && dropArgs.DragEffects == DragDropEffects.Copy
            && !overlay.IsVisible && lightboxImage.Source is null && surface.IsVisible,
            "markdown-lightbox-closes-on-accepted-file-drop");

        var contextPointInViewer = new Point(
            Math.Min(40, Math.Max(8, viewer.Bounds.Width / 2)),
            Math.Min(40, Math.Max(8, viewer.Bounds.Height / 2)));
        var contextWindowPoint = viewer.TranslatePoint(contextPointInViewer, _window)!.Value;
        using (var contextPointer = new Pointer(100024, PointerType.Mouse, true))
        {
            var rightPressed = new PointerPressedEventArgs(viewer, contextPointer, _window, contextWindowPoint, 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None);
            viewer.RaiseEvent(new ContextRequestedEventArgs(rightPressed));
        }
        await Frame(ct);
        await Frame(ct);
        var markdownFlyout = viewer.ContextFlyout as MenuFlyout;
        var openedOnContext = markdownFlyout is { IsOpen: true };
        var flyoutItems = markdownFlyout?.Items.Cast<object>().ToArray() ?? [];
        var revealItem = flyoutItems.OfType<MenuItem>()
            .FirstOrDefault(item => item.Name == MainWindow.MarkdownContextRevealItemName);
        var openInTextEditorItem = flyoutItems.OfType<MenuItem>()
            .FirstOrDefault(item => item.Name == MainWindow.MarkdownContextOpenInTextEditorItemName);
        var hasCopyItem = flyoutItems.OfType<MenuItem>()
            .Any(item => item.Classes.Contains("markdown-context-copy"));
        var revealIndex = revealItem is null ? -1 : Array.IndexOf(flyoutItems, revealItem);
        var openInTextEditorIndex = openInTextEditorItem is null ? -1 : Array.IndexOf(flyoutItems, openInTextEditorItem);
        var expectedLabel = OperatingSystem.IsMacOS() ? UiStrings.RevealInFinder : UiStrings.RevealInExplorer;
        var flyoutPresenter = revealItem?.FindAncestorOfType<MenuFlyoutPresenter>();
        var flyoutPopupRoot = flyoutPresenter is not null ? TopLevel.GetTopLevel(flyoutPresenter) as PopupRoot : null;
        var firstOpenFitsPopup = flyoutPopupRoot is not null && flyoutPresenter is not null
            && EditorContextMenuLogic.DoesPopupFitContent(flyoutPopupRoot.ClientSize, flyoutPresenter.DesiredSize);
        var revealedPaths = new List<string>();
        var openedInEditorPaths = new List<string>();
        var previousReveal = _viewModel.RevealFileInOsAsync;
        var previousOpenInEditor = _viewModel.OpenFileInDefaultTextEditorAsync;
        _viewModel.RevealFileInOsAsync = (revealPath, _) =>
        {
            revealedPaths.Add(revealPath);
            return Task.FromResult(FileManagerRevealResult.Success);
        };
        _viewModel.OpenFileInDefaultTextEditorAsync = (openPath, _) =>
        {
            openedInEditorPaths.Add(openPath);
            return Task.FromResult(DefaultTextEditorOpenResult.Success);
        };
        try
        {
            if (revealItem is not null)
            {
                revealItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await _viewModel.PendingWork.WaitAsync(ct);
            }
            if (openInTextEditorItem is not null)
            {
                openInTextEditorItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await _viewModel.PendingWork.WaitAsync(ct);
            }
        }
        finally
        {
            _viewModel.RevealFileInOsAsync = previousReveal;
            _viewModel.OpenFileInDefaultTextEditorAsync = previousOpenInEditor;
            markdownFlyout?.Hide();
        }
        await Frame(ct);
        require(openedOnContext && markdownFlyout is { IsOpen: false } && hasCopyItem && revealItem is not null
            && revealIndex > 0 && flyoutItems[revealIndex - 1] is Separator
            && string.Equals(revealItem.Header?.ToString(), expectedLabel, StringComparison.Ordinal)
            && revealItem.IsEnabled && revealedPaths.SequenceEqual(new[] { docPath }),
            "markdown-context-menu-reveals-active-file");
        require(openedOnContext && openInTextEditorItem is not null
            && openInTextEditorIndex == revealIndex + 1
            && string.Equals(openInTextEditorItem.Header?.ToString(), UiStrings.OpenInDefaultTextEditor, StringComparison.Ordinal)
            && openInTextEditorItem.IsEnabled && openedInEditorPaths.SequenceEqual(new[] { docPath }),
            "markdown-context-menu-opens-in-default-text-editor");
        require(openedOnContext && firstOpenFitsPopup, "markdown-context-menu-first-open-fits-popup");

        void Raise(Control target, PointerEventArgs args)
        {
            _scriptedRowPointer = args;
            try { target.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
        }
    }

    private async Task CheckSymbolsPanelAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var csPath = Path.Combine(root, "symbols.cs");
        var cppPath = Path.Combine(root, "symbols.cpp");
        var headerPath = Path.Combine(root, "symbols.h");
        var plainPath = Path.Combine(root, "plain.txt");
        await File.WriteAllTextAsync(csPath, """
            namespace Demo;
            public class Outer
            {
                private int _field;
                public string Prop { get; set; }
                public Outer() { }
                public void Run() { }
                public struct Inner
                {
                    public void NestedMethod() { }
                }
            }
            """, ct);
        await File.WriteAllTextAsync(cppPath, """
            class Widget
            {
            public:
                int count;
                Widget() {}
                void Paint();
            };
            void Widget::Paint() {}
            void Helper() {}
            """, ct);
        await File.WriteAllTextAsync(headerPath, "void HeaderProto();\n", ct);
        await File.WriteAllTextAsync(plainPath, "plain text", ct);
        inputs.Add(csPath, hash(csPath));
        inputs.Add(cppPath, hash(cppPath));
        inputs.Add(headerPath, hash(headerPath));
        inputs.Add(plainPath, hash(plainPath));

        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var pane = _window.FindControl<Border>("SymbolsPane")!;
        var filter = _window.FindControl<TextBox>("SymbolsFilter")!;
        var list = _window.FindControl<ListBox>("SymbolsList")!;
        var searchResults = _window.FindControl<Border>("SearchResultsPane")!;
        var heightSplitter = _window.FindControl<GridSplitter>("RightSidebarHeightSplitter")!;
        var columns = _window.FindControl<Grid>("DocumentLayout")!.ColumnDefinitions;

        _viewModel.SearchPanel.IsVisible = false;
        _viewModel.SymbolsPanel.IsRequested = true;
        await _viewModel.OpenFilesAsync([csPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        var rows = _viewModel.SymbolsPanel.Rows;
        var csOuterBadgeHidden = list.ContainerFromIndex(0)?.GetVisualDescendants().OfType<Border>()
            .SingleOrDefault(b => b.Name == "SymbolLineCountBadge")?.IsVisible == false;
        var csRunBadgeVisible = list.ContainerFromIndex(2)?.GetVisualDescendants().OfType<Border>()
            .SingleOrDefault(b => b.Name == "SymbolLineCountBadge")?.IsVisible == true;
        require(pane.IsEffectivelyVisible
            && rows.Select(r => (r.DisplayName, r.Symbol.Depth)).SequenceEqual(new[]
            {
                ("Outer", 0), ("Outer", 1), ("Run", 1), ("Inner", 1), ("NestedMethod", 2)
            })
            && !rows.Any(r => r.DisplayName is "_field" or "Prop"),
            "symbols-default-visible-with-hierarchy");
        var csLineCounts = rows.Select(r => (r.DisplayName, r.HasLineCount, r.LineCountLabel)).ToArray();

        _viewModel.SymbolsPanel.Filter = "inner.nested";
        await Frame(ct);
        require(rows.Count == 1 && rows[0].DisplayName == "Outer.Inner.NestedMethod" && rows[0].Indent == default,
            "symbols-filter-narrows-rows");

        filter.Focus();
        RaiseSearchKey(filter, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await Frame(ct);
        require(pane.IsEffectivelyVisible && string.IsNullOrEmpty(_viewModel.SymbolsPanel.Filter) && rows.Count == 5,
            "symbols-escape-clears-filter");

        RaiseSearchKey(filter, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await Frame(ct);
        require(!pane.IsEffectivelyVisible && _editor.TextArea.IsFocused,
            "symbols-escape-hides-and-focuses-editor");

        RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.L, KeyModifiers = modifier });
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        require(pane.IsEffectivelyVisible && filter.IsFocused,
            "symbols-shortcut-opens-and-focuses-filter");

        var runItem = (ListBoxItem)list.ContainerFromIndex(2)!;
        var point = runItem.TranslatePoint(new Rect(runItem.Bounds.Size).Center, _window)!.Value;
        using var pointer = new Pointer(100021, PointerType.Mouse, true);
        RaisePointer(new PointerPressedEventArgs(runItem, pointer, _window, point, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        RaisePointer(new PointerReleasedEventArgs(runItem, pointer, _window, point, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        await Frame(ct);
        require(pane.IsEffectivelyVisible && _editor.SelectedText == "Run" && _editor.TextArea.IsFocused,
            "symbols-click-jumps-and-keeps-panel");

        filter.Focus();
        list.SelectedIndex = 3;
        RaiseSearchKey(filter, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
        RaiseSearchKey(filter, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Frame(ct);
        require(_editor.SelectedText == "NestedMethod" && _editor.TextArea.IsFocused,
            "symbols-enter-jumps-to-selected");

        await _viewModel.OpenFilesAsync([cppPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        var cppRows = _viewModel.SymbolsPanel.Rows.Select(r => (r.DisplayName, r.Symbol.Kind, r.HasLineCount, r.LineCountLabel)).ToArray();
        await _viewModel.OpenFilesAsync([headerPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        var headerRows = _viewModel.SymbolsPanel.Rows.Select(r => (r.DisplayName, r.HasLineCount)).ToArray();
        require(cppRows.Any(x => x is ("Widget", CodeView.Navigation.DocumentSymbolKind.Class, false, ""))
            && cppRows.Any(x => x is ("Widget", CodeView.Navigation.DocumentSymbolKind.Constructor, true, "1行"))
            && cppRows.Any(x => x is ("Widget::Paint", CodeView.Navigation.DocumentSymbolKind.Function, true, "1行"))
            && cppRows.Any(x => x is ("Helper", CodeView.Navigation.DocumentSymbolKind.Function, true, "1行"))
            && headerRows.SequenceEqual(new[] { ("HeaderProto", false) }),
            "symbols-supports-cpp-and-headers");
        require(csOuterBadgeHidden && csRunBadgeVisible
            && csLineCounts.SequenceEqual(new[]
            {
                ("Outer", false, ""), ("Outer", true, "1行"), ("Run", true, "1行"), ("Inner", false, ""), ("NestedMethod", true, "1行")
            }),
            "symbols-line-count-badge-for-bodies-only");

        await _viewModel.OpenFilesAsync([plainPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        var hiddenOnPlain = !pane.IsEffectivelyVisible && columns[2].ActualWidth == 0;
        await _viewModel.OpenFilesAsync([csPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        require(hiddenOnPlain && pane.IsEffectivelyVisible,
            "symbols-hides-for-unsupported-and-restores");

        _viewModel.SearchPanel.IsVisible = true;
        await Frame(ct);
        require(pane.IsEffectivelyVisible && searchResults.IsEffectivelyVisible && heightSplitter.IsEffectivelyVisible
            && pane.Bounds.Height >= 80 && searchResults.Bounds.Height >= 160,
            "symbols-shares-right-column-with-search");
        _viewModel.SearchPanel.IsVisible = false;
        await Frame(ct);

        RaiseSearchKey(_editor.TextArea, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.L, KeyModifiers = modifier });
        await Frame(ct);
        var collapsedWidth = columns[2].ActualWidth;
        await _viewModel.OpenFilesAsync([cppPath], OpenOrigin.Menu);
        await ((MainWindow)_window).SymbolsWork.WaitAsync(ct);
        await Frame(ct);
        require(!pane.IsEffectivelyVisible && collapsedWidth == 0 && columns[2].ActualWidth == 0,
            "symbols-shortcut-hides-and-keeps-session-state");
        _viewModel.SymbolsPanel.IsRequested = true;
        await Frame(ct);

        void RaisePointer(PointerEventArgs args)
        {
            _scriptedRowPointer = args;
            try { runItem.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
        }
    }

    private async Task CheckOriginalCopyAsync(string root, Dictionary<string, string> inputs,
        Func<string, string> hash, Action<bool, string> require, CancellationToken ct)
    {
        var path = Path.Combine(root, "copy.txt");
        const string selection = "日本語\r\n😀\rfinal\n";
        var content = "prefix " + selection + "suffix\n";
        await File.WriteAllTextAsync(path, content, ct);
        inputs.Add(path, hash(path));
        await _viewModel.OpenFilesAsync([path], OpenOrigin.Menu);
        await Frame(ct);
        var clipboard = _window.Clipboard ?? throw new InvalidOperationException("Native clipboard unavailable.");
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        try
        {
            _editor.TextArea.Focus();
            var prefix = EditorPointAt(1) + new Vector(1, 0);
            RaiseIdentifierGesture(prefix, prefix);
            await _viewModel.InFileSearch.PendingWork.WaitAsync(ct);
            _editor.Select(7, selection.Length);
            var copy = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.C, KeyModifiers = modifier };
            RaiseSearchKey(_editor.TextArea, copy);
            string? actual = null;
            for (var retry = 0; retry < 100; retry++)
            {
                actual = await clipboard.TryGetValueAsync(DataFormat.Text);
                if (actual == selection) break;
                await Task.Delay(20, ct);
            }
            require(copy.Handled && actual == selection && _editor.Document.Text == content
                && _viewModel.InFileSearch.IdentifierMatches.Count == 1,
                "original-copy-keeps-mixed-newlines-and-unicode");
            _editor.Select(content.Length, 0);
            _editor.CaretOffset = content.Length;
            RaiseSearchKey(_editor.TextArea, new KeyEventArgs
                { RoutedEvent = InputElement.KeyDownEvent, Key = Key.C, KeyModifiers = modifier });
            await Frame(ct);
            require(await clipboard.TryGetValueAsync(DataFormat.Text) == selection,
                "original-copy-empty-final-line-keeps-clipboard");
        }
        finally { await clipboard.ClearAsync(); }
    }

    private async Task<TappedEventArgs> DoubleTapAsync(Control source, CancellationToken ct)
    {
        using var pointer = new Pointer(1, PointerType.Mouse, true);
        var args = new TappedEventArgs(InputElement.DoubleTappedEvent,
            new PointerEventArgs(null, source, pointer, _window, default, 0, default!, KeyModifiers.None));
        source.RaiseEvent(args);
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        return args;
    }

    private static void DragSplitter(GridSplitter splitter, Vector delta)
    {
        splitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragStartedEvent });
        splitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragDeltaEvent, Vector = delta });
        splitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = delta });
    }

    private async Task CheckSettingsDialogAsync(Action<bool, string> require, CancellationToken ct)
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var locations = SelectSettingsLocations(SettingsLocations.ForApplication(AppContext.BaseDirectory));
        var menu = _window.FindControl<MenuItem>("SettingsMenu")!;
        var marker = "codeview-settings-check";
        async Task<Window> OpenAsync()
        {
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            while (true)
            {
                var dialog = desktop.Windows.FirstOrDefault(w => w.Title == "除外フォルダの設定");
                if (dialog is not null && dialog.IsVisible) return dialog;
                await Frame(ct);
            }
        }
        var first = await OpenAsync();
        var firstPanel = (StackPanel)first.Content!;
        ((TextBox)firstPanel.Children[1]).Text = marker;
        var buttons = (StackPanel)firstPanel.Children[2];
        buttons.Children.OfType<Button>().Single(b => b.Name == "CancelExcludedFolders")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        require(!first.IsVisible && !File.Exists(locations.UserFile), "settings-dialog-cancel-does-not-write");

        var second = await OpenAsync();
        var secondPanel = (StackPanel)second.Content!;
        ((TextBox)secondPanel.Children[1]).Text = marker;
        ((StackPanel)secondPanel.Children[2]).Children.OfType<Button>().Single(b => b.Name == "SaveExcludedFolders")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (second.IsVisible) await Frame(ct);
        var saved = await new SettingsStore(locations).LoadAsync(ct);
        require(saved.Warning is null && saved.Snapshot.ExcludedDirectoryNames.SequenceEqual(new[] { marker }) &&
            _viewModel.Status.Contains("再起動後"), "settings-dialog-saves-only-after-confirmation");
    }

    private Task Frame(CancellationToken ct)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _window.RequestAnimationFrame(_ => ready.TrySetResult());
        return ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    private async Task CheckEditorContextMenuAsync(Action<bool, string> require, CancellationToken ct)
    {
        var menu = _editor.ContextMenu;
        var markdown = _window.FindControl<Border>("MarkdownSurface")!;
        require(menu is not null && markdown.ContextMenu is null, "editor-context-menu-attached-strictly-to-editor");

        var items = menu!.Items.OfType<MenuItem>().ToArray();
        require(items.Select(item => item.Name).SequenceEqual(new[]
        {
            "EditorContextDefinitions",
            "EditorContextReferences",
            "EditorContextCallHierarchy",
            "EditorContextWebSearch",
            "EditorContextCopy",
            "EditorContextShowHeadDiff",
            "EditorContextRevealInFileManager",
            "EditorContextOpenInDefaultTextEditor",
        }), "editor-context-menu-readonly-items");

        var definitions = items[0];
        var references = items[1];
        var callHierarchy = items[2];
        var webSearch = items[3];
        var copy = items[4];
        var reveal = items[6];
        var openInTextEditor = items[7];
        var revealMenu = _window.FindControl<MenuItem>("RevealInFileManagerMenu")!;
        var openInTextEditorMenu = _window.FindControl<MenuItem>("OpenInDefaultTextEditorMenu")!;
        var expectedRevealLabel = OperatingSystem.IsMacOS() ? UiStrings.RevealInFinder : UiStrings.RevealInExplorer;
        require(revealMenu.IsEnabled
            && string.Equals(revealMenu.Header as string, expectedRevealLabel, StringComparison.Ordinal)
            && string.Equals(reveal.Header as string, expectedRevealLabel, StringComparison.Ordinal)
            && openInTextEditorMenu.IsEnabled
            && string.Equals(openInTextEditorMenu.Header as string, UiStrings.OpenInDefaultTextEditor, StringComparison.Ordinal)
            && string.Equals(openInTextEditor.Header as string, UiStrings.OpenInDefaultTextEditor, StringComparison.Ordinal),
            "editor-context-menu-reveal-label-matches-os");

        var view = _editor.TextArea.TextView;
        view.EnsureVisualLines();

        // 0a. Margin/outside-TextView right-click stays suppressed even with an active tab.
        _editor.TextArea.ClearSelection();
        var targetOffset = _editor.Document.Text.IndexOf("Target", StringComparison.Ordinal);
        _editor.CaretOffset = targetOffset + 2;
        var pointInView = EditorPointAt(targetOffset + 2);
        var marginPointInEditor = new Point(2, Math.Max(0, pointInView.Y));
        var marginWindowPoint = _editor.TranslatePoint(marginPointInEditor, _window)!.Value;
        using (var pointer = new Pointer(100008, PointerType.Mouse, true))
        {
            var pressedMargin = new PointerPressedEventArgs(_editor, pointer, _window, marginWindowPoint, 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None);
            var marginArgs = new ContextRequestedEventArgs(pressedMargin);
            _editor.RaiseEvent(marginArgs);
            await Frame(ct);
            require(marginArgs.Handled && !menu.IsOpen, "editor-context-menu-gutter-suppressed");
        }

        // 0b. Trailing blank-space right-click inside TextView disables symbol/selection items while keeping reveal enabled.
        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = targetOffset + 2;
        var blankPointInView = new Point(view.Bounds.Width - 5, pointInView.Y);
        var blankWindowPoint = view.TranslatePoint(blankPointInView, _window)!.Value;
        using (var pointer = new Pointer(100009, PointerType.Mouse, true))
        {
            var pressedBlank = new PointerPressedEventArgs(view, pointer, _window, blankWindowPoint, 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None);
            _editor.RaiseEvent(new ContextRequestedEventArgs(pressedBlank));
            await Frame(ct);
            require(menu.IsOpen && !definitions.IsEnabled && !references.IsEnabled && !callHierarchy.IsEnabled
                && !webSearch.IsEnabled && !copy.IsEnabled && reveal.IsEnabled && openInTextEditor.IsEnabled, "editor-context-menu-blank-space-reveals-only");
            menu.Close();
            await Frame(ct);
        }

        // 1. Non-identifier punctuation disables navigation/selection items while keeping reveal and open-in-editor enabled.
        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = _editor.Document.Text.IndexOf('{');
        _editor.RaiseEvent(new ContextRequestedEventArgs());
        await Frame(ct);
        require(menu.IsOpen && !definitions.IsEnabled && !references.IsEnabled && !callHierarchy.IsEnabled
            && !webSearch.IsEnabled && !copy.IsEnabled && reveal.IsEnabled && openInTextEditor.IsEnabled, "editor-context-menu-punctuation-reveals-only");
        menu.Close();
        await Frame(ct);

        // 2. Unselected right-click moves caret onto symbol and enables navigation + reveal items.
        _editor.CaretOffset = 0;
        var windowPoint = view.TranslatePoint(pointInView, _window)!.Value;
        using (var pointer = new Pointer(100010, PointerType.Mouse, true))
        {
            var pressed = new PointerPressedEventArgs(view, pointer, _window, windowPoint, 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None);
            _editor.RaiseEvent(new ContextRequestedEventArgs(pressed));
        }
        await Frame(ct);
        require(menu.IsOpen && _editor.CaretOffset >= targetOffset && _editor.CaretOffset <= targetOffset + "Target".Length
            && definitions.IsEnabled && references.IsEnabled && callHierarchy.IsEnabled && !webSearch.IsEnabled && !copy.IsEnabled && reveal.IsEnabled && openInTextEditor.IsEnabled,
            "editor-context-menu-right-click-moves-caret-and-enables-navigation");
        menu.Close();
        await Frame(ct);

        // 3. Selecting the identifier and right-clicking inside preserves selection and enables all five items.
        _editor.Select(targetOffset, "Target".Length);
        using (var pointer = new Pointer(100011, PointerType.Mouse, true))
        {
            var pressed = new PointerPressedEventArgs(view, pointer, _window, windowPoint, 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None);
            _editor.RaiseEvent(new ContextRequestedEventArgs(pressed));
        }
        await Frame(ct);
        require(menu.IsOpen && _editor.SelectedText == "Target"
            && definitions.IsEnabled && references.IsEnabled && callHierarchy.IsEnabled && webSearch.IsEnabled && copy.IsEnabled && reveal.IsEnabled && openInTextEditor.IsEnabled,
            "editor-context-menu-preserves-selection-and-enables-all");

        // 4. Invoke reference search from context menu without modifying the read-only document.
        var beforeText = _editor.Document.Text;
        references.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        menu.Close();
        await Frame(ct);
        require(_viewModel.SearchPanel.Query == "Target" && _editor.IsReadOnly && _editor.Document.Text == beforeText,
            "editor-context-menu-references-preserves-readonly");

        // 5. Multiline selection keeps Copy + Reveal enabled while disabling Web Search and navigation.
        _editor.Select(0, _editor.Document.TextLength);
        _editor.RaiseEvent(new ContextRequestedEventArgs());
        await Frame(ct);
        require(menu.IsOpen && !definitions.IsEnabled && !references.IsEnabled && !callHierarchy.IsEnabled && !webSearch.IsEnabled && copy.IsEnabled && reveal.IsEnabled && openInTextEditor.IsEnabled,
            "editor-context-menu-multiline-enables-copy-only");
        menu.Close();
        await Frame(ct);

        // 6. Both context menu and File menu pass active tab FullPath without launching Finder/Explorer/text editor in CI.
        var revealed = new List<string>();
        var openedInEditor = new List<string>();
        var previousReveal = _viewModel.RevealFileInOsAsync;
        var previousOpenInEditor = _viewModel.OpenFileInDefaultTextEditorAsync;
        _viewModel.RevealFileInOsAsync = (path, _) =>
        {
            revealed.Add(path);
            return Task.FromResult(FileManagerRevealResult.Success);
        };
        _viewModel.OpenFileInDefaultTextEditorAsync = (path, _) =>
        {
            openedInEditor.Add(path);
            return Task.FromResult(DefaultTextEditorOpenResult.Success);
        };
        try
        {
            reveal.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            revealMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            require(revealed.SequenceEqual(new[] { _viewModel.FilePath, _viewModel.FilePath }),
                "editor-context-menu-and-file-menu-reveal-active-file");

            openInTextEditor.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            openInTextEditorMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await _viewModel.PendingWork.WaitAsync(ct);
            require(openedInEditor.SequenceEqual(new[] { _viewModel.FilePath, _viewModel.FilePath }),
                "editor-context-menu-and-file-menu-open-in-default-text-editor");
        }
        finally
        {
            _viewModel.RevealFileInOsAsync = previousReveal;
            _viewModel.OpenFileInDefaultTextEditorAsync = previousOpenInEditor;
        }

        // Restore clean editor and panel state before subsequent reference checks.
        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = 0;
        _viewModel.SearchPanel.Clear();
        _viewModel.SearchPanel.IsVisible = false;
        await Frame(ct);
    }

    private async Task CheckGoToLineAsync(string unicodePath, Action<bool, string> require, CancellationToken ct)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var goToLineMenu = _window.FindControl<MenuItem>("GoToLineMenu")!;
        var caretButton = _window.FindControl<Button>("CaretPositionButton")!;
        var caretStatus = _window.FindControl<TextBlock>("CaretPositionStatus")!;
        var statusBar = _window.FindControl<Border>("StatusBar")!;
        var goToLineBar = _window.FindControl<Border>("GoToLineBar")!;
        var goToLineHint = _window.FindControl<TextBlock>("GoToLineHint")!;
        var goToLineInput = _window.FindControl<TextBox>("GoToLineInput")!;
        var goToLineSubmit = _window.FindControl<Button>("GoToLineSubmit")!;
        var goToLineError = _window.FindControl<TextBlock>("GoToLineError")!;

        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = 0;
        _editor.TextArea.Focus();
        await Frame(ct);

        var footerHeight = statusBar.Bounds.Height;
        var editorHeight = _editor.Bounds.Height;

        require(goToLineMenu.IsEnabled
            && goToLineMenu.InputGesture is { Key: Key.G } gesture && gesture.KeyModifiers == modifier
            && caretButton.IsEffectivelyVisible && caretButton.IsEnabled
            && ReferenceEquals(caretButton.Content, caretStatus),
            "go-to-line-menu-gesture-and-status-button");

        caretButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        await Frame(ct);
        require(goToLineBar.IsVisible && goToLineBar.IsEffectivelyVisible
            && goToLineHint.Text == "移動先の行（1〜3）"
            && goToLineInput.Text == "1" && goToLineInput.IsFocused
            && !goToLineError.IsVisible
            && statusBar.Bounds.Height == footerHeight && _editor.Bounds.Height == editorHeight,
            "go-to-line-status-click-opens-overlay");

        goToLineInput.Text = "999";
        goToLineSubmit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        var outOfRangeVisible = goToLineBar.IsVisible && goToLineError.IsVisible
            && goToLineError.Text == "1〜3 行の範囲で入力してください。" && _editor.CaretOffset == 0;
        goToLineInput.Text = "abc";
        RaiseSearchKey(goToLineInput, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Frame(ct);
        require(outOfRangeVisible && goToLineBar.IsVisible && goToLineError.IsVisible
            && goToLineError.Text?.Contains("1 以上の整数") == true && _editor.CaretOffset == 0,
            "go-to-line-invalid-input-shows-error");

        goToLineInput.Text = "2:4";
        RaiseSearchKey(goToLineInput, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Frame(ct);
        var jumpedLine2 = !goToLineBar.IsVisible && _editor.TextArea.IsFocused
            && _editor.TextArea.Caret.Line == 2 && _editor.TextArea.Caret.Column == 4
            && caretStatus.Text == "行 2, 列 4" && _viewModel.CanJumpBack;
        _window.FindControl<MenuItem>("JumpBackMenu")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);
        var backToOrigin = _editor.TextArea.Caret.Line == 1 && _editor.TextArea.Caret.Column == 1;

        var openForClamp = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.G, KeyModifiers = modifier };
        RaiseSearchKey(_editor.TextArea, openForClamp);
        await Frame(ct);
        await Frame(ct);
        goToLineInput.Text = "3:999";
        RaiseSearchKey(goToLineInput, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Frame(ct);
        var clampedLength = _editor.Document.GetLineByNumber(3).Length + 1;
        require(jumpedLine2 && backToOrigin && openForClamp.Handled
            && !goToLineBar.IsVisible && _editor.TextArea.IsFocused
            && _editor.TextArea.Caret.Line == 3 && _editor.TextArea.Caret.Column == clampedLength,
            "go-to-line-jumps-with-column-and-history");

        var shortcutKey = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.G, KeyModifiers = modifier };
        RaiseSearchKey(_editor.TextArea, shortcutKey);
        await Frame(ct);
        await Frame(ct);
        var openedByShortcut = shortcutKey.Handled && goToLineBar.IsVisible && goToLineInput.IsFocused;
        var escapeKey = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
        RaiseSearchKey(goToLineInput, escapeKey);
        await Frame(ct);
        var closedByEscape = escapeKey.Handled && !goToLineBar.IsVisible && _editor.TextArea.IsFocused;

        caretButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Frame(ct);
        var reopenedByStatus = goToLineBar.IsVisible;
        await _viewModel.OpenFilesAsync([unicodePath], OpenOrigin.Menu);
        await Frame(ct);
        var closedOnTabChange = !goToLineBar.IsVisible;
        _viewModel.CloseFile();
        await Frame(ct);
        require(openedByShortcut && closedByEscape && reopenedByStatus && closedOnTabChange,
            "go-to-line-shortcut-and-escape");

        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = 0;
        _editor.TextArea.Focus();
        await Frame(ct);
    }

    private async Task CheckSplitViewAsync(string secondaryPath, Action<bool, string> require, CancellationToken ct)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var splitMenu = _window.FindControl<MenuItem>("SplitEditorMenu")!;
        var switchMenu = _window.FindControl<MenuItem>("SwitchActivePaneMenu")!;
        var splitter = _window.FindControl<GridSplitter>("SplitViewSplitter")!;
        var splitGrid = _window.FindControl<Grid>("SplitWorkspaceGrid")!;
        var leftActiveBar = _window.FindControl<Border>("LeftPaneActiveBar")!;

        var mainWindow = (MainWindow)_window;
        // 1. 1 ペイン起動直後は右ペイン UI・ViewModel ともに未生成
        require(!_viewModel.IsSplit
            && _viewModel.RightPane is null
            && mainWindow.RightPaneControl is null
            && !splitter.IsVisible
            && !leftActiveBar.IsVisible
            && splitMenu.IsEnabled
            && !switchMenu.IsEnabled,
            "split-view-single-pane-no-right-control");

        // 2. Ctrl+\ / Cmd+\ で右へ分割（同一 TextDocument 共有・右ペイン生成・アクティブ切替）
        _editor.TextArea.Focus();
        var splitKey = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.OemPipe,
            PhysicalKey = PhysicalKey.Backslash,
            KeyModifiers = modifier
        };
        RaiseSearchKey(_editor.TextArea, splitKey);
        await Frame(ct);
        await Frame(ct);

        var rightControl = mainWindow.RightPaneControl;
        require(splitKey.Handled
            && _viewModel.IsSplit
            && _viewModel.RightPane is not null
            && rightControl is not null
            && !rightControl.IsDetached
            && _viewModel.ActivePaneId == EditorPaneId.Right
            && splitter.IsVisible
            && leftActiveBar.IsVisible
            && switchMenu.IsEnabled
            && ReferenceEquals(_editor.Document, rightControl.Editor.Document),
            "split-view-shortcut-splits-and-shares-document");

        // 3. 独立カーソル位置・TextArea IME 変換中の F6 抑止・F6 によるアクティブペイン往復切替
        _editor.TextArea.Caret.Location = new AvaloniaEdit.Document.TextLocation(1, 1);
        rightControl!.Editor.TextArea.Caret.Location = new AvaloniaEdit.Document.TextLocation(3, 1);
        await Frame(ct);

        // レビュー指摘 #5: 読み取り専用 TextArea は IME クライアントを持たないこと、および IME 入力可能なコントロールで変換中（preedit）の F6 が抑止されること
        var editorImeRequest = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent
        };
        rightControl.Editor.TextArea.RaiseEvent(editorImeRequest);
        var readOnlyAreaHasNoImeClient = editorImeRequest.Client is null;

        rightControl.ShowInFileSearch();
        await Frame(ct);
        var rightInFileQuery = rightControl.FindControl<TextBox>("PaneInFileQuery")!;
        rightInFileQuery.Focus();
        await Frame(ct);
        var queryImeRequest = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent
        };
        rightInFileQuery.RaiseEvent(queryImeRequest);
        var wrappedByObserver = queryImeRequest.Client is ObservingTextInputMethodClient;
        var f6BlockedDuringIme = false;
        if (queryImeRequest.Client is { } activeImeClient)
        {
            activeImeClient.SetPreeditText("変換中");
            var f6DuringIme = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F6 };
            RaiseSearchKey(rightInFileQuery, f6DuringIme);
            await Frame(ct);
            f6BlockedDuringIme = !f6DuringIme.Handled && _viewModel.ActivePaneId == EditorPaneId.Right;
            activeImeClient.SetPreeditText(null);
            await Frame(ct);
        }
        rightControl.HideInFileSearch();
        await Frame(ct);
        require(readOnlyAreaHasNoImeClient && wrappedByObserver && f6BlockedDuringIme,
            "split-view-f6-suppressed-during-editor-ime");

        var f6ToLeft = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F6 };
        RaiseSearchKey(rightControl.Editor.TextArea, f6ToLeft);
        await Frame(ct);
        var switchedToLeft = f6ToLeft.Handled && _viewModel.ActivePaneId == EditorPaneId.Left
            && _editor.TextArea.Caret.Line == 1 && rightControl.Editor.TextArea.Caret.Line == 3;

        var f6ToRight = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F6 };
        RaiseSearchKey(_editor.TextArea, f6ToRight);
        await Frame(ct);
        require(switchedToLeft && f6ToRight.Handled && _viewModel.ActivePaneId == EditorPaneId.Right,
            "split-view-f6-switches-active-pane-and-independent-caret");

        // レビュー指摘 #3: 右ペインをアクティブにして Ctrl+ホイールした際、右ペイン基準でフォント拡大・両ペイン同期されること
        var initialFontSize = rightControl.Editor.FontSize;
        var rightSourceSurface = rightControl.FindControl<Grid>("PaneSourceSurface")!;
        using var wheelPointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        PointerWheelEventArgs RaiseRightWheel(Vector delta)
        {
            var rootPoint = rightSourceSurface.TranslatePoint(new Point(12, 12), _window) ?? new Point(12, 12);
            var args = new PointerWheelEventArgs(
                rightSourceSurface,
                wheelPointer,
                _window,
                rootPoint,
                0,
                new PointerPointProperties(),
                KeyModifiers.Control,
                delta);
            _scriptedRowPointer = args;
            try { rightSourceSurface.RaiseEvent(args); }
            finally { _scriptedRowPointer = null; }
            return args;
        }
        var zoomInWheel = RaiseRightWheel(new Vector(0, 1));
        await Frame(ct);
        var zoomedRightAndLeft = zoomInWheel.Handled
            && rightControl.Editor.FontSize > initialFontSize
            && Math.Abs(_editor.FontSize - rightControl.Editor.FontSize) < 0.01;
        RaiseRightWheel(new Vector(0, -1));
        await Frame(ct);
        require(zoomedRightAndLeft && Math.Abs(rightControl.Editor.FontSize - initialFontSize) < 0.01,
            "split-view-right-pane-ctrl-wheel-zooms-both-panes");

        // 4. 右ペインで別ファイルを開き、狭幅 680 DIP + 両サイドバーでもオーバーフローせず 2 ペイン維持
        await _viewModel.OpenPathInRightPaneAsync(CodeView.Contracts.SourcePath.Create(secondaryPath, Path.GetDirectoryName(secondaryPath)!));
        await _viewModel.PendingWork.WaitAsync(ct);
        await Frame(ct);

        var savedWidth = _window.Width;
        var savedSearchVisible = _viewModel.SearchPanel.IsVisible;
        try
        {
            _viewModel.SearchPanel.IsVisible = true;
            _window.Width = 680;
            await Frame(ct);
            await Frame(ct);

            var cols = splitGrid.ColumnDefinitions;
            var totalCenter = splitGrid.Bounds.Width;
            require(_viewModel.IsSplit
                && cols[0].ActualWidth > 0 && cols[2].ActualWidth > 0
                && cols[0].ActualWidth + cols[1].ActualWidth + cols[2].ActualWidth <= totalCenter + 2.0,
                "split-view-narrow-680-layout-no-overflow");
        }
        finally
        {
            _viewModel.SearchPanel.IsVisible = savedSearchVisible;
            _window.Width = savedWidth;
            await Frame(ct);
        }

        // 4.5 タブドラッグ移動（#157）: 反対側ペインへの移動・Esc キャンセル・Pending の Grid 外／ウィンドウ外非残留・× ボタン非干渉
        {
            var leftTabList = _window.FindControl<ListBox>("TabList")!;
            var rightTabList = rightControl.FindControl<ListBox>("PaneTabList")!;
            var leftDropOverlay = _window.FindControl<Border>("LeftPaneDropOverlay")!;
            var rightDropOverlay = _window.FindControl<Border>("RightPaneDropOverlay")!;
            var ghostLayer = _window.FindControl<Canvas>("TabDragGhostLayer")!;
            var leftPaneRoot = _window.FindControl<Grid>("LeftPaneRoot")!;
            var rightPaneContainer = _window.FindControl<Border>("RightPaneContainer")!;
            var chromeHeader = _window.FindControl<Grid>("ChromeHeader")!;

            void RaiseTabPointer(Control target, PointerEventArgs args)
            {
                _scriptedRowPointer = args;
                try { target.RaiseEvent(args); }
                finally { _scriptedRowPointer = null; }
            }

            Point RootCenter(Control target) =>
                target.TranslatePoint(new Rect(target.Bounds.Size).Center, _window)!.Value;

            Point WorkspaceToRoot(Point pt) =>
                splitGrid.TranslatePoint(pt, _window)!.Value;

            ListBoxItem FindTabItem(ListBox list, string fullPath)
            {
                var items = (System.Collections.IList)list.ItemsSource!;
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is TabViewModel vm && string.Equals(vm.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                        return (ListBoxItem)list.ContainerFromIndex(i)!;
                }
                throw new InvalidOperationException($"Tab item not found: {fullPath}");
            }

            // (a) 右ペインの secondaryPath タブを左ペインへドラッグ移動（再読込なし・オーバーレイ解除・Idle）
            var rightSecItem = FindTabItem(rightTabList, secondaryPath);
            var rightSecText = rightSecItem.GetVisualDescendants().OfType<TextBlock>().First();
            var rightPressPoint = RootCenter(rightSecText);
            var leftDropPoint = WorkspaceToRoot(leftPaneRoot.Bounds.Center);
            using (var ptr1 = new Pointer(100101, PointerType.Mouse, isPrimary: true))
            {
                RaiseTabPointer(rightSecText, new PointerPressedEventArgs(
                    rightSecText, ptr1, _window, rightPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(rightSecText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, rightSecText, ptr1, _window, leftDropPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var showedLeftOverlay = mainWindow.IsTabDragActive && leftDropOverlay.IsVisible && !rightDropOverlay.IsVisible && ghostLayer.IsVisible;
                RaiseTabPointer(_window, new PointerReleasedEventArgs(
                    _window, ptr1, _window, leftDropPoint, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                require(showedLeftOverlay
                    && mainWindow.IsTabDragIdle
                    && !leftDropOverlay.IsVisible
                    && !ghostLayer.IsVisible
                    && _viewModel.IsSplit
                    && _viewModel.ActivePaneId == EditorPaneId.Left
                    && _viewModel.LeftPane.Tabs.Any(t => string.Equals(t.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase))
                    && !_viewModel.RightPane!.Tabs.Any(t => string.Equals(t.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase)),
                    "split-view-tab-drag-moves-between-panes-and-cancels-cleanly");
            }

            // (b) 左ペインからドラッグ開始 → 右ペイン上ハイライト → Esc キャンセル（選択維持・Idle）
            var leftSecItem = FindTabItem(leftTabList, secondaryPath);
            var leftSecText = leftSecItem.GetVisualDescendants().OfType<TextBlock>().First();
            var leftPressPoint = RootCenter(leftSecText);
            var rightDropPoint = WorkspaceToRoot(rightPaneContainer.Bounds.Center);
            using (var ptr2 = new Pointer(100102, PointerType.Mouse, isPrimary: true))
            {
                RaiseTabPointer(leftSecText, new PointerPressedEventArgs(
                    leftSecText, ptr2, _window, leftPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(leftSecText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, leftSecText, ptr2, _window, rightDropPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var showedRightOverlay = mainWindow.IsTabDragActive && rightDropOverlay.IsVisible && ghostLayer.IsVisible;
                var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
                RaiseSearchKey(_window, esc);
                await Frame(ct);
                var cancelledCleanly = showedRightOverlay && esc.Handled && mainWindow.IsTabDragIdle
                    && !rightDropOverlay.IsVisible && !ghostLayer.IsVisible
                    && _viewModel.ActivePaneId == EditorPaneId.Left
                    && string.Equals(_viewModel.LeftPane.SelectedTab?.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase);

                // (c) 再度左 → 右へ移動し、step 5 前の状態へ戻す
                RaiseTabPointer(leftSecText, new PointerPressedEventArgs(
                    leftSecText, ptr2, _window, leftPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(leftSecText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, leftSecText, ptr2, _window, rightDropPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                RaiseTabPointer(_window, new PointerReleasedEventArgs(
                    _window, ptr2, _window, rightDropPoint, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);

                require(cancelledCleanly
                    && mainWindow.IsTabDragIdle
                    && _viewModel.ActivePaneId == EditorPaneId.Right
                    && _viewModel.RightPane!.Tabs.Any(t => string.Equals(t.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase)),
                    "split-view-tab-drag-moves-between-panes-and-cancels-cleanly-roundtrip");
            }

            // (d) Pending 中の Grid 外移動→Dragging 遷移／Grid 外リリース→Idle／ウィンドウ外リリース後復帰（!IsLeftButtonPressed）／× ボタン非干渉
            rightSecItem = FindTabItem(rightTabList, secondaryPath);
            rightSecText = rightSecItem.GetVisualDescendants().OfType<TextBlock>().First();
            rightPressPoint = RootCenter(rightSecText);
            var chromePoint = RootCenter(chromeHeader);

            bool pendingMovedOutsideStartsDrag;
            using (var ptr3 = new Pointer(100103, PointerType.Mouse, isPrimary: true))
            {
                RaiseTabPointer(rightSecText, new PointerPressedEventArgs(
                    rightSecText, ptr3, _window, rightPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(chromeHeader, new PointerEventArgs(
                    InputElement.PointerMovedEvent, chromeHeader, ptr3, _window, chromePoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                pendingMovedOutsideStartsDrag = mainWindow.IsTabDragActive && ghostLayer.IsVisible;
                RaiseSearchKey(_window, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await Frame(ct);
            }

            bool pendingReleasedOutsideClears;
            using (var ptr4 = new Pointer(100104, PointerType.Mouse, isPrimary: true))
            {
                RaiseTabPointer(rightSecText, new PointerPressedEventArgs(
                    rightSecText, ptr4, _window, rightPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(chromeHeader, new PointerReleasedEventArgs(
                    chromeHeader, ptr4, _window, chromePoint, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                pendingReleasedOutsideClears = mainWindow.IsTabDragIdle && !ghostLayer.IsVisible;
            }

            bool pendingLeftReleasedOutsideWindowClears;
            using (var ptr5 = new Pointer(100105, PointerType.Mouse, isPrimary: true))
            {
                RaiseTabPointer(rightSecText, new PointerPressedEventArgs(
                    rightSecText, ptr5, _window, rightPressPoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(_window, new PointerEventArgs(
                    InputElement.PointerMovedEvent, _window, ptr5, _window, rightPressPoint + new Point(2, 0), 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                pendingLeftReleasedOutsideWindowClears = mainWindow.IsTabDragIdle && !ghostLayer.IsVisible;
            }

            var closeButton = rightSecItem.GetVisualDescendants().OfType<Button>().First();
            bool closeButtonIgnored;
            using (var ptr6 = new Pointer(100106, PointerType.Mouse, isPrimary: true))
            {
                var closePoint = RootCenter(closeButton);
                RaiseTabPointer(closeButton, new PointerPressedEventArgs(
                    closeButton, ptr6, _window, closePoint, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaiseTabPointer(closeButton, new PointerEventArgs(
                    InputElement.PointerMovedEvent, closeButton, ptr6, _window, closePoint + new Point(20, 0), 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                closeButtonIgnored = mainWindow.IsTabDragIdle && !ghostLayer.IsVisible;
            }

            require(pendingMovedOutsideStartsDrag
                && pendingReleasedOutsideClears
                && pendingLeftReleasedOutsideWindowClears
                && closeButtonIgnored,
                "split-view-tab-drag-pending-out-of-grid-and-window-no-leak");
        }

        // 5. 再度の Ctrl+\ / Cmd+\ で分割解除・右ペイン完全破棄・1 ペイン復帰
        var unsplitKey = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.OemPipe,
            PhysicalKey = PhysicalKey.Backslash,
            KeyModifiers = modifier
        };
        RaiseSearchKey(rightControl.Editor.TextArea, unsplitKey);
        await Frame(ct);
        await Frame(ct);

        require(unsplitKey.Handled
            && !_viewModel.IsSplit
            && _viewModel.RightPane is null
            && mainWindow.RightPaneControl is null
            && rightControl.IsDetached
            && !splitter.IsVisible
            && !leftActiveBar.IsVisible,
            "split-view-unsplit-detaches-right-pane");

        // 追加した secondaryPath タブを閉じて後続テスト用に 1 タブ状態へ戻す
        while (_viewModel.LeftPane.Tabs.Count > 1)
        {
            var extra = _viewModel.LeftPane.Tabs.LastOrDefault(t => string.Equals(t.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase));
            if (extra is null) break;
            _viewModel.CloseTab(extra);
        }
        await Frame(ct);

        // 6. #159: 1 ペイン単独タブ無効・タブ順序入れ替え・非アクティブ押下キャンセル選択維持・Released 再判定・タブ閉鎖中断・1 ペイン左右ドロップ分割
        {
            var leftTabList = _window.FindControl<ListBox>("TabList")!;
            var sourceSurface = _window.FindControl<Grid>("SourceSurface")!;
            var ghostLayer = _window.FindControl<Canvas>("TabDragGhostLayer")!;
            var insertIndicator = _window.FindControl<Border>("TabDragInsertIndicator")!;
            var splitPreview = _window.FindControl<Border>("SinglePaneSplitPreviewOverlay")!;
            var splitPreviewLabel = _window.FindControl<TextBlock>("SinglePaneSplitPreviewLabel")!;
            var leftDropOverlay = _window.FindControl<Border>("LeftPaneDropOverlay")!;
            var rightDropOverlay = _window.FindControl<Border>("RightPaneDropOverlay")!;

            void RaisePtr(Control target, PointerEventArgs args)
            {
                _scriptedRowPointer = args;
                try { target.RaiseEvent(args); }
                finally { _scriptedRowPointer = null; }
            }
            Point RootCenter(Control target) => target.TranslatePoint(new Rect(target.Bounds.Size).Center, _window)!.Value;
            Point RootPoint(Control target, double rx, double ry) =>
                target.TranslatePoint(new Point(target.Bounds.Width * rx, target.Bounds.Height * ry), _window)!.Value;
            ListBoxItem FindItem(ListBox list, string fullPath)
            {
                var items = (System.Collections.IList)list.ItemsSource!;
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is TabViewModel vm && string.Equals(vm.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                        return (ListBoxItem)list.ContainerFromIndex(i)!;
                }
                throw new InvalidOperationException($"Tab item not found: {fullPath}");
            }

            var firstPath = _viewModel.LeftPane.Tabs[0].FullPath;

            // (a) 1 ペイン単独タブ時はドラッグ無効
            using (var ptr = new Pointer(100201, PointerType.Mouse, isPrimary: true))
            {
                var soloItem = FindItem(leftTabList, firstPath);
                var soloText = soloItem.GetVisualDescendants().OfType<TextBlock>().First();
                var p0 = RootCenter(soloText);
                RaisePtr(soloText, new PointerPressedEventArgs(
                    soloText, ptr, _window, p0, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(soloText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, soloText, ptr, _window, p0 + new Point(40, 0), 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                require(!_viewModel.IsSplit && mainWindow.IsTabDragIdle && !ghostLayer.IsVisible,
                    "split-view-tab-drag-single-tab-disabled");
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, p0 + new Point(40, 0), 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
            }

            // 3 タブ状態にする（firstPath, secondaryPath, thirdPath）
            var thirdPath = Path.Combine(Path.GetDirectoryName(secondaryPath)!, "CallSubSymbol.cs");
            await _viewModel.OpenFilesAsync([secondaryPath, thirdPath], OpenOrigin.Menu);
            await Frame(ct);
            await Frame(ct);

            // (b) 非アクティブタブ（firstPath）を押下 → ドラッグ → Esc キャンセルで押下後選択維持
            //     続けて PointerMoved（No-op）と異なる PointerReleased（右端）で再判定されて入れ替え成功
            //     さらにドラッグ中の対象タブ閉鎖で非破壊キャンセル
            var overlaysNonHit = !ghostLayer.IsHitTestVisible && !insertIndicator.IsHitTestVisible
                && !splitPreview.IsHitTestVisible && !leftDropOverlay.IsHitTestVisible && !rightDropOverlay.IsHitTestVisible;
            using (var ptr = new Pointer(100202, PointerType.Mouse, isPrimary: true))
            {
                var firstItem = FindItem(leftTabList, firstPath);
                var firstText = firstItem.GetVisualDescendants().OfType<TextBlock>().First();
                var thirdItem = FindItem(leftTabList, thirdPath);
                var pFirst = RootCenter(firstText);
                var pThirdRight = RootPoint(thirdItem, 0.85, 0.5);

                RaisePtr(firstText, new PointerPressedEventArgs(
                    firstText, ptr, _window, pFirst, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(firstText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, firstText, ptr, _window, pThirdRight, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var showedIndicator = mainWindow.IsTabDragActive && insertIndicator.IsVisible && !splitPreview.IsVisible;
                RaiseSearchKey(_window, new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await Frame(ct);
                var keptSelectionAfterCancel = showedIndicator && mainWindow.IsTabDragIdle && !insertIndicator.IsVisible
                    && string.Equals(_viewModel.LeftPane.SelectedTab?.FullPath, firstPath, StringComparison.OrdinalIgnoreCase)
                    && _viewModel.LeftPane.Tabs.Select(t => t.FullPath).SequenceEqual([firstPath, secondaryPath, thirdPath]);

                // PointerMoved は元の位置付近、PointerReleased は 3 番目タブの右端 -> リリース座標で再判定して末尾へ移動
                RaisePtr(firstText, new PointerPressedEventArgs(
                    firstText, ptr, _window, pFirst, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(firstText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, firstText, ptr, _window, pFirst + new Point(10, 0), 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, pThirdRight, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                var reorderedByRelease = _viewModel.LeftPane.Tabs.Select(t => t.FullPath)
                    .SequenceEqual([secondaryPath, thirdPath, firstPath]);

                // 元の順序 [firstPath, secondaryPath, thirdPath] へ戻す
                AssertReorderBack();
                void AssertReorderBack()
                {
                    var fTab = _viewModel.LeftPane.Tabs.First(t => string.Equals(t.FullPath, firstPath, StringComparison.OrdinalIgnoreCase)).State;
                    _viewModel.ReorderTab(fTab, 0);
                }
                await Frame(ct);

                // ドラッグ中の対象タブ閉鎖 -> 非破壊キャンセル
                var secItem = FindItem(leftTabList, secondaryPath);
                var secText = secItem.GetVisualDescendants().OfType<TextBlock>().First();
                var pSec = RootCenter(secText);
                RaisePtr(secText, new PointerPressedEventArgs(
                    secText, ptr, _window, pSec, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(secText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, secText, ptr, _window, pSec + new Point(40, 0), 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var secVm = _viewModel.LeftPane.Tabs.First(t => string.Equals(t.FullPath, secondaryPath, StringComparison.OrdinalIgnoreCase));
                _viewModel.CloseTab(secVm);
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, RootPoint(sourceSurface, 0.85, 0.5), 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                var closedDuringDragCancelled = mainWindow.IsTabDragIdle && !_viewModel.IsSplit
                    && _viewModel.LeftPane.Tabs.Select(t => t.FullPath).SequenceEqual([firstPath, thirdPath]);

                require(overlaysNonHit && keptSelectionAfterCancel && reorderedByRelease && closedDuringDragCancelled,
                    "split-view-tab-drag-reorder-and-cancel-preserves-selection");
            }

            // (c) 1 ペイン 3 タブでのコード領域中央帯キャンセル・右 40% ドロップ（50% プレビュー）・左 40% ドロップ（50% プレビュー・順序維持）
            await _viewModel.OpenFilesAsync([secondaryPath], OpenOrigin.Menu);
            await Frame(ct);
            await Frame(ct);
            // 現在 [firstPath, thirdPath, secondaryPath]
            using (var ptr = new Pointer(100203, PointerType.Mouse, isPrimary: true))
            {
                var pCenter = RootPoint(sourceSurface, 0.50, 0.50);
                var pRight = RootPoint(sourceSurface, 0.85, 0.50);
                var pLeft = RootPoint(sourceSurface, 0.15, 0.50);

                // 中央 20% 帯はプレビュー非表示・ドロップキャンセル
                var secItem = FindItem(leftTabList, secondaryPath);
                var secText = secItem.GetVisualDescendants().OfType<TextBlock>().First();
                var pSec = RootCenter(secText);
                RaisePtr(secText, new PointerPressedEventArgs(
                    secText, ptr, _window, pSec, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(secText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, secText, ptr, _window, pCenter, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var centerNoPreview = mainWindow.IsTabDragActive && !splitPreview.IsVisible && !insertIndicator.IsVisible;
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, pCenter, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                var centerCancelled = centerNoPreview && !_viewModel.IsSplit && mainWindow.IsTabDragIdle;

                // 右 40% ドロップ: 50% 右プレビュー確認 -> secondaryPath のみ右ペインへ
                RaisePtr(secText, new PointerPressedEventArgs(
                    secText, ptr, _window, pSec, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(secText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, secText, ptr, _window, pRight, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var rightPreviewOk = splitPreview.IsVisible
                    && splitPreviewLabel.Text == UiStrings.DropSplitRight
                    && Math.Abs(splitPreview.Width - sourceSurface.Bounds.Width * 0.5) < 1.5;
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, pRight, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                var splitRightOk = rightPreviewOk && _viewModel.IsSplit
                    && _viewModel.ActivePaneId == EditorPaneId.Right
                    && _viewModel.LeftPane.Tabs.Select(t => t.FullPath).SequenceEqual([firstPath, thirdPath])
                    && _viewModel.RightPane!.Tabs.Select(t => t.FullPath).SequenceEqual([secondaryPath]);

                // 一度分割解除 -> 左 40% ドロップ: 50% 左プレビュー確認 -> firstPath のみ左ペイン・残り [thirdPath, secondaryPath] を右ペインへ
                _viewModel.Unsplit();
                await Frame(ct);
                var firstItem = FindItem(leftTabList, firstPath);
                var firstText = firstItem.GetVisualDescendants().OfType<TextBlock>().First();
                var pFirst = RootCenter(firstText);
                RaisePtr(firstText, new PointerPressedEventArgs(
                    firstText, ptr, _window, pFirst, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                RaisePtr(firstText, new PointerEventArgs(
                    InputElement.PointerMovedEvent, firstText, ptr, _window, pLeft, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                await Frame(ct);
                var leftPreviewOk = splitPreview.IsVisible
                    && splitPreviewLabel.Text == UiStrings.DropSplitLeft
                    && Math.Abs(splitPreview.Width - sourceSurface.Bounds.Width * 0.5) < 1.5;
                RaisePtr(_window, new PointerReleasedEventArgs(
                    _window, ptr, _window, pLeft, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                await Frame(ct);
                var splitLeftOk = leftPreviewOk && _viewModel.IsSplit
                    && _viewModel.ActivePaneId == EditorPaneId.Left
                    && _viewModel.LeftPane.Tabs.Select(t => t.FullPath).SequenceEqual([firstPath])
                    && _viewModel.RightPane!.Tabs.Select(t => t.FullPath).SequenceEqual([thirdPath, secondaryPath]);

                require(centerCancelled && splitRightOk && splitLeftOk,
                    "split-view-tab-drag-single-pane-split-left-right-and-center-cancel");
            }

            // 後続テスト用に 1 ペイン・firstPath のみに戻す
            _viewModel.Unsplit();
            await Frame(ct);
            while (_viewModel.LeftPane.Tabs.Count > 1)
            {
                var extra = _viewModel.LeftPane.Tabs.LastOrDefault(t => !string.Equals(t.FullPath, firstPath, StringComparison.OrdinalIgnoreCase));
                if (extra is null) break;
                _viewModel.CloseTab(extra);
            }
            await Frame(ct);
        }
        _editor.TextArea.ClearSelection();
        _editor.CaretOffset = 0;
        _editor.TextArea.Focus();
        await Frame(ct);
    }
}
