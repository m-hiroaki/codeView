using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using CodeView.Contracts;
using CodeView.Diagnostics;
using CodeView.Files;
using CodeView.Navigation;
using CodeView.Operations;
using CodeView.Settings;
using CodeView.Resources;

namespace CodeView.Presentation;

internal sealed partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly Border _fileDropOverlay;
    private bool _allowClose;
    private bool _closing;
    private ClipboardCopyCoordinator? _copies;

    public MainWindow(MainWindowViewModel viewModel, string[] args)
    {
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("window-constructor-start");
#endif
        _viewModel = viewModel;
        AvaloniaXamlLoader.Load(this);
        _fileDropOverlay = this.FindControl<Border>("FileDropOverlay")!;
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("window-xaml-loaded");
#endif
        DataContext = viewModel;
        ApplyTheme(viewModel.Theme);
        ConfigureChrome();
        ConfigureMainMenu();
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        ConfigureSplitView(modifier);
        ConfigureResizablePanels(viewModel);
        ConfigureReadingTrail(modifier);
        this.FindControl<MenuItem>("OpenMenu")!.InputGesture = new KeyGesture(Key.O, modifier);
        this.FindControl<MenuItem>("OpenFolderMenu")!.InputGesture = new KeyGesture(Key.O, modifier | KeyModifiers.Shift);
        this.FindControl<MenuItem>("CloseMenu")!.InputGesture = new KeyGesture(Key.W, modifier);
        this.FindControl<MenuItem>("FindDefinitionsMenu")!.InputGesture = new KeyGesture(Key.F12);
        this.FindControl<MenuItem>("FindReferencesMenu")!.InputGesture = new KeyGesture(Key.F1);
        var jumpModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Alt;
        this.FindControl<MenuItem>("JumpBackMenu")!.InputGesture = new KeyGesture(Key.Left, jumpModifier);
        this.FindControl<MenuItem>("JumpForwardMenu")!.InputGesture = new KeyGesture(Key.Right, jumpModifier);
        this.FindControl<MenuItem>("InFileSearchMenu")!.InputGesture = new KeyGesture(Key.F, modifier);
        this.FindControl<MenuItem>("WorkspaceSearchMenu")!.InputGesture = new KeyGesture(Key.F, modifier | KeyModifiers.Shift);
        var fileTreeToggleGesture = CreateFileTreeToggleGesture(modifier);
        this.FindControl<MenuItem>("FileTreeMenu")!.InputGesture = fileTreeToggleGesture;
        var fileTreeToggleTooltip = string.Format(
            UiStrings.FileTreeToggleTooltip,
            OperatingSystem.IsMacOS() ? "Cmd+B" : "Ctrl+B");
        var fileTreeToggleButton = this.FindControl<Button>("FileTreeToggleButton")!;
        ToolTip.SetTip(fileTreeToggleButton, fileTreeToggleTooltip);
        Avalonia.Automation.AutomationProperties.SetName(fileTreeToggleButton, fileTreeToggleTooltip);
        var hideSearchGesture = new KeyGesture(Key.J, modifier);
        this.FindControl<MenuItem>("HideSearchMenu")!.InputGesture = hideSearchGesture;
        ToolTip.SetTip(this.FindControl<Button>("HideSearchButton")!,
            string.Format(UiStrings.HideSearchTooltip, OperatingSystem.IsMacOS() ? "Cmd+J" : "Ctrl+J"));
        this.FindControl<ListBox>("SearchResultsList")!.AddHandler(KeyDownEvent, SearchResultKeyDown,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        // The list's directional navigation may consume arrows before they bubble.
        this.FindControl<ListBox>("FileTreeList")!.AddHandler(KeyDownEvent, TreeKeyDown, RoutingStrategies.Tunnel);
        ConfigureFileTreeStickyScroll();
        AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (key.KeyModifiers == jumpModifier && key.Key is Key.Left or Key.Right)
            {
                key.Handled = true;
                await RunAsync(() => NavigateJumpAsync(key.Key == Key.Left));
            }
            else viewModel.RecordUserInteraction();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Take the shortcut before AvaloniaEdit's built-in search handler receives it.
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key != Key.F || key.KeyModifiers != modifier) return;
            key.Handled = true;
            Run(ShowInFileSearch);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (!viewModel.HasWorkspace || !fileTreeToggleGesture.Matches(key)) return;
            key.Handled = true;
            Run(ToggleFileTree);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (!viewModel.SearchPanel.IsVisible || !hideSearchGesture.Matches(key)) return;
            key.Handled = true;
            Run(HideSearch);
        }, RoutingStrategies.Tunnel);
        // Keep the shortcut at window scope even when a focused control handles the key.
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key != Key.W || key.KeyModifiers != modifier) return;
            key.Handled = true;
            if (_closing) return;
            if (viewModel.HasTabs)
                Run(viewModel.CloseFile);
            else
                Close();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Ctrl+Tab belongs to the open files, even when the focused control handles Tab.
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key != Key.Tab || key.KeyModifiers is not (KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
                || !viewModel.HasTabs) return;
            key.Handled = true;
            Run(() =>
            {
                viewModel.CycleTab(key.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                if (viewModel.HasDocument || viewModel.IsVirtualDiffActive || viewModel.IsImageActive) FocusActiveDocument();
            });
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => viewModel.RecordUserInteraction(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, (_, _) => viewModel.RecordUserInteraction(), RoutingStrategies.Tunnel, handledEventsToo: true);
        KeyDown += async (_, key) =>
        {
            if (key.KeyModifiers == KeyModifiers.None && key.Key is Key.F1 or Key.F12)
            {
                key.Handled = true;
                await RunAsync(() => FindSymbolAsync(definitions: key.Key == Key.F12));
                return;
            }
            if (HandleCallHierarchyKey(key)) return;
            if (key.Key is Key.Enter or Key.Escape && (HandleGoToLineKey(key) || await HandleSearchKeyAsync(key))) return;
            if (key.Key == Key.F && key.KeyModifiers == (modifier | KeyModifiers.Shift))
            { key.Handled = true; Run(ShowSearch); return; }
            if (key.Key == Key.O && key.KeyModifiers == (modifier | KeyModifiers.Shift))
            { key.Handled = true; await RunAsync(OpenFolderAsync); return; }
            if (key.KeyModifiers != modifier) return;
            if (key.Key == Key.O)
            {
                key.Handled = true;
                await RunAsync(OpenFilesAsync);
            }
        };
        var editor = this.FindControl<TextEditor>("Editor")!;
        ConfigureCallHierarchy();
        ConfigureStickyScroll(editor);
        ConfigureMarkdownView(modifier);
        ConfigureImageViewer(modifier);
        ConfigureSymbols(editor, modifier);
        ConfigureGitHistory(modifier);
        ConfigureGitBranchSwitcher();
        ConfigureQuickFileOpen(modifier);
        ConfigureDocumentFontSize(editor, modifier);
        ConfigureIdentifierClicks(editor);
        ConfigureEditorContextMenu(editor);
        ConfigureGoToLine(modifier);
        // AvaloniaEdit can consume Escape even without a selection.
        AddHandler(KeyDownEvent, (_, key) =>
        {
            if (key.Key == Key.Escape && key.KeyModifiers == KeyModifiers.None && editor.TextArea.IsKeyboardFocusWithin
                && editor.TextArea.Selection.IsEmpty && !viewModel.LeftPane.InFileSearch.IsVisible && !IsLeftGoToLineVisible
                && viewModel.LeftPane.InFileSearch.ClearIdentifier())
                key.Handled = true;
        }, RoutingStrategies.Tunnel);
        var leftMargins = editor.TextArea.LeftMargins;
        leftMargins.Remove(leftMargins.Single(DottedLineMargin.IsDottedLineMargin));
        leftMargins.OfType<LineNumberMargin>().Single().Margin = new Thickness(0, 0, 16, 0);
        var gitDiffMargin = new GitDiffMargin();
        leftMargins.Add(gitDiffMargin);
        viewModel.LeftPane.GitDiffChanged += (active, hunks) =>
        {
            gitDiffMargin.Update(active, hunks);
            UpdateStickyHeader(editor);
        };
        AddHandler(KeyDownEvent, async (_, key) =>
        {
            if (_closing || key.Key != Key.C || key.KeyModifiers != modifier || !editor.TextArea.IsKeyboardFocusWithin
                || editor.TextArea.Selection is AvaloniaEdit.Editing.RectangleSelection) return;
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.HasInteractiveDocument) return;
#endif
            key.Handled = true;
            await RunAsync(() => CopySourceAsync(editor, EditorPaneId.Left));
        }, RoutingStrategies.Tunnel);
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.Document)) _copies?.Invalidate();
        };
        SyntaxColorizer? syntaxColorizer = null;
        BracketColorizer? bracketColorizer = null;
        viewModel.LeftPane.SyntaxChanged += highlighting =>
        {
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.TryApplyContextualSyntax(highlighting)) return;
#endif
            var textView = editor.TextArea.TextView;
            SetBracketFoldings(editor, highlighting?.Brackets);
            if (syntaxColorizer is null && highlighting is null) return;
            if (syntaxColorizer is not null) textView.LineTransformers.Remove(syntaxColorizer);
            if (bracketColorizer is not null)
            {
                textView.LineTransformers.Remove(bracketColorizer);
                textView.BackgroundRenderers.Remove(bracketColorizer);
                bracketColorizer = null;
            }
            syntaxColorizer = highlighting is not null && viewModel.LeftPane.Document is { } document
                ? new(document, highlighting) : null;
            if (syntaxColorizer is not null) textView.LineTransformers.Add(syntaxColorizer);
            if (highlighting is not null && viewModel.LeftPane.Document is { } bracketDocument)
            {
                bracketColorizer = new(bracketDocument, highlighting.Brackets, viewModel.IsLightTheme);
                textView.LineTransformers.Add(bracketColorizer);
                textView.BackgroundRenderers.Add(bracketColorizer);
            }
            SetStickySyntax(editor, syntaxColorizer);
            textView.Redraw();
        };
        InFileMatchRenderer? searchRenderer = null;
        var identifierMarkers = this.FindControl<IdentifierScrollMarkers>("IdentifierMarkers")!;
        viewModel.LeftPane.InFileSearch.IdentifierMatchesChanged += () =>
        {
            var matches = viewModel.LeftPane.InFileSearch.IdentifierMatches;
            identifierMarkers.Update(editor, viewModel.LeftPane.Document, matches);
            UpdateIdentifierLimitStatus();
            UpdateSearchRenderer();
        };
        viewModel.LeftPane.InFileSearch.MatchesChanged += () =>
        {
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.TryApplyContextualMatches(viewModel.LeftPane.InFileSearch)) return;
#endif
            UpdateSearchRenderer();
        };
        void UpdateSearchRenderer()
        {
            var textView = editor.TextArea.TextView;
            if (viewModel.LeftPane.InFileSearch.IsVisible || viewModel.LeftPane.InFileSearch.IdentifierMatches.Count != 0)
            {
                if (searchRenderer is null)
                {
                    searchRenderer = new(viewModel.LeftPane.InFileSearch);
                    textView.BackgroundRenderers.Add(searchRenderer);
                }
                textView.InvalidateLayer(searchRenderer.Layer);
            }
            else if (searchRenderer is { } existing)
            {
                textView.BackgroundRenderers.Remove(existing);
                textView.InvalidateLayer(existing.Layer);
                searchRenderer = null;
            }
        }
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(MainWindowViewModel.Theme)) return;
            ApplyTheme(viewModel.Theme);
            gitDiffMargin.InvalidateVisual();
            if (searchRenderer is not null)
                editor.TextArea.TextView.InvalidateLayer(searchRenderer.Layer);
            identifierMarkers.InvalidateVisual();
            RefreshMarkdownTheme();
            ApplyLightboxCardTheme();
            RefreshImageViewerTheme();
            _diffSurface.RefreshTheme();
            _rightPaneControl?.RefreshTheme();
        };
        viewModel.LeftPane.InFileSearch.FatalFailure += FailAndClose;
        // Text drag/drop is disabled in editor options. Its detach handler sets a local false,
        // so explicitly allow file drops to bubble from the text area to this window.
        DragDrop.SetAllowDrop(this, true);
        DragDrop.SetAllowDrop(editor.TextArea, true);
        AddHandler(DragDrop.DragEnterEvent, FileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, FileDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, FileDragLeave, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, FileDropped, RoutingStrategies.Bubble, handledEventsToo: true);
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("probe-attach-start");
        GuiPerformanceProbe.Attach(this, editor, viewModel, args.Length > 0);
        GuiPerformanceProbe.Checkpoint("probe-attach-end");
#endif
        editor.TextArea.Caret.PositionChanged += (_, _) => viewModel.SavePanePosition(EditorPaneId.Left, editor.TextArea.Caret.Line, editor.TextArea.Caret.Column);
        editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => viewModel.SavePaneViewport(EditorPaneId.Left, editor.TextArea.TextView.HorizontalOffset, editor.TextArea.TextView.VerticalOffset);
        viewModel.LeftPane.RestoreCaret += (line, column) =>
        {
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.TryRestoreOriginal(line, column)) return;
#endif
            RestoreBracketFoldings(editor);
            ExpandBracketFoldsAt(editor.Document.GetOffset(line, column));
            editor.TextArea.Caret.Location = new TextLocation(line, column);
            editor.ScrollTo(line, column);
        };
        viewModel.LeftPane.RestoreViewport += (horizontal, vertical, epoch) =>
        {
            var view = editor.TextArea.TextView;
            if (!NeedsDeferredViewportRestore(view.HorizontalOffset, view.VerticalOffset, horizontal, vertical))
            {
                KeepStickyTargetVisible(editor);
                return;
            }
            var interaction = viewModel.InteractionEpoch;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ShouldRestorePendingViewport(_closing, viewModel.LeftPane.HasDocument, _sourceSurface.IsVisible,
                    epoch, viewModel.LeftPane.ViewEpoch, interaction, viewModel.InteractionEpoch)) return;
#if CODEVIEW_PERFORMANCE_PROBE
                if (GuiPerformanceProbe.HasInteractiveDocument) return;
#endif
                // The candidate's ScrollTo*Offset methods are no-ops in 12.0.0.
                var scrollable = (IScrollable)editor.TextArea.TextView;
                scrollable.Offset = EditorViewport.Constrain(horizontal, vertical, scrollable.Extent, scrollable.Viewport);
                KeepStickyTargetVisible(editor);
            }, DispatcherPriority.Loaded);
        };
        viewModel.LeftPane.SelectSearchRange += (offset, length) =>
        {
            ShowLeftMarkdownPreview(false);
            var epoch = viewModel.LeftPane.ViewEpoch;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || !viewModel.CanApplyResultSelectionForPane(EditorPaneId.Left, epoch)) return;
#if CODEVIEW_PERFORMANCE_PROBE
                if (GuiPerformanceProbe.TrySelectOriginal(offset, length)) { editor.TextArea.Focus(); return; }
#endif
                ShowLeftMarkdownPreview(false);
                if (editor.Document is null) return;
                var intOffset = Math.Clamp(checked((int)offset), 0, editor.Document.TextLength);
                var safeLength = Math.Clamp(length, 0, editor.Document.TextLength - intOffset);
                ExpandBracketFoldsAt(intOffset);
                editor.Select(intOffset, safeLength);
                editor.CaretOffset = intOffset;
                var location = editor.Document.GetLocation(intOffset);
                editor.ScrollTo(location.Line, location.Column);
                CenterLineInViewport(editor, location);
                // 12.0.0 ScrollTo resets targetX to zero; reveal the actual shaped caret rectangle.
                editor.TextArea.TextView.EnsureVisualLines();
                editor.TextArea.Caret.BringCaretToView(40);
                KeepStickyTargetVisible(editor);
                editor.TextArea.Focus();
            }, DispatcherPriority.Loaded);
        };
        viewModel.LeftPane.ClearSearchSelection += () =>
        {
#if CODEVIEW_PERFORMANCE_PROBE
            if (GuiPerformanceProbe.TrySelectOriginal(0, 0, clear: true)) return;
#endif
            if (viewModel.LeftPane.HasDocument) editor.Select(editor.CaretOffset, 0);
        };
        viewModel.TreeRowRevealed += row =>
        {
            if (!_closing && viewModel.IsTreeVisible && viewModel.FileTree.IsCurrentRow(row))
                ScrollFileTreeRowIntoView(row);
        };
        var recentStartupGate = args.Length == 0 ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Opened += async (_, _) =>
        {
            // Let the welcome actions paint before measuring and drawing the history rows.
            RequestAnimationFrame(_ => RequestAnimationFrame(_ =>
            {
                if (!_closing) this.FindControl<Grid>("RecentHistoryHost")!.IsVisible = true;
            }));
            await RunAsync(() => viewModel.InitializeAsync(args, recentStartupGate?.Task));
            if (recentStartupGate is not null)
                RequestAnimationFrame(_ => RequestAnimationFrame(_ => recentStartupGate.TrySetResult()));
#if CODEVIEW_PERFORMANCE_PROBE
            GuiPerformanceProbe.InitializationFinished(viewModel.HasDocument);
#endif
#if CODEVIEW_SEMANTIC_PROBE
            await BundledSemanticProbe.RunAsync(this, viewModel, editor);
#endif
        };
        viewModel.FatalFailure += () => { Program.MarkFailed(); Close(); };
        var checkingTrailClose = false;
        Closing += async (_, eventArgs) =>
        {
            if (_allowClose) return;
            eventArgs.Cancel = true;
            if (_closing || checkingTrailClose) return;
            checkingTrailClose = true;
            await viewModel.PrepareShutdownDuringBranchSwitchAsync();
            var canClose = await viewModel.CanLeaveTrailAsync();
            checkingTrailClose = false;
            if (!canClose) return;
            _closing = true;
            CancelTabDrag();
            _rightPaneControl?.DetachAndDispose();
            _rightPaneControl = null;
            _rightPaneHost.Content = null;
            CancelFontViewportRestore(editor);
            HideFileDropOverlay();
            SetBracketFoldings(editor, null);
            DetachImageViewer();
            _diffSurface.Detach();
            _stickyCancellation?.Cancel();
            _symbolsCancellation?.Cancel();
            recentStartupGate?.TrySetResult();
            await StopAndWaitAsync(() =>
            {
                try { _copies?.Dispose(); }
                finally { viewModel.Stop(); }
            }, () =>
            {
                var pending = Task.WhenAll(viewModel.PendingWork, _copies?.PendingWork ?? Task.CompletedTask, _stickyWork, _symbolsWork);
#if CODEVIEW_PERFORMANCE_PROBE
                pending = Task.WhenAll(pending, GuiPerformanceProbe.PendingCopyWork);
#endif
                return pending;
            }, Program.MarkFailed, beforeStop: Task.WhenAll(
                viewModel.PendingPreferenceSettings,
                viewModel.FlushSessionOnShutdownAsync(TimeSpan.FromMilliseconds(WorkspaceSessionLimits.ShutdownFlushTimeoutMs))));
#if CODEVIEW_PERFORMANCE_PROBE
            GuiPerformanceProbe.ConfirmRowShutdown(viewModel);
#endif
            _allowClose = true;
            Dispatcher.UIThread.Post(Close);
        };
#if CODEVIEW_PERFORMANCE_PROBE
        GuiPerformanceProbe.Checkpoint("window-constructor-end");
#endif
    }

    internal static bool NeedsDeferredViewportRestore(double currentHorizontal, double currentVertical,
        double targetHorizontal, double targetVertical) =>
        currentHorizontal != targetHorizontal || currentVertical != targetVertical;

    internal static bool ShouldRestorePendingViewport(bool closing, bool hasDocument, bool sourceVisible,
        long savedView, long currentView, long savedInteraction, long currentInteraction) =>
        !closing && hasDocument && sourceVisible
        && savedView == currentView && savedInteraction == currentInteraction;

    internal static async Task StopAndWaitAsync(Action stop, Func<Task> getPending, Action markFailed,
        TimeProvider? timeProvider = null, Task? beforeStop = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
        if (beforeStop is { IsCompleted: false })
        {
            try { await beforeStop.WaitAsync(TimeSpan.FromMilliseconds(250), clock, deadline.Token); }
            catch (TimeoutException) when (!beforeStop.IsCompleted) { }
            catch (Exception) { markFailed(); }
        }
        try { stop(); }
        catch (Exception) { markFailed(); }
        try
        {
            var pending = getPending();
            try { await pending.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !pending.IsCompleted)
            {
                // The wait expired; keep observing the actual work until process exit.
                _ = pending.ContinueWith(task =>
                {
                    _ = task.Exception;
                    markFailed();
                }, CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception) { markFailed(); }
    }

    private async Task CopySourceAsync(TextEditor editor, EditorPaneId? paneId = null)
    {
        var offset = editor.SelectionStart;
        var length = editor.SelectionLength;
        if (length == 0 && editor.Options.CutCopyWholeLine && editor.Document is { } document)
        {
            var line = document.GetLineByNumber(editor.TextArea.Caret.Line);
            offset = line.Offset;
            length = line.TotalLength;
        }

        if (_viewModel.BeginCopyForPane(paneId ?? _viewModel.ActivePaneId, offset, length) is not { } selection) return;
        _copies ??= new ClipboardCopyCoordinator(WriteSourceClipboardAsync);
        ClipboardCopyRequest request;
        try { request = _copies.Start(selection); }
        catch { selection.Dispose(); throw; }

        var result = await request.Completion;
        if (result.Status == ClipboardCopyStatus.Unavailable && !_closing && _copies.CanAdopt(request))
            _viewModel.SetStatus(UiStrings.ClipboardUnavailable);
    }

    private async Task WriteSourceClipboardAsync(string text)
    {
        var clipboard = Clipboard ?? throw new ClipboardUnavailableException();
        try
        {
            await clipboard.SetValueAsync(DataFormat.Text, text);
            await clipboard.FlushAsync();
        }
        catch (Exception error) when (error is ExternalException and not SEHException or IOException or NotSupportedException)
        { throw new ClipboardUnavailableException(); }
    }

    private async Task OpenFilesAsync()
    {
        var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiStrings.OpenFile, AllowMultiple = true
        });
        await OpenPickerSelectionAsync(selected);
    }

    private static void ApplyTheme(AppTheme theme)
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = theme == AppTheme.Light ? ThemeVariant.Light : ThemeVariant.Dark;
    }


    private void ConfigureChrome()
    {
        var root = this.FindControl<Grid>("MainLayout")!;
        var header = this.FindControl<Grid>("ChromeHeader")!;
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsExtendedIntoWindowDecorationsProperty || change.Property == WindowStateProperty
                || change.Property == OffScreenMarginProperty) Update();
        };
        Update();

        void Update()
        {
            root.Margin = IsExtendedIntoWindowDecorations ? OffScreenMargin : default;
            header.Margin = !IsExtendedIntoWindowDecorations || WindowState == WindowState.FullScreen ? default
                : OperatingSystem.IsMacOS() ? new Thickness(76, 0, 0, 0) : new Thickness(0, 0, 188, 0);
        }
    }

    private void ConfigureMainMenu()
    {
        var host = this.FindControl<StackPanel>("ChromeStack")!;
        var menu = this.FindControl<Menu>("MainMenu")!;
        var button = this.FindControl<Button>("ChromeMenuButton")!;
        // A detached Menu cannot receive the framework's global Alt processing.
        menu.DataContext = _viewModel;
        host.Children.Remove(menu);
        IInputElement? returnFocus = null;
        var closeOnClick = false;
        Key? pressedAlt = null;
        var altPressedAlone = false;
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (pressedAlt == args.Key) return;
            if (pressedAlt is null && args.Key is Key.LeftAlt or Key.RightAlt)
            {
                pressedAlt = args.Key;
                altPressedAlone = args.KeyModifiers == KeyModifiers.Alt && !menu.IsOpen;
            }
            else altPressedAlone = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, args) =>
        {
            if (pressedAlt != args.Key) return;
            pressedAlt = null;
            if (!altPressedAlone || (args.KeyModifiers & ~KeyModifiers.Alt) != KeyModifiers.None || menu.IsOpen) return;
            ToggleMenu();
            args.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) =>
        {
            pressedAlt = null;
            menu.Close();
            HideFileDropOverlay();
        };
        AddHandler(PointerPressedEvent, (_, args) =>
        {
            altPressedAlone = false;
            if (args.Source != button && (args.Source is not ILogical logical || !button.IsLogicalAncestorOf(logical))) return;
            closeOnClick = menu.IsOpen;
            if (!closeOnClick) returnFocus = FocusManager?.GetFocusedElement();
        }, RoutingStrategies.Tunnel);
        button.Click += (_, _) =>
        {
            if (closeOnClick)
            {
                closeOnClick = false;
                menu.Close();
            }
            else ToggleMenu();
        };
        menu.Closed += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, menu)) return;
            var focused = FocusManager?.GetFocusedElement();
            menu.IsVisible = false;
            host.Children.Remove(menu);
            if (!_closing && (focused is null || focused == button || (focused is ILogical logical && menu.IsLogicalAncestorOf(logical))))
                returnFocus?.Focus();
            returnFocus = null;
        };

        void ToggleMenu()
        {
            if (_closing) return;
            if (menu.IsOpen) { menu.Close(); return; }
            returnFocus ??= FocusManager?.GetFocusedElement();
            host.Children.Add(menu);
            menu.IsVisible = true;
            UpdateLayout();
            menu.Open();
        }
    }

    private void ConfigureResizablePanels(MainWindowViewModel viewModel)
    {
        const double MinimumTreeWidth = SplitLayoutLimits.MinimumTreeWidth;
        const double MinimumSidebarWidth = SplitLayoutLimits.MinimumSidebarWidth;
        var columns = this.FindControl<Grid>("DocumentLayout")!.ColumnDefinitions;
        var sidebarRows = this.FindControl<Grid>("RightSidebar")!.RowDefinitions;
        var trailRows = this.FindControl<Grid>("RightSidebarLayout")!.RowDefinitions;
        var treePane = this.FindControl<Border>("FileTreePane")!;
        var contents = this.FindControl<Border>("MarkdownContentsPane")!;
        var sidebarSplitter = this.FindControl<GridSplitter>("SearchResultsSplitter")!;
        var heightSplitter = this.FindControl<GridSplitter>("RightSidebarHeightSplitter")!;
        var tree = columns[0];
        var sidebar = columns[2];
        var savedTreeWidth = 280d;
        var savedSidebarWidth = 336d;
        var savedContentsHeight = new GridLength(2, GridUnitType.Star);
        var savedSearchHeight = new GridLength(3, GridUnitType.Star);

        bool TopSidebarVisible() => !viewModel.GitHistoryPanel.IsVisible && (contents.IsVisible || viewModel.SymbolsPanel.IsVisible);
        bool SearchSidebarVisible() => !viewModel.GitHistoryPanel.IsVisible && viewModel.SearchPanel.IsVisible;
        bool SidebarVisible() => viewModel.GitHistoryPanel.IsVisible || TopSidebarVisible() || SearchSidebarVisible() || viewModel.IsTrailVisible;

        void UpdateLimits()
        {
            var width = Bounds.Width > 0 ? Bounds.Width : Width;
            var (treeMax, sidebarMax) = SplitLayoutMath.ComputeSidebarMaxWidths(
                width, viewModel.IsTreeVisible, SidebarVisible(), viewModel.IsSplit);
            tree.MaxWidth = treeMax;
            sidebar.MaxWidth = sidebarMax;
            UpdateSplitPaneLimits();
        }
        _refreshPanelLimits = UpdateLimits;

        void UpdateTree()
        {
            UpdateLimits();
            if (viewModel.IsTreeVisible)
            {
                tree.MinWidth = MinimumTreeWidth;
                if (tree.Width.Value == 0) tree.Width = new GridLength(savedTreeWidth);
            }
            else
            {
                var hadTreeFocus = treePane.IsKeyboardFocusWithin;
                if (tree.Width.Value > 0) savedTreeWidth = tree.Width.Value;
                tree.MinWidth = 0;
                tree.Width = new GridLength(0);
                if (hadTreeFocus) RestoreFocusAfterClosingFileTree();
            }
        }

        void UpdateSidebar()
        {
            UpdateLimits();
            var showHistory = viewModel.GitHistoryPanel.IsVisible;
            var showTop = TopSidebarVisible();
            var showResults = SearchSidebarVisible();
            var showBoth = showTop && showResults;
            trailRows[0].Height = viewModel.IsTrailVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            trailRows[1].Height = viewModel.IsTrailVisible && !(showTop || showResults || showHistory)
                ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            // The splitter updates the star weights. Capture them before collapsing either row.
            if (heightSplitter.IsVisible && !showBoth)
            {
                savedContentsHeight = sidebarRows[0].Height;
                savedSearchHeight = sidebarRows[2].Height;
            }
            heightSplitter.IsVisible = showBoth;
            sidebarRows[0].MinHeight = showBoth ? 80 : 0;
            sidebarRows[2].MinHeight = showBoth ? 160 : 0;
            sidebarRows[0].Height = showHistory
                ? new GridLength(1, GridUnitType.Star)
                : showTop ? savedContentsHeight : new GridLength(0);
            sidebarRows[1].Height = new GridLength(showBoth ? heightSplitter.Height : 0);
            sidebarRows[2].Height = showResults ? savedSearchHeight : new GridLength(0);
            sidebarSplitter.IsVisible = SidebarVisible();
            if (sidebarSplitter.IsVisible)
            {
                sidebar.MinWidth = MinimumSidebarWidth;
                if (sidebar.Width.Value == 0) sidebar.Width = new GridLength(savedSidebarWidth);
            }
            else
            {
                if (sidebar.Width.Value > 0) savedSidebarWidth = sidebar.Width.Value;
                sidebar.MinWidth = 0;
                sidebar.Width = new GridLength(0);
            }
        }

        SizeChanged += (_, _) => UpdateLimits();
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainWindowViewModel.IsTreeVisible)) UpdateTree();
            if (change.PropertyName == nameof(MainWindowViewModel.IsTrailVisible)) UpdateSidebar();
        };
        viewModel.SearchPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SearchPanelViewModel.IsVisible)) UpdateSidebar();
        };
        contents.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty) UpdateSidebar();
        };
        viewModel.SymbolsPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SymbolsPanelViewModel.IsVisible)) UpdateSidebar();
        };
        viewModel.GitHistoryPanel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(GitHistoryPanelViewModel.IsVisible)) UpdateSidebar();
        };
        viewModel.CaptureLayoutWidths = () =>
        {
            var treeWidth = tree.Width.Value > 0 ? tree.Width.Value : savedTreeWidth;
            var sidebarWidth = sidebar.Width.Value > 0 ? sidebar.Width.Value : savedSidebarWidth;
            return (treeWidth, sidebarWidth, _savedLeftRatio);
        };
        viewModel.CaptureRightSidebarPanel = () =>
        {
            if (viewModel.GitHistoryPanel.IsVisible) return SessionRightSidebarPanel.GitHistory;
            if (viewModel.SearchPanel.IsVisible) return SessionRightSidebarPanel.Search;
            if (viewModel.SymbolsPanel.IsVisible) return SessionRightSidebarPanel.Symbols;
            if (contents.IsVisible) return SessionRightSidebarPanel.MarkdownContents;
            return SessionRightSidebarPanel.None;
        };
        viewModel.ApplyLayoutRestore = (ui, splitRatio) =>
        {
            savedTreeWidth = Math.Clamp(ui.FileTreeWidth, MinimumTreeWidth, WorkspaceSessionLimits.MaxPanelWidth);
            savedSidebarWidth = Math.Clamp(ui.RightSidebarWidth, MinimumSidebarWidth, WorkspaceSessionLimits.MaxPanelWidth);
            _savedLeftRatio = Math.Clamp(splitRatio, WorkspaceSessionLimits.SplitRatioMin, WorkspaceSessionLimits.SplitRatioMax);
            if (viewModel.IsTreeVisible) tree.Width = new GridLength(savedTreeWidth);
            if (SidebarVisible()) sidebar.Width = new GridLength(savedSidebarWidth);
            UpdateSplitPaneLimits();
        };
        this.FindControl<GridSplitter>("FileTreeSplitter")!.DragCompleted += (_, _) =>
        {
            if (tree.Width.Value > 0) savedTreeWidth = tree.Width.Value;
            viewModel.MarkSessionDirty(SessionDirtyKind.Viewport);
        };
        sidebarSplitter.DragCompleted += (_, _) =>
        {
            if (sidebar.Width.Value > 0) savedSidebarWidth = sidebar.Width.Value;
            viewModel.MarkSessionDirty(SessionDirtyKind.Viewport);
        };
        UpdateTree();
        UpdateSidebar();
    }

    private async Task<bool> HandleSearchKeyAsync(KeyEventArgs key)
    {
        if (_rightPaneControl is { } rightControl && await rightControl.HandleSearchKeyAsync(key))
            return true;

        var inFileInput = this.FindControl<TextBox>("InFileQuery")!;
        var folderInput = this.FindControl<TextBox>("SearchQuery")!;
        if (key.Key == Key.Enter)
        {
            if (_viewModel.LeftPane.InFileSearch.IsVisible && inFileInput.IsFocused
                && key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && !IsComposing(inFileInput))
            {
                key.Handled = true;
                await RunAsync(() => MoveLeftInFileAsync(key.KeyModifiers == KeyModifiers.Shift));
                return true;
            }

            if (_viewModel.SearchPanel.IsVisible && folderInput.IsFocused
                && key.KeyModifiers == KeyModifiers.None && !IsComposing(folderInput))
            {
                key.Handled = true;
                await RunAsync(_viewModel.SearchPanel.StartAsync);
                return true;
            }
            return false;
        }

        if (key.KeyModifiers != KeyModifiers.None) return false;
        var results = this.FindControl<ListBox>("SearchResultsList")!;
        if (_viewModel.SearchPanel.IsVisible && _viewModel.SearchPanel.IsRunning
            && (folderInput.IsFocused || results.IsKeyboardFocusWithin)
            && (!folderInput.IsFocused || !IsComposing(folderInput)))
        {
            key.Handled = true;
            Run(_viewModel.SearchPanel.Cancel);
            return true;
        }

        var bar = this.FindControl<Border>("InFileSearchBar")!;
        var editor = this.FindControl<TextEditor>("Editor")!;
        if (_viewModel.LeftPane.InFileSearch.IsVisible && (bar.IsKeyboardFocusWithin || editor.TextArea.IsKeyboardFocusWithin
                || _markdownSurface.IsKeyboardFocusWithin)
            && !IsComposing(inFileInput))
        {
            key.Handled = true;
            Run(HideLeftInFileSearch);
            return true;
        }
        if (editor.TextArea.IsKeyboardFocusWithin && _viewModel.LeftPane.InFileSearch.ClearIdentifier())
        {
            key.Handled = true;
            return true;
        }
        return false;
    }

    private static bool IsComposing(TextBox input) =>
        input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.PreeditText is { Length: > 0 };

    private void ShowSearch()
    {
        if (!_viewModel.CanSearchWorkspace) return;
        var interaction = _viewModel.InteractionEpoch;
        var workspace = _viewModel.WorkspaceEpoch;
        _viewModel.SearchPanel.IsVisible = true;
        var input = this.FindControl<TextBox>("SearchQuery")!;
        if (!input.Focus())
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && _viewModel.InteractionEpoch == interaction && _viewModel.SearchPanel.IsVisible
                    && _viewModel.CanSearchWorkspace && _viewModel.WorkspaceEpoch == workspace)
                    input.Focus();
            }, DispatcherPriority.Loaded);
    }

    private void ShowInFileSearch()
    {
        if (IsRightPaneActive)
        {
            _rightPaneControl!.ShowInFileSearch();
            return;
        }
        if (!_viewModel.LeftPane.InFileSearch.CanOpen) return;
        var interaction = _viewModel.InteractionEpoch;
        _viewModel.LeftPane.InFileSearch.IsVisible = true;
        var input = this.FindControl<TextBox>("InFileQuery")!;
        if (input.Focus())
        {
            input.SelectAll();
            return;
        }
        var revision = _viewModel.LeftPane.InFileSearch.Revision;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && _viewModel.InteractionEpoch == interaction
                && _viewModel.LeftPane.InFileSearch.IsVisible && _viewModel.LeftPane.InFileSearch.Revision == revision
                && input.Focus())
                input.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void HideLeftInFileSearch()
    {
        _viewModel.LeftPane.InFileSearch.IsVisible = false;
        if (LeftVisibleMarkdownViewer is { } preview) preview.Focus();
        else if (_viewModel.LeftPane.IsImageActive) _imageSurface.Focus();
        else this.FindControl<TextEditor>("Editor")!.TextArea.Focus();
    }

    private async Task MoveLeftInFileAsync(bool previous)
    {
        if (LeftVisibleMarkdownViewer is { } preview)
        {
            RefreshMarkdownFind();
            if (previous) preview.FindPrevious();
            else preview.FindNext();
            return;
        }
        var editor = this.FindControl<TextEditor>("Editor")!;
        var document = editor.Document;
        var epoch = _viewModel.LeftPane.ViewEpoch;
        var interaction = _viewModel.InteractionEpoch;
        var caret = editor.CaretOffset;
        var start = editor.SelectionStart;
        var length = editor.SelectionLength;
        var search = _viewModel.LeftPane.InFileSearch;
#if CODEVIEW_PERFORMANCE_PROBE
        var projected = GuiPerformanceProbe.TryReadContextualSelection(out var original);
        if (projected) (caret, start, length) = original;
#endif
        var work = search.MoveAsync(caret, start, length, previous);
        var revision = search.Revision;
        var target = await work;
        if (_closing || target is not { } match || _viewModel.LeftPane.ViewEpoch != epoch
            || _viewModel.InteractionEpoch != interaction || search.Revision != revision) return;
#if CODEVIEW_PERFORMANCE_PROBE
        if (projected)
        {
            if (GuiPerformanceProbe.TryReadContextualSelection(out var current) && current == original)
                GuiPerformanceProbe.TrySelectOriginal(match.Offset, checked((int)match.Length));
            return;
        }
#endif
        if (!ReferenceEquals(document, editor.Document) || editor.CaretOffset != caret
            || editor.SelectionStart != start || editor.SelectionLength != length) return;

        var offset = checked((int)match.Offset);
        ExpandBracketFoldsAt(offset);
        editor.CaretOffset = offset;
        editor.Select(offset, checked((int)match.Length));
        var location = document.GetLocation(offset);
        editor.ScrollTo(location.Line, location.Column);
        editor.TextArea.TextView.EnsureVisualLines();
        editor.TextArea.Caret.BringCaretToView(40);
        KeepStickyTargetVisible(editor);
    }

    private void ShowInFileSearchClicked(object? sender, RoutedEventArgs args) => Run(ShowInFileSearch);
    private void HideInFileSearchClicked(object? sender, RoutedEventArgs args) => Run(HideLeftInFileSearch);
    private async void InFilePreviousClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => MoveLeftInFileAsync(true));
    private async void InFileNextClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => MoveLeftInFileAsync(false));

    private Task FindSymbolAsync(bool definitions) => FindSymbolCoreAsync(ActiveTextEditor, definitions);

    private Task FindSymbolCoreAsync(TextEditor editor, bool definitions)
    {
#if CODEVIEW_PERFORMANCE_PROBE
        if (!IsRightPaneActive && GuiPerformanceProbe.TryReadContextualSelection(out var original))
            return Find(original.Caret, original.Start, original.Length);
#endif
        if (!ReferenceEquals(editor.Document, _viewModel.Document))
        {
            _viewModel.SetStatus(UiStrings.NavigationUnavailableInProjection);
            return Task.CompletedTask;
        }
        return Find(editor.CaretOffset, editor.SelectionStart, editor.SelectionLength);

        Task Find(int caret, int start, int length) => definitions
            ? _viewModel.FindDefinitionsAsync(caret, start, length)
            : _viewModel.FindReferencesAsync(caret, start, length);
    }

    private async void FindReferencesClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => FindSymbolAsync(definitions: false));
    private async void FindDefinitionsClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => FindSymbolAsync(definitions: true));
    private async void JumpBackClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => NavigateJumpAsync(back: true));
    private async void JumpForwardClicked(object? sender, RoutedEventArgs args) => await RunAsync(() => NavigateJumpAsync(back: false));

    private async Task NavigateJumpAsync(bool back)
    {
        var epoch = _viewModel.ViewEpoch;
        await (back ? _viewModel.JumpBackAsync() : _viewModel.JumpForwardAsync());
        if (!_closing && _viewModel.HasDocument && _viewModel.ViewEpoch != epoch)
            ActiveTextEditor.TextArea.Focus();
    }

    internal static KeyGesture CreateFileTreeToggleGesture(KeyModifiers modifier) => new(Key.B, modifier);

    private void ToggleFileTreeClicked(object? sender, RoutedEventArgs args) => Run(ToggleFileTree);
    private void ToggleFileTree()
    {
        if (!_viewModel.HasWorkspace) return;
        var treePane = this.FindControl<Border>("FileTreePane");
        var hadTreeFocus = _viewModel.IsTreeVisible && treePane?.IsKeyboardFocusWithin == true;
        if (!_viewModel.ToggleTree()) return;
        if (!_viewModel.IsTreeVisible && hadTreeFocus)
            RestoreFocusAfterClosingFileTree();
    }

    private void RestoreFocusAfterClosingFileTree()
    {
        if (_viewModel.HasDocument || _viewModel.IsVirtualDiffActive || _viewModel.IsImageActive)
        {
            FocusActiveDocument();
            return;
        }
        if (_viewModel.IsWelcomeVisible)
        {
            this.FindControl<Button>("EmptyOpenFolderButton")?.Focus();
            return;
        }
        if (this.FindControl<Button>("WorkspaceEmptyOpenFileButton") is { IsVisible: true, IsEffectivelyEnabled: true } openFileButton)
        {
            openFileButton.Focus();
            return;
        }
        Focus();
    }

    private void ShowSearchClicked(object? sender, RoutedEventArgs args) => Run(ShowSearch);
    private void ToggleChromeSearchClicked(object? sender, RoutedEventArgs args) => Run(() =>
    {
        if (!_viewModel.SearchPanel.IsVisible) ShowSearch();
        else HideSearch();
    });
    private async void StartSearchClicked(object? sender, RoutedEventArgs args) => await RunAsync(_viewModel.SearchPanel.StartAsync);
    private void CancelSearchClicked(object? sender, RoutedEventArgs args) => Run(_viewModel.SearchPanel.Cancel);
    private void ClearSearchClicked(object? sender, RoutedEventArgs args) => Run(_viewModel.SearchPanel.Clear);
    private void HideSearchClicked(object? sender, RoutedEventArgs args) => Run(HideSearch);
    private void HideSearch()
    {
        _viewModel.SearchPanel.IsVisible = false;
        if (_viewModel.HasDocument || _viewModel.IsVirtualDiffActive || _viewModel.IsImageActive) FocusActiveDocument();
        else if (_viewModel.IsWelcomeVisible) this.FindControl<Button>("EmptyOpenFolderButton")!.Focus();
        else this.FindControl<Button>("WorkspaceEmptyOpenFileButton")!.Focus();
    }
    private async void SearchResultDoubleTapped(object? sender, TappedEventArgs args)
    {
        for (var current = args.Source as Visual; current is not null && !ReferenceEquals(current, sender);
            current = current.GetVisualParent())
        {
            if (current is not ListBoxItem { Content: SearchResultRow row }) continue;
            if (!_viewModel.SearchPanel.CanActivate(row)) return;
            args.Handled = true;
            await RunAsync(() => _viewModel.ActivateSearchResultAsync(row));
            return;
        }
    }
    private async void SearchResultKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None || _viewModel.SearchPanel.SelectedRow is not { } row) return;
        args.Handled = true;
        await RunAsync(() => _viewModel.ActivateSearchResultAsync(row));
    }

    private async Task OpenFolderAsync()
    {
        var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = UiStrings.OpenFolder, AllowMultiple = false
        });
        await OpenPickerSelectionAsync(selected);
    }

    private async Task OpenPickerSelectionAsync(IReadOnlyList<IStorageItem> selected)
    {
        IReadOnlyList<string>? paths = null;
        try
        {
            if (_closing || selected.Count == 0) return;
            var result = FileDropInput.ReadPaths(selected, item => item);
            if (result.Status == OperationStatus.Success)
                paths = result.Value;
            else
                _viewModel.SetStatus(result.Error!.Code == ErrorCode.QueueFull
                    ? UiStrings.PickerSelectionLimit
                    : UiStrings.PickerLocalItemsRequired);
        }
        finally
        {
            foreach (var item in selected) item.Dispose();
        }

        if (paths is not null) await _viewModel.OpenFilesAsync(paths, OpenOrigin.Menu);
    }

    private async Task RunAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error)
        {
            AppLog.Error("UI", error, "unhandled exception in RunAsync");
            FailAndClose();
        }
    }

    private void Run(Action operation) => RunUiAction(operation, FailAndClose);

    internal static void RunUiAction(Action operation, Action failed)
    {
        try { operation(); }
        catch (Exception error)
        {
            AppLog.Error("UI", error, "unhandled exception in RunUiAction");
            failed();
        }
    }

    private void FailAndClose()
    {
        _viewModel.MarkSessionFatalFailed();
        ReportUiFailure(Program.MarkFailed,
            () => _viewModel.SetStatus(UiStrings.UnexpectedFailure), Close);
    }

    internal static void ReportUiFailure(Action markFailed, Action notify, Action close)
    {
        markFailed();
        // A failing status subscriber must not escape an async-void event and bypass
        // Closing's cancellation/wait boundary. The process is already marked failed.
        try { notify(); }
        catch (Exception) { }
        close();
    }

    private void SetFileDropOverlayVisible(bool visible)
    {
        if (_fileDropOverlay.IsVisible != visible) _fileDropOverlay.IsVisible = visible;
    }

    private void HideFileDropOverlay() => SetFileDropOverlayVisible(false);

    private void FileDragOver(object? sender, DragEventArgs args)
    {
        args.Handled = true;
        try
        {
            var canOffer = !_closing && FileDropInput.CanOfferCopy(args.DataTransfer, args.DragEffects);
            args.DragEffects = canOffer ? DragDropEffects.Copy : DragDropEffects.None;
            SetFileDropOverlayVisible(canOffer);
        }
        catch (Exception error)
        {
            AppLog.Error("UI", error, "unhandled exception in FileDragOver");
            args.DragEffects = DragDropEffects.None;
            HideFileDropOverlay();
            FailAndClose();
        }
    }

    private void FileDragLeave(object? sender, DragEventArgs args)
    {
        args.Handled = true;
        HideFileDropOverlay();
    }

    private async void FileDropped(object? sender, DragEventArgs args)
    {
        args.Handled = true;
        HideFileDropOverlay();
        await RunAsync(() =>
        {
            var allowed = args.DragEffects;
            args.DragEffects = DragDropEffects.None;
            if (_closing || (allowed & DragDropEffects.Copy) == 0 || !args.DataTransfer.Contains(DataFormat.File))
                return Task.CompletedTask;
            // Validate the full transfer here so a delivered over-limit drop can report its reason.
            return _viewModel.OpenDropAsync(args.DataTransfer, () =>
            {
                args.DragEffects = DragDropEffects.Copy;
                CloseMarkdownLightbox(restoreFocus: false);
            });
        });
    }

    private async void OpenClicked(object? sender, RoutedEventArgs args) => await RunAsync(OpenFilesAsync);
    private async void OpenFolderClicked(object? sender, RoutedEventArgs args) => await RunAsync(OpenFolderAsync);
    private async void OpenRecentClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RecentItem item }) await RunAsync(() => _viewModel.ReopenRecentAsync(item));
    }
    private async void RemoveRecentClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RecentItem item }) await RunAsync(() => _viewModel.RemoveRecentAsync(item.FullPath));
    }
    private async void ClearRecentClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.RemoveRecentAsync(null));

    private async void UpdateCppTagsClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.UpdateCppIndexAsync(rebuild: false));

    private async void RebuildCppTagsClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.UpdateCppIndexAsync(rebuild: true));

    private void CancelCppTagsClicked(object? sender, RoutedEventArgs args) => _viewModel.CancelCppIndex();

    private async void EnableSyntheticClangdClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.EnableSyntheticClangdAsync(regenerate: false));

    private async void RegenerateSyntheticClangdClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(() => _viewModel.EnableSyntheticClangdAsync(regenerate: true));

    private void CancelSyntheticClangdClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.CancelSyntheticClangdGeneration);

    private void DisableSyntheticClangdClicked(object? sender, RoutedEventArgs args) =>
        Run(_viewModel.DisableSyntheticClangd);

    private async void EditSemanticNavigationClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            if (!_viewModel.CanSearchWorkspace) return;
            var epoch = _viewModel.WorkspaceEpoch;
            var current = _viewModel.SemanticOptions;
            var project = new TextBox { Name = "RoslynProject", Text = current?.CSharpProject, PlaceholderText = UiStrings.RoslynProjectPlaceholder };
            var database = new TextBox { Name = "ClangdDatabase", Text = current?.CompilationDatabase, PlaceholderText = UiStrings.CompilationDatabasePlaceholder };
            var syntheticStatus = new TextBlock { Name = "SyntheticClangdDialogStatus", Text = _viewModel.SyntheticClangdStatusSummary, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 11 };
            var syntheticGenerate = new Button
            {
                Name = "SyntheticClangdDialogGenerate",
                Content = _viewModel.IsSyntheticClangdActive ? UiStrings.SyntheticClangdRegenerate : UiStrings.SyntheticClangdEnableAction,
                Classes = { "ink" },
                IsEnabled = _viewModel.CanManageSyntheticClangd && !_viewModel.IsSyntheticClangdGenerating
            };
            var syntheticDisable = new Button
            {
                Name = "SyntheticClangdDialogDisable",
                Content = UiStrings.SyntheticClangdDisable,
                Classes = { "ink" },
                IsEnabled = _viewModel.CanManageSyntheticClangd && _viewModel.IsSyntheticClangdActive
            };
            var apply = new Button { Name = "EnableSemanticNavigation", Content = UiStrings.EnableSemantic, Classes = { "ink", "primary" } };
            var disable = new Button { Name = "DisableSemanticNavigation", Content = UiStrings.UseSimpleSearch, Classes = { "ink" } };
            var cancel = new Button { Content = UiStrings.Cancel, IsCancel = true, Classes = { "ink" } };
            var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            var dialog = new Window
            {
                Title = UiStrings.SemanticSettingsTitle,
                Width = 560,
                MaxHeight = 680,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            dialog.Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Margin = new Thickness(16), Spacing = 10, Children =
                    {
                        new TextBlock
                        {
                            Text = UiStrings.SemanticSettingsTrustNote,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap
                        },
                        PathField(UiStrings.RoslynProjectLabel, project),
                        PathField(UiStrings.CompilationDatabaseLabel, database),
                        new StackPanel
                        {
                            Spacing = 6,
                            Children =
                            {
                                new TextBlock { Text = UiStrings.SyntheticClangdSettingsSectionTitle, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                                syntheticStatus,
                                new StackPanel
                                {
                                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                                    Spacing = 8,
                                    Children = { syntheticGenerate, syntheticDisable }
                                }
                            }
                        },
                        error,
                        new StackPanel
                        {
                            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                            Children = { cancel, disable, apply }
                        }
                    }
                }
            };
            var dialogClosed = false;
            dialog.Closed += (_, _) => dialogClosed = true;
            void RefreshSyntheticDialogControls()
            {
                if (dialogClosed) return;
                syntheticStatus.Text = _viewModel.SyntheticClangdStatusSummary;
                syntheticGenerate.Content = _viewModel.IsSyntheticClangdActive
                    ? UiStrings.SyntheticClangdRegenerate
                    : UiStrings.SyntheticClangdEnableAction;
                syntheticGenerate.IsEnabled = _viewModel.CanManageSyntheticClangd && !_viewModel.IsSyntheticClangdGenerating;
                syntheticDisable.IsEnabled = _viewModel.CanManageSyntheticClangd && _viewModel.IsSyntheticClangdActive;
            }
            syntheticGenerate.Click += async (_, _) => await RunAsync(async () =>
            {
                var regenerate = _viewModel.IsSyntheticClangdActive;
                syntheticGenerate.IsEnabled = false;
                syntheticDisable.IsEnabled = false;
                syntheticStatus.Text = UiStrings.SyntheticClangdGenerating;
                await _viewModel.EnableSyntheticClangdAsync(regenerate);
                if (!dialogClosed) RefreshSyntheticDialogControls();
            });
            syntheticDisable.Click += (_, _) => Run(() =>
            {
                _viewModel.DisableSyntheticClangd();
                RefreshSyntheticDialogControls();
            });
            cancel.Click += (_, _) => dialog.Close();
            disable.Click += (_, _) =>
            {
                if (_viewModel.ConfigureSemanticNavigation(epoch, null)) dialog.Close();
            };
            apply.Click += (_, _) =>
            {
                if (_viewModel.EnableBundledSemanticNavigation(epoch, Input(project), Input(database), AppContext.BaseDirectory)) dialog.Close();
                else error.Text = _viewModel.Status;
            };
            await dialog.ShowDialog(this);

            Control PathField(string label, TextBox input)
            {
                Avalonia.Automation.AutomationProperties.SetName(input, label);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                var browse = new Button { Content = UiStrings.Browse, Classes = { "ink" } };
                Avalonia.Automation.AutomationProperties.SetName(browse, string.Format(UiStrings.BrowseField, label));
                Grid.SetColumn(browse, 1);
                row.Children.Add(input);
                row.Children.Add(browse);
                browse.Click += async (_, _) => await RunAsync(async () =>
                {
                    var paths = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = label });
                    if (paths.FirstOrDefault()?.TryGetLocalPath() is { } path) input.Text = path;
                });
                return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, row } };
            }
            static string? Input(TextBox box) => box.Text?.Trim() is { Length: > 0 } value ? value : null;
        });

    private async void EditExcludedFoldersClicked(object? sender, RoutedEventArgs args) =>
        await RunAsync(async () =>
        {
            if (_viewModel.EditableSettings is not { } settings) return;
            var names = new TextBox
            {
                Name = "ExcludedFolderNames",
                AcceptsReturn = true,
                MinHeight = 160,
                MaxHeight = 320,
                MaxLength = 128 * 1024,
                Text = string.Join(Environment.NewLine, settings.ExcludedDirectoryNames)
            };
            Avalonia.Automation.AutomationProperties.SetName(names, UiStrings.ExcludedFolderNames);
            var cancel = new Button { Name = "CancelExcludedFolders", Content = UiStrings.Cancel, IsCancel = true, Classes = { "ink" } };
            var save = new Button { Name = "SaveExcludedFolders", Content = UiStrings.Save, Classes = { "ink", "primary" } };
            var dialog = new Window
            {
                Title = UiStrings.ExcludedFoldersTitle,
                Width = 450,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(16), Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = UiStrings.ExcludedFoldersInstructions,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                        names,
                        new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { cancel, save } }
                    }
                }
            };
            cancel.Click += (_, _) => dialog.Close();
            save.Click += async (_, _) =>
            {
                await RunAsync(async () =>
                {
                    save.IsEnabled = false;
                    cancel.IsEnabled = false;
                    var entries = (names.Text ?? "").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    await _viewModel.SaveExcludedNamesAsync(entries);
                    dialog.Close();
                });
            };
            await dialog.ShowDialog(this);
        });
    private async void RefreshWorkspaceClicked(object? sender, RoutedEventArgs args) => await RunAsync(_viewModel.RefreshWorkspaceAsync);
    private void ToggleGitBlameClicked(object? sender, RoutedEventArgs args) => Run(_viewModel.ToggleGitBlame);

    private async Task OpenParentWorkspaceAsync()
    {
        await _viewModel.OpenParentWorkspaceAsync();
        if (!_closing && _viewModel.IsTreeVisible && _viewModel.FileTree.SelectedRow is { } selected)
            ScrollFileTreeRowIntoView(selected);
    }

    private async void OpenParentWorkspaceClicked(object? sender, RoutedEventArgs args) => await RunAsync(OpenParentWorkspaceAsync);
    private async Task ActivateTreeRowAsync(FileTreeRow row)
    {
        var interaction = _viewModel.InteractionEpoch;
        await _viewModel.ActivateTreeRowAsync(row);
        if (!_closing && _viewModel.InteractionEpoch == interaction && row.IsFile
            && _viewModel.FileTree.IsCurrentRow(row) && (_viewModel.HasDocument || _viewModel.IsImageActive) && _viewModel.FilePath == row.Node.Entry.Path.FullPath)
            FocusActiveDocument();
    }

    private async void TreeDisclosureClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is Button { DataContext: FileTreeRow row })
        {
            await RunAsync(async () =>
            {
                var interaction = _viewModel.InteractionEpoch;
                _viewModel.FileTree.SelectedRow = row;
                await _viewModel.ActivateTreeRowAsync(row);
                if (!_closing && _viewModel.InteractionEpoch == interaction && _viewModel.IsTreeVisible
                    && _viewModel.FileTree.IsCurrentRow(row))
                    this.FindControl<ListBox>("FileTreeList")!.Focus();
            });
        }
    }

    private async void TreeDoubleTapped(object? sender, TappedEventArgs args)
    {
        for (var current = args.Source as Visual; current is not null && !ReferenceEquals(current, sender);
            current = current.GetVisualParent())
        {
            if (current is Button) return;
            if (current is not ListBoxItem { Content: FileTreeRow row }) continue;
            if (!_viewModel.FileTree.IsCurrentRow(row)) return;
            args.Handled = true;
            _viewModel.FileTree.SelectedRow = row;
            await RunAsync(() => ActivateTreeRowAsync(row));
            return;
        }
    }

    private async Task RefreshTreeAsync()
    {
        if (_viewModel.QuickFileOpen.IsFilterActive)
        {
            await _viewModel.RefreshWorkspaceAsync();
            return;
        }
        if (_viewModel.FileTree.SelectedRow is { CanExpand: true } row)
            await _viewModel.ExpandTreeRowAsync(row, reload: true);
        else await _viewModel.RefreshWorkspaceAsync();
    }

    private async void RefreshTreeClicked(object? sender, RoutedEventArgs args) => await RunAsync(RefreshTreeAsync);

    private async void TreeKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyModifiers != KeyModifiers.None) return;
        var row = _viewModel.FileTree.SelectedRow;
        if (args.Key == Key.F5) { args.Handled = true; await RunAsync(RefreshTreeAsync); }
        else if (row is not null && args.Key == Key.Enter)
        { args.Handled = true; await RunAsync(() => ActivateTreeRowAsync(row)); }
        else if (row is { CanExpand: true } && args.Key == Key.Right)
        { args.Handled = true; await RunAsync(() => _viewModel.ExpandTreeRowAsync(row)); }
        else if (row is not null && args.Key == Key.Left)
        {
            args.Handled = true;
            Run(() =>
            {
                if (row.CanExpand && row.Node.IsExpanded) _viewModel.CollapseTreeRow(row);
                else if (row.Parent is { } parent)
                {
                    _viewModel.FileTree.SelectedRow = parent;
                    ScrollFileTreeRowIntoView(parent);
                }
            });
        }
    }
    private async void CloseWorkspaceClicked(object? sender, RoutedEventArgs args) => await RunAsync(_viewModel.CloseWorkspaceWithTrailAsync);
    private async void ReloadClicked(object? sender, RoutedEventArgs args) => await RunAsync(_viewModel.ReloadAsync);
    private async void EncodingClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<EncodingChoice>(tag, out var choice))
            await RunAsync(() => _viewModel.ReopenEncodingAsync(choice));
    }
    private void CloseFileClicked(object? sender, RoutedEventArgs args) => Run(_viewModel.CloseFile);
    private void TabSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        Run(() =>
        {
            if (ReferenceEquals(args.Source, sender) && (_viewModel.HasDocument || _viewModel.IsVirtualDiffActive || _viewModel.IsImageActive))
            {
                FocusActiveDocument();
            }
        });
    }

    private void TabDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is Control control && control.DataContext is TabViewModel tab)
        {
            _viewModel.PinTab(tab);
        }
    }
    private void CloseTabClicked(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        Run(() =>
        {
            if (sender is Button { DataContext: TabViewModel tab }) _viewModel.CloseTab(tab);
        });
    }
    private async void ToggleThemeClicked(object? sender, RoutedEventArgs args) => await RunAsync(_viewModel.ToggleThemeAsync);
    private async void SelectThemeClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<AppTheme>(tag, out var theme))
            await RunAsync(() => _viewModel.SetThemeAsync(theme));
    }
    internal static void CenterLineInViewport(TextEditor editor, TextLocation location)
    {
        var view = editor.TextArea.TextView;
        view.EnsureVisualLines();
        var scrollable = (IScrollable)view;
        if (scrollable.Viewport.Height <= 0)
            return;
        var lineMiddleY = view.GetVisualPosition(new TextViewPosition(location), VisualYPosition.LineMiddle).Y;
        var targetY = EditorViewport.ComputeCenteredVerticalOffset(lineMiddleY, scrollable.Viewport.Height);
        var horizontal = double.IsFinite(view.HorizontalOffset) ? Math.Max(0, view.HorizontalOffset) : 0;
        scrollable.Offset = EditorViewport.Constrain(horizontal, targetY, scrollable.Extent, scrollable.Viewport);
    }

    private void ExitClicked(object? sender, RoutedEventArgs args) => Close();
}
