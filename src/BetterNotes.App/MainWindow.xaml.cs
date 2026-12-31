using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterNotes.App.Controls;
using BetterNotes.App.Import;
using BetterNotes.App.Rendering;
using BetterNotes.App.Search;
using BetterNotes.App.Services;
using BetterNotes.App.Theming;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;
using BetterNotes.Core.Search;
using BetterNotes.Core.Storage;
using Microsoft.Win32;
using SkiaSharp;

namespace BetterNotes.App;

public partial class MainWindow : Window
{
    private static readonly string[] SectionPalette =
    [
        "#6B3FA0", "#2E7D32", "#394978", "#9A7400",
        "#9E1B24", "#006978", "#7A4E34", "#6B7280"
    ];

    private readonly NotebookRepository _repository;
    private readonly SearchIndexStore _searchIndexStore;
    private readonly PdfRenderService _pdfService;
    private readonly PdfTextService _pdfTextService;
    private readonly NotebookSearchEngine _searchEngine;
    private readonly HandwritingSearchService _handwritingSearchService = new();
    private HandwritingStyleProfile _handwritingStyleProfile = new();
    private readonly string _handwritingStyleProfilePath;
    private TokenMeansBank _tokenMeansBank = new();
    private readonly string _tokenMeansBankPath;
    private readonly InfiniteCanvasControl _canvas;
    private readonly CanvasWidgetsLayer _widgetsLayer;
    private Point? _lastCanvasClickWorld;
    private readonly RichTextFormatBar _richTextFormatBar;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _searchResultsRefreshTimer;
    private readonly DispatcherTimer _liveInkIndexTimer;
    private readonly DispatcherTimer _syncPollTimer;
    private readonly DispatcherTimer _autoBeautifyTimer;
    private readonly List<string> _pendingAutoBeautifyStrokeIds = [];
    private string? _pendingAutoBeautifyPageId;
    private bool _isAutoBeautifying;
    private bool _isSyncPolling;
    private bool _hasFlushedOnShutdown;
    private long _activeSearchGen;
    private SearchStatusUpdate? _lastSearchStatus;
    private readonly Dictionary<string, PageSearchSummary> _searchPageSummaries = new(StringComparer.Ordinal);
    private bool _currentPageSearchFinished = true;
    private AppSettings _appSettings = new();
    private SettingsPageView? _settingsView;

    private List<Notebook> _notebooks = [];
    private readonly Dictionary<string, (string FilePath, int SortOrder)> _deferredNotebookLinks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedNotebookIds = [];
    private readonly HashSet<string> _collapsedPageIds = [];
    private readonly HashSet<string> _warnedCloudPlaceholderIds = [];
    private readonly HashSet<string> _warnedNewerSchemaIds = [];
    private List<DrawingToolPreset> _drawingTools = [];
    private List<uint> _penCustomColors = [];
    private List<uint> _markerCustomColors = [];
    private readonly InputDeviceToolState _deviceToolState = new();
    private CanvasTool? _temporaryRibbonToolOverride;
    private string _activeRibbonTab = "Draw";
    private string _tabBeforeTextEdit = "Draw";
    private bool _isSnapshotArmed;
    private bool _isImportingOneNote;
    private string? _lastShapeInkPresetId;
    private (CanvasTool Tool, string? PresetId)? _toolBeforeShape;
    private readonly Dictionary<string, Button> _toolButtonsById = new();

    private sealed class LinkPositionPickerSession
    {
        public string OriginNotebookId { get; init; } = string.Empty;
        public string OriginSectionId { get; init; } = string.Empty;
        public string OriginPageId { get; init; } = string.Empty;
        public double OriginPanX { get; init; }
        public double OriginPanY { get; init; }
        public double OriginZoom { get; init; } = 1.0;
        public string TargetNotebookId { get; init; } = string.Empty;
        public string TargetSectionId { get; init; } = string.Empty;
        public string TargetPageId { get; init; } = string.Empty;
        public string DisplayText { get; init; } = string.Empty;
        public CanvasLink? ExistingLink { get; init; }
        public double? PinnedWorldX { get; set; }
        public double? PinnedWorldY { get; set; }
    }
    private LinkPositionPickerSession? _linkPickerSession;

    // Drag-and-drop reordering state for the pen gallery
    private Point _toolDragStartPoint;
    private DrawingToolPreset? _toolDragCandidate;
    private bool _isDraggingTool;

    private enum PageDragMode
    {
        None,
        HorizontalIndent,
        VerticalOrFolder
    }

    // Drag-and-drop state for the pages list (separate gestures: horizontal left/right indent OR vertical/cross-section move)
    private sealed record TouchPageDropTarget(
        Grid RowHost,
        Border RowBorder,
        Brush NormalBorder,
        NotePage Page,
        int DisplayIndex,
        Border TopLine,
        Border BottomLine,
        bool AllowDragReorder,
        IReadOnlyList<NotePage>? DisplayPages,
        bool IsCutPending);
    private sealed record TouchSectionDropTarget(FrameworkElement Host, Border HighlightBorder, Brush RestoreBorder, Notebook Nb, Section Sec, bool IsTopTab);

    private Point _pageDragStartPoint;
    private NotePage? _pageDragCandidate;
    private PageDragMode _pageDragMode = PageDragMode.None;
    private bool _suppressNextPageClick;
    private bool _pageDragIsStylusOrTouch;
    private bool _pageLongPressArmed;
    private DispatcherTimer? _pageLongPressTimer;
    private Border? _pageLongPressBorder;
    private Brush? _pageLongPressRestoreBorderBrush;
    private uint? _activeNativePagePointerId;
    private TouchPageDropTarget? _activeNativePageDragSource;
    private readonly List<TouchPageDropTarget> _touchPageDropTargets = [];
    private readonly List<TouchSectionDropTarget> _touchSectionDropTargets = [];
    private TouchPageDropTarget? _activeTouchPageDrop;
    private bool _activeTouchPageInsertBefore;
    private TouchSectionDropTarget? _activeTouchSectionDrop;
    private CancellationTokenSource? _saveLastOpenedCts;

    // Section drag-and-drop reordering state (works in both side list and top tabs)
    private Point _sectionDragStartPoint;
    private (string NotebookId, string SectionId)? _sectionDragCandidate;
    private bool _sectionDragIsStylusOrTouch;
    private bool _sectionLongPressArmed;
    private DispatcherTimer? _sectionLongPressTimer;
    private bool _suppressNextSectionClick;

    // Active search scope (Page / Section / Notebook)
    private SearchScope _searchScope = SearchScope.Page;

    // In-app clipboard for multi-page Copy / Cut / Paste
    private sealed record PageClipboardEntry(string SourcePageId, string SourceSectionId, string SourceTitle, int IndentLevel);
    private sealed record PageClipboardBatch(List<PageClipboardEntry> Entries, bool IsCut);
    private PageClipboardBatch? _pageClipboard;

    // Multi-page selection state (Ctrl+Click, Shift+Click, Ctrl+A)
    private readonly HashSet<string> _selectedPageIds = new(StringComparer.Ordinal);
    private string? _pageSelectionAnchorId;
    private List<NotePage> _lastVisiblePages = [];
    private bool _isPageOperationBusy;

    private Notebook? _currentNotebook;
    private Section? _currentSection;
    private NotePage? _currentPage;
    private bool _isLoadingUi;
    private bool _hasUnsavedChanges;
    private bool _sidebarVisible = true;
    private PageSortMode _pageSortMode = PageSortMode.None;

    public MainWindow()
    {
        InitializeComponent();

        string dbFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BetterNotes");
        string defaultNotebooksDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "BetterNotes");
        _repository = new NotebookRepository(
            Path.Combine(dbFolder, "betternotes.db"),
            defaultNotebooksDir,
            enableMultiUserSync: true);
        _appSettings = _repository.LoadAppSettings();
        _appSettings.NormalizeWidgetDefaults();
        if (string.IsNullOrWhiteSpace(_appSettings.GitHubUpdateRepo))
        {
            _appSettings.GitHubUpdateRepo = AppSettings.DefaultGitHubUpdateRepo;
        }
        _handwritingStyleProfilePath = Path.Combine(dbFolder, "handwriting_style.json");
        _tokenMeansBankPath = Path.Combine(dbFolder, "token_means_bank.json");

        // Only load optional handwriting beautifier model when the feature is enabled
        if (GitHubUpdateService.EnableBeautifyHandwritingFeature)
        {
            string? startupModelPath = _appSettings.BeautifyModelPath;
            _ = Task.Run(() =>
            {
                OnnxHandwritingDenoiser.LoadModel(startupModelPath);
                _handwritingStyleProfile = HandwritingStyleProfile.Load(_handwritingStyleProfilePath);
                _tokenMeansBank = TokenMeansBank.Load(_tokenMeansBankPath);
            });
        }
        ThemeManager.ApplyTheme(_appSettings.ThemeId);
        AppLocalization.SetLanguage(_appSettings.LanguageCode);
        _searchIndexStore = new SearchIndexStore(Path.Combine(dbFolder, "search_index.db"));
        _pdfService = new PdfRenderService(assetId => _repository.EnsureEmbeddedPdfCached(assetId, _currentPage?.Id));
        _pdfTextService = new PdfTextService(
            assetId => _repository.EnsureEmbeddedPdfCached(assetId, _currentPage?.Id),
            _searchIndexStore);
        _searchEngine = new NotebookSearchEngine(_repository, _pdfTextService, _searchIndexStore);
        WireSearchEngineEvents();
        CanvasRenderer.EmbeddedImageBytesResolver = assetId => _repository.ReadEmbeddedAssetBytes(assetId, _currentPage?.Id);

        _canvas = new InfiniteCanvasControl(_pdfService, _pdfTextService)
        {
            EnableScratchOutGesture = _appSettings.EnableScratchOutGesture,
            EnableHoldToShape = _appSettings.EnableHoldToShape,
            LockPanToSingleAxis = _appSettings.LockPanToSingleAxis,
            LaserColorArgb = _appSettings.LaserColorArgb == 0 ? 0xFFEF4444u : _appSettings.LaserColorArgb,
            LaserHoldAfterLift = _appSettings.LaserHoldAfterLift
        };
        _richTextFormatBar = new RichTextFormatBar(_canvas, initialArgb =>
        {
            var dlg = new RgbaColorPickerWindow(initialArgb) { Owner = this };
            return dlg.ShowDialog() == true ? dlg.SelectedArgb : null;
        });
        TextFormatBarHost.Children.Add(_richTextFormatBar);

        _canvas.DocumentModified += OnCanvasDocumentModified;
        _canvas.CameraChanged += OnCanvasCameraChanged;
        _canvas.ViewportChanged += SyncTitleHeaderTransform;
        _canvas.HistoryChanged += OnCanvasHistoryChanged;
        _canvas.ActiveInputDeviceActivated += OnCanvasInputDeviceActivated;
        _canvas.RequestSelectionColorPicker += OpenSelectionColorPopup;
        _canvas.RequestShapeFillColorPicker += OpenShapeFillColorPopup;
        _canvas.RequestTextNoteBoxBackgroundPicker += OpenTextNoteBoxBackgroundPopup;
        _canvas.RequestTextNoteBoxBorderPicker += OpenTextNoteBoxBorderPopup;
        _canvas.ShapePlacementCompleted += OnCanvasShapePlacementCompleted;
        _canvas.TextEditingStateChanged += OnCanvasTextEditingStateChanged;
        _canvas.SelectionChanged += OnCanvasSelectionChanged;
        _canvas.TextSelectionFormatChanged += state => _richTextFormatBar.UpdateFromState(state);
        _canvas.EditEquationRequested += OpenEditEquationDialog;
        _canvas.EditLinkRequested += OpenEditLinkDialog;
        _canvas.LinkActivated += NavigateToCanvasLink;
        _canvas.SnapshotCopied += () => ShowTransientStatus("Snapshot copied to clipboard");
        _canvas.SnapshotCompleted += OnCanvasSnapshotCompleted;
        _canvas.FormatPainterStateChanged += active =>
        {
            BtnHomeFormatPainter.Style = (Style)FindResource(active ? "ActiveRibbonToolButtonStyle" : "RibbonToolButtonStyle");
            BtnHomeFormatPainter.ToolTip = !active
                ? "Format Painter (click to apply once, double-click to lock until clicked again)"
                : (_canvas.IsFormatPainterLocked
                    ? "Format Painter LOCKED — click again or press Esc to turn off"
                    : "Format Painter active (double-click to lock)");
        };
        _canvas.CopyLinkToPositionRequested += CopyLinkToCanvasPosition;
        _canvas.LinkPositionPicked += OnCanvasLinkPositionPicked;
        _canvas.GraphShapeInserted += OnCanvasGraphShapeInserted;
        _canvas.EditGraphLabelsRequested += OnCanvasEditGraphLabelsRequested;
        _canvas.EditDateTimeFormatRequested += OnCanvasEditDateTimeFormatRequested;
        _canvas.InsertSpaceCancelled += () => SetNonGalleryTool(CanvasTool.Select);
        _canvas.SelectAllLayers = _appSettings.SelectAllLayers;
        _canvas.EraseAllLayers = _appSettings.EraseAllLayers;
        _canvas.SaveSelectedStrokesAsStampRequested += OnSaveSelectedStrokesAsStampRequested;
        _canvas.CopyImageOcrTextRequested += img => _ = OnCopyImageOcrTextRequestedAsync(img);
        _canvas.CropImageRequested += OpenCropImageDialog;
        _canvas.RequestBeautifyHandwriting += targets => _ = OpenBeautifyHandwritingAsync(targets);
        _canvas.FreehandPenStrokeCompleted += OnFreehandPenStrokeCompleted;
        _canvas.ExternalOverlayHitTest = IsCanvasPointOverSiblingOverlay;
        _canvas.PasteRequested += () =>
        {
            if (_currentPage != null)
            {
                if (_widgetsLayer?.CanPasteWidgetFromClipboard() == true && _widgetsLayer.PasteWidgetFromClipboard(_lastCanvasClickWorld))
                {
                    return;
                }
                _canvas.PasteFromClipboard((bytes, name) => _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, name), plainTextOnly: false);
            }
        };
        _canvas.PreviewMouseDown += (_, e) =>
        {
            var pt = e.GetPosition(_canvas);
            if (_widgetsLayer?.HitTestPoint(_canvas, pt) != true)
            {
                _widgetsLayer?.ClearSelection();
                var (wx, wy) = _canvas.Camera.ScreenToWorld(pt.X, pt.Y);
                _lastCanvasClickWorld = new Point(wx, wy);
            }
        };
        CanvasHost.Children.Add(_canvas);

        _widgetsLayer = new CanvasWidgetsLayer
        {
            DefaultTodoWidth = _appSettings.DefaultTodoWidth,
            DefaultTodoHeight = _appSettings.DefaultTodoHeight,
            DefaultTodoContentScale = _appSettings.DefaultTodoContentScale,
            DefaultStopwatchWidth = _appSettings.DefaultStopwatchWidth,
            DefaultStopwatchHeight = _appSettings.DefaultStopwatchHeight,
            DefaultStopwatchContentScale = _appSettings.DefaultStopwatchContentScale,
            ResolveEmbeddedMediaPath = (assetId, fileName) => _repository.EnsureEmbeddedMediaCached(assetId, fileName, _currentPage?.Id)
        };
        _widgetsLayer.DocumentModified += OnCanvasDocumentModified;
        _widgetsLayer.TodoDefaultSizeChanged += (w, h, scale) =>
        {
            _appSettings.DefaultTodoWidth = w;
            _appSettings.DefaultTodoHeight = h;
            _appSettings.DefaultTodoContentScale = scale;
            _repository.SaveAppSettings(_appSettings);
        };
        _widgetsLayer.StopwatchDefaultSizeChanged += (w, h, scale) =>
        {
            _appSettings.DefaultStopwatchWidth = w;
            _appSettings.DefaultStopwatchHeight = h;
            _appSettings.DefaultStopwatchContentScale = scale;
            _repository.SaveAppSettings(_appSettings);
        };
        WidgetsHost.Children.Add(_widgetsLayer);

        // Allow dropping PDF, image, .one/.onepkg, and .notes files directly onto the window
        AllowDrop = true;
        PreviewDragOver += MainWindow_PreviewDragOver;
        PreviewDrop += MainWindow_PreviewDrop;

        TxtSearchPages.GotKeyboardFocus += (_, _) => _canvas.RestorePointerCursorIfHidden();
        PreviewMouseMove += (_, e) =>
        {
            if (e.StylusDevice == null)
            {
                _canvas.RestorePointerCursorIfHidden();
            }
        };

        // Focus, position caret, and invoke Windows touch keyboard when tapping Page Title or Search with touch or pen
        TxtPageTitle.PreviewTouchDown += (_, e) =>
            FocusPageTitleAtPoint(e.GetTouchPoint(TxtPageTitle).Position, showTouchKeyboard: true);
        TxtPageTitle.PreviewStylusDown += (_, e) =>
            FocusPageTitleAtPoint(e.GetPosition(TxtPageTitle), showTouchKeyboard: true);
        TxtSearchPages.PreviewTouchDown += (_, _) =>
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);
        TxtSearchPages.PreviewStylusDown += (_, _) =>
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);

        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WindowMessageHook);
            }
            Program.StartUiHangWatchdog(Dispatcher);
        };

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            if (_canvas.IsActivelyInteracting)
            {
                return;
            }
            _autoSaveTimer.Stop();
            SaveCurrentPageNow(commitTextEdit: false);
        };

        // Split debounce: 0 ms for >= 3 chars (instant FTS5 trigram), 55 ms for 1-2 chars
        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            LaunchSearchFromUi(TxtSearchPages.Text?.Trim() ?? string.Empty);
        };

        _searchResultsRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _searchResultsRefreshTimer.Tick += (_, _) =>
        {
            _searchResultsRefreshTimer.Stop();
            if (_searchScope != SearchScope.Page && !string.IsNullOrWhiteSpace(TxtSearchPages.Text))
            {
                RebuildPagesList();
            }
        };

        // Live incremental handwriting transcription ~1.2s after pen-up (coalesced latest-state-wins per PageId)
        _liveInkIndexTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _liveInkIndexTimer.Tick += (_, _) =>
        {
            if (_canvas.IsActivelyInteracting) return;
            _liveInkIndexTimer.Stop();
            QueueLiveInkIndexForCurrentPage();
        };

        _syncPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _syncPollTimer.Tick += (_, _) => _ = PollMultiUserSyncAsync();
        _syncPollTimer.Start();

        _autoBeautifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _autoBeautifyTimer.Tick += (_, _) => _ = RunAutoBeautifyBatchAsync(null);

        App.RegisterEmergencyFlush(() => EmergencyFlushOnExitOrCrash(isCrash: true));

        PanePages.Focusable = true;
        PanePages.FocusVisualStyle = null;
        StateChanged += OnWindowStateChanged;
        UpdateSelectionToolButtonVisual();
        UpdateLineStyleButtonVisual();
        UpdateShapesButtonVisual();
        InitFormatBackgroundButtonVisual();
        InitSettingsButtonVisual();
        InitRibbonActionIcons();
        InitPageListHeaderVisuals();
        LoadDrawingToolGallery();
        ApplyNavigationLayout();
        ApplyLocalization();

        App.ExternalNotesFileReceived += OnExternalNotesFileReceived;
        App.ActivateWindowRequested += BringExistingWindowToFront;
        App.ExternalSyncRequested += OnExternalMcpSyncRequested;
        ContentRendered += (_, _) =>
        {
            App.CloseStartupSplash();
            if (_appSettings.AutoCheckUpdatesOnStartup &&
                !string.IsNullOrWhiteSpace(_appSettings.GitHubUpdateRepo))
            {
                _ = CheckForGitHubUpdatesAfterDelayAsync();
            }
        };
        Closing += (_, _) => EmergencyFlushOnExitOrCrash(isCrash: false);
        Closed += (_, _) => App.CloseStartupSplash(0);
        Loaded += (_, _) =>
        {
            foreach (var file in App.ConsumeStartupNotesFiles())
            {
                HandleExternalNotesFile(file, forceImportDialog: false);
            }
        };
    }

    internal async Task InitializeForStartupAsync(Action<double, string>? reportProgress = null)
    {
        await LoadInitialDataAsync(reportProgress);
    }

    private void BringExistingWindowToFront()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        bool wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = wasTopmost;
        Focus();
    }

    private void OnExternalMcpSyncRequested(string pageId)
    {
        if (_hasFlushedOnShutdown) return;
        try
        {
            if (string.IsNullOrWhiteSpace(pageId))
            {
                ReloadHierarchyAndSelect(_currentNotebook?.Id, _currentSection?.Id, _currentPage?.Id);
                TxtSaveStatus.Text = "Updated via MCP";
                return;
            }

            if (_currentPage != null &&
                string.Equals(_currentPage.Id, pageId, StringComparison.OrdinalIgnoreCase) &&
                !_canvas.IsActivelyInteracting)
            {
                double panX = _canvas.Camera.PanX;
                double panY = _canvas.Camera.PanY;
                double zoom = _canvas.Camera.Zoom;
                var updatedDoc = _repository.LoadPageDocument(_currentPage.Id);
                updatedDoc.CameraPanX = panX;
                updatedDoc.CameraPanY = panY;
                updatedDoc.CameraZoom = zoom;
                _canvas.LoadDocument(updatedDoc);
                _widgetsLayer.BindDocument(updatedDoc, _canvas.Camera);
                TxtSaveStatus.Text = "Updated via MCP";
            }
        }
        catch { }
    }

    private void OnExternalNotesFileReceived(string filePath)
    {
        BringExistingWindowToFront();
        HandleExternalNotesFile(filePath, forceImportDialog: false);
    }

    private void InitPageListHeaderVisuals()
    {
        var addPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        addPanel.Children.Add(new Border
        {
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = DrawingToolUiBuilder.CreateAddPageIcon(15)
        });
        var addTxt = new TextBlock
        {
            Text = AppLocalization.T("nav.add_page"),
            VerticalAlignment = VerticalAlignment.Center
        };
        addTxt.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        addPanel.Children.Add(addTxt);
        BtnAddPage.Content = addPanel;

        BtnSortPages.Content = DrawingToolUiBuilder.CreateSortPagesIcon(16);
        BtnSortPages.Style = (Style)FindResource(_pageSortMode != PageSortMode.None
            ? "ActiveRibbonToolButtonStyle"
            : "RibbonToolButtonStyle");
    }

    private void InitSettingsButtonVisual()
    {
        static StackPanel BuildSettingsLabel()
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(new Border
            {
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = SettingsPageView.CreateGearIcon(15)
            });
            panel.Children.Add(new TextBlock
            {
                Text = AppLocalization.T("nav.settings"),
                VerticalAlignment = VerticalAlignment.Center
            });
            return panel;
        }

        BtnSettings.Content = BuildSettingsLabel();
        BtnPagesSettings.Content = BuildSettingsLabel();
    }

    private void ApplyLocalization()
    {
        // Menu tabs
        TabHome.Content = AppLocalization.T("tab.home");
        TabInsert.Content = AppLocalization.T("tab.insert");
        TabDraw.Content = AppLocalization.T("tab.draw");
        TabView.Content = AppLocalization.T("tab.view");
        TabText.Content = AppLocalization.T("tab.text");

        // Search scope & placeholder
        BtnScopePage.Content = AppLocalization.T("search.page");
        BtnScopeSection.Content = AppLocalization.T("search.section");
        BtnScopeNotebook.Content = AppLocalization.T("search.notebook");
        TxtSearchPlaceholder.Text = _searchScope switch
        {
            SearchScope.Section => AppLocalization.T("search.placeholder.section"),
            SearchScope.Notebook => AppLocalization.T("search.placeholder.notebook"),
            _ => AppLocalization.T("search.placeholder.page")
        };

        // Draw ribbon
        BtnToolPan.Content = AppLocalization.T("tool.pan");
        BtnToolSelectText.Content = AppLocalization.L("I Select Text");
        BtnToolText.Content = AppLocalization.T("tool.text");
        BtnFocusPdf.Content = AppLocalization.T("tool.focus_pdf");
        BtnInsertPdfQuick.Content = AppLocalization.T("tool.insert_pdf_quick");

        // Insert ribbon
        BtnInsertPdfTab.Content = AppLocalization.T("tool.insert_pdf");
        BtnInsertTextNote.Content = AppLocalization.T("tool.text_note");
        BtnInsertImage.Content = AppLocalization.T("tool.image");
        BtnInsertEquation.Content = AppLocalization.T("tool.equation");
        BtnInsertLink.Content = AppLocalization.T("tool.link");
        BtnInsertEmoji.Content = AppLocalization.T("tool.emoji");
        BtnInsertSnapshot.Content = AppLocalization.T("tool.snapshot");
        BtnInsertTodo.Content = AppLocalization.T("tool.todo");
        BtnInsertStopwatch.Content = AppLocalization.T("tool.stopwatch");
        BtnInsertPage.Content = AppLocalization.T("tool.add_page_short");
        BtnInsertSection.Content = AppLocalization.T("tool.add_section_short");
        BtnInsertNotebook.Content = AppLocalization.T("tool.add_notebook_short");

        // Home ribbon
        BtnHomeUndo.Content = AppLocalization.T("tool.undo");
        BtnHomeRedo.Content = AppLocalization.T("tool.redo");
        BtnHomeTypeText.Content = AppLocalization.T("tool.type_text");
        BtnHomePen.Content = AppLocalization.T("tool.pen");
        BtnHomeAddPage.Content = AppLocalization.T("tool.add_page");
        BtnHomeImport.Content = AppLocalization.T("tool.import");
        BtnHomeExport.Content = AppLocalization.T("tool.export");

        // View ribbon
        BtnViewFullPage.Content = AppLocalization.T("tool.full_page");
        BtnViewTogglePanes.Content = AppLocalization.T("tool.toggle_panes");
        BtnLayoutSwitcher.Content = AppLocalization.T("tool.layout");
        BtnViewFormatBg.Content = AppLocalization.T("tool.format_bg");
        BtnViewZoomIn.Content = AppLocalization.T("tool.zoom_in");
        BtnViewZoomOut.Content = AppLocalization.T("tool.zoom_out");
        BtnViewResetZoom.Content = AppLocalization.T("tool.reset_view");
        BtnViewFocusPdf.Content = AppLocalization.T("tool.focus_pdf");

        // Sidebar buttons
        BtnNavOpen.Content = AppLocalization.T("nav.open");
        BtnNavNew.Content = AppLocalization.T("nav.new");
        BtnNavNewSection.Content = AppLocalization.T("nav.new_section");
        BtnRestoreSidebar.Content = AppLocalization.T("nav.notebooks");

        InitSettingsButtonVisual();
        InitPageListHeaderVisuals();
        InitFormatBackgroundButtonVisual();
        UpdateSelectionToolButtonVisual();
        RebuildToolGallery();
        AppLocalization.TranslateVisualTree(this);

        if (_currentPage != null)
        {
            var localCreated = _currentPage.CreatedAtUtc.ToLocalTime();
            TxtPageDate.Text = localCreated.ToString("D", AppLocalization.CurrentCulture);
            TxtPageTime.Text = localCreated.ToString("HH:mm", AppLocalization.CurrentCulture);
        }

        if (!_hasUnsavedChanges)
        {
            TxtSaveStatus.Text = AppLocalization.T("status.saved");
        }

        _richTextFormatBar?.RefreshLocalization();
        _canvas?.RefreshLocalization();
        _widgetsLayer?.RefreshLocalization();
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsHost.Visibility == Visibility.Visible)
        {
            CloseSettingsView();
        }
        else
        {
            OpenSettingsView();
        }
    }

    private void OpenSettingsView()
    {
        SaveCurrentPageNow();
        ToolConfigPopup.IsOpen = false;
        AddToolPopup.IsOpen = false;

        if (_settingsView == null)
        {
            _settingsView = new SettingsPageView(
                _appSettings,
                onSettingsChanged: () =>
                {
                    _repository.SaveAppSettings(_appSettings);
                    _canvas.EnableScratchOutGesture = _appSettings.EnableScratchOutGesture;
                    _canvas.EnableHoldToShape = _appSettings.EnableHoldToShape;
                    _canvas.LockPanToSingleAxis = _appSettings.LockPanToSingleAxis;
                    if (!_appSettings.EnableHandwritingSearch)
                    {
                        _searchEngine.ClearInkCache();
                        _handwritingSearchService.ClearCache();
                    }
                    ApplyNavigationLayout();
                    RebuildNotebooksTree();
                    RebuildPagesList();
                    UpdateSelectionToolButtonVisual();
                    UpdateLineStyleButtonVisual();
                    UpdateShapesButtonVisual();
                    InitFormatBackgroundButtonVisual();
                    InitSettingsButtonVisual();
                    InitRibbonActionIcons();
                    InitPageListHeaderVisuals();
                    ApplyLocalization();
                    RefreshRibbonHighlights();
                    string activeQ = TxtSearchPages.Text?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(activeQ))
                    {
                        LaunchSearchFromUi(activeQ);
                    }
                },
                onApplyDefaultsToCurrentPage: () =>
                {
                    _canvas.SetBackground(_appSettings.DefaultBackground, _appSettings.DefaultBackgroundSpacing);
                    _canvas.SetBackgroundLineColor(_appSettings.DefaultBackgroundLineColorArgb);
                    _canvas.SetPagePaperColor(_appSettings.DefaultPagePaperColorArgb);
                    ApplyPagePaperTheme(_appSettings.DefaultPagePaperColorArgb);
                    SaveCurrentPageNow();
                    CloseSettingsView();
                },
                onClose: CloseSettingsView,
                openRgbaPicker: initialArgb =>
                {
                    var dlg = new RgbaColorPickerWindow(initialArgb) { Owner = this };
                    return dlg.ShowDialog() == true ? dlg.SelectedArgb : null;
                },
                getRecognizerStatus: () => _searchEngine.GetActiveRecognizerSummary(),
                getStyleProfileSummary: () => _tokenMeansBank.SummaryText,
                onResetStyleProfile: () =>
                {
                    _handwritingStyleProfile.Reset();
                    _handwritingStyleProfile.Save(_handwritingStyleProfilePath);
                    _tokenMeansBank.Reset();
                    _tokenMeansBank.Save(_tokenMeansBankPath);
                },
                onCheckForUpdates: () => CheckForGitHubUpdatesAsync(interactive: true));
            SettingsHost.Children.Add(_settingsView);
        }
        else
        {
            _settingsView.Rebuild();
        }

        SettingsHost.Visibility = Visibility.Visible;
        NoteWorkspacePanel.Visibility = Visibility.Collapsed;
    }

    private void CloseSettingsView()
    {
        SettingsHost.Visibility = Visibility.Collapsed;
        NoteWorkspacePanel.Visibility = Visibility.Visible;
    }

    private async Task CheckForGitHubUpdatesAfterDelayAsync()
    {
        try
        {
            await Task.Delay(2500);
            await CheckForGitHubUpdatesAsync(interactive: false);
        }
        catch { }
    }

    private async Task CheckForGitHubUpdatesAsync(bool interactive)
    {
        string repo = string.IsNullOrWhiteSpace(_appSettings.GitHubUpdateRepo)
            ? AppSettings.DefaultGitHubUpdateRepo
            : _appSettings.GitHubUpdateRepo.Trim();

        var check = await GitHubUpdateService.CheckLatestReleaseAsync(
            repo,
            _appSettings.LastDownloadedModelReleaseTag,
            hasLocalModel: GitHubUpdateService.EnableBeautifyHandwritingFeature && OnnxHandwritingDenoiser.IsAvailable);

        if (!check.Success)
        {
            if (interactive)
            {
                AppDialog.ShowInfo(
                    this,
                    "BetterNotes Updates",
                    check.ErrorMessage ?? "Could not reach GitHub Releases.");
            }
            return;
        }

        if (!check.HasAppUpdate)
        {
            if (interactive)
            {
                AppDialog.ShowInfo(
                    this,
                    "BetterNotes Updates",
                    $"You are already up to date!\n\nInstalled: {GitHubUpdateService.GetCurrentVersionDisplay()}\nLatest Release: {check.LatestTag}");
            }
            return;
        }

        var dlg = new BetterNotes.App.Dialogs.UpdateAvailableDialog(this, check);
        if (dlg.ShowDialog() == true &&
            dlg.ShouldInstallAndRestart &&
            !string.IsNullOrWhiteSpace(dlg.DownloadedExePath))
        {
            EmergencyFlushOnExitOrCrash(isCrash: false);
            if (dlg.DownloadedIsInstaller)
            {
                GitHubUpdateService.LaunchInstallerUpgrade(dlg.DownloadedExePath);
            }
            else
            {
                GitHubUpdateService.LaunchDownloadedExecutable(dlg.DownloadedExePath);
            }
            Close();
        }
    }

    private PageDocument CreateDefaultPageDocument(string pageId)
    {
        return new PageDocument
        {
            PageId = pageId,
            Background = _appSettings.DefaultBackground,
            BackgroundSpacing = _appSettings.DefaultBackgroundSpacing,
            BackgroundLineColorArgb = _appSettings.DefaultBackgroundLineColorArgb,
            PagePaperColorArgb = _appSettings.DefaultPagePaperColorArgb,
            PageLayout = _appSettings.DefaultPageLayout
        };
    }

    private void ApplyPagePaperTheme(uint paperArgb)
    {
        uint effective = paperArgb == 0 ? 0xFFFFFFFFu : paperArgb;
        var paperColor = Color.FromArgb(
            (byte)((effective >> 24) & 0xFF),
            (byte)((effective >> 16) & 0xFF),
            (byte)((effective >> 8) & 0xFF),
            (byte)(effective & 0xFF));

        var bgBrush = new SolidColorBrush(paperColor);
        NoteWorkspacePanel.Background = bgBrush;
        PageHeaderGrid.Background = null;

        bool darkPaper = ThemeManager.IsColorDark(effective);
        var titleFg = new SolidColorBrush(darkPaper ? Color.FromRgb(243, 244, 246) : Color.FromRgb(31, 41, 55));
        var mutedFg = new SolidColorBrush(darkPaper ? Color.FromRgb(156, 163, 175) : Color.FromRgb(107, 114, 128));
        var underlineBrush = new SolidColorBrush(darkPaper ? Color.FromRgb(75, 85, 99) : Color.FromRgb(209, 213, 219));

        TxtPageTitle.Foreground = titleFg;
        TxtPageTitle.CaretBrush = titleFg;
        TxtPageTitle.BorderBrush = underlineBrush;
        TxtPageDate.Foreground = mutedFg;
        TxtPageTime.Foreground = mutedFg;
    }

    private void InitFormatBackgroundButtonVisual()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new Border { Margin = new Thickness(0, 0, 6, 0), Child = DrawingToolUiBuilder.CreateFormatBackgroundIcon(16) });
        panel.Children.Add(new TextBlock { Text = AppLocalization.T("tool.format_bg"), VerticalAlignment = VerticalAlignment.Center });
        BtnFormatBackground.Content = panel;
    }

    private nint WindowMessageHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (SettingsHost.Visibility == Visibility.Visible)
        {
            return nint.Zero;
        }
        bool hasOpenPopup = ToolConfigPopup.IsOpen || AddToolPopup.IsOpen;

        const int WM_MOUSEHWHEEL = 0x020E;
        if (msg == WM_MOUSEHWHEEL && !hasOpenPopup)
        {
            int wheelDelta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (wheelDelta != 0 && _canvas.IsVisible && _canvas.ActualWidth > 0 && _canvas.ActualHeight > 0)
            {
                int sx = (short)(lParam.ToInt64() & 0xFFFF);
                int sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                try
                {
                    var pt = _canvas.PointFromScreen(new Point(sx, sy));
                    if (pt.X >= 0 && pt.Y >= 0 && pt.X <= _canvas.ActualWidth && pt.Y <= _canvas.ActualHeight)
                    {
                        _canvas.HandleHorizontalMouseWheel(wheelDelta);
                        handled = true;
                        return nint.Zero;
                    }
                }
                catch { }
            }
        }

        if (_canvas.TryHandleNativePointerMessage(msg, wParam, hasOpenPopup))
        {
            handled = true;
            return nint.Zero;
        }

        if (!hasOpenPopup && TryHandleNativePageListPointerMessage(msg, wParam))
        {
            handled = true;
            return nint.Zero;
        }

        // If the user taps a ribbon/toolbar button or Page Title with Pen/Touch (outside the canvas),
        // switch ActiveDevice appropriately and explicitly focus TxtPageTitle when tapped in Select/Pan/Text mode.
        if (msg == NativePointerInput.WM_POINTERDOWN)
        {
            uint pointerId = NativePointerInput.ExtractPointerId(wParam);
            if (NativePointerInput.GetPointerType(pointerId, out uint ptrType))
            {
                if (ptrType == NativePointerInput.PT_PEN)
                {
                    OnCanvasInputDeviceActivated(InputDeviceKind.Pen, null);
                }

                if ((ptrType == NativePointerInput.PT_PEN || ptrType == NativePointerInput.PT_TOUCH) &&
                    TxtPageTitle.Visibility == Visibility.Visible &&
                    NativePointerInput.GetPointerInfo(pointerId, out var ptrInfo))
                {
                    var dev = ptrType == NativePointerInput.PT_PEN ? InputDeviceKind.Pen : InputDeviceKind.Touch;
                    var devTool = _deviceToolState.GetSelection(dev).Tool;
                    if (devTool is CanvasTool.Select or CanvasTool.Pan or CanvasTool.Text || TxtPageTitle.IsKeyboardFocused)
                    {
                        try
                        {
                            var screenPt = new Point(ptrInfo.ptPixelLocation.X, ptrInfo.ptPixelLocation.Y);
                            var ptInTitle = TxtPageTitle.PointFromScreen(screenPt);
                            if (ptInTitle.X >= -6 && ptInTitle.Y >= -6 &&
                                ptInTitle.X <= TxtPageTitle.ActualWidth + 6 &&
                                ptInTitle.Y <= TxtPageTitle.ActualHeight + 6)
                            {
                                var capturedPt = ptInTitle;
                                Dispatcher.BeginInvoke(() => FocusPageTitleAtPoint(capturedPt, showTouchKeyboard: true), DispatcherPriority.Input);
                            }
                        }
                        catch { }
                    }
                }
            }
        }
        return nint.Zero;
    }

    /// <summary>
    /// Handles Touch and Pen long-press (~380 ms) page reordering, horizontal indent/outdent,
    /// and cross-section moves directly via native Win32 WM_POINTER messages so WPF ScrollViewer
    /// manipulation and Win32 OLE DoDragDrop can never hijack or break touch/pen dragging.
    /// </summary>
    private bool TryHandleNativePageListPointerMessage(int msg, nint wParam)
    {
        if (msg != NativePointerInput.WM_POINTERDOWN &&
            msg != NativePointerInput.WM_POINTERUPDATE &&
            msg != NativePointerInput.WM_POINTERUP &&
            msg != NativePointerInput.WM_POINTERCAPTURECHANGED &&
            msg != NativePointerInput.WM_POINTERLEAVE)
        {
            return false;
        }

        if (_touchPageDropTargets.Count == 0 || !PanePages.IsVisible)
        {
            return false;
        }

        uint pointerId = NativePointerInput.ExtractPointerId(wParam);
        if (!NativePointerInput.GetPointerType(pointerId, out uint ptrType) ||
            (ptrType != NativePointerInput.PT_TOUCH && ptrType != NativePointerInput.PT_PEN))
        {
            return false;
        }

        if (msg == NativePointerInput.WM_POINTERDOWN)
        {
            if (_activeNativePagePointerId.HasValue ||
                !NativePointerInput.GetPointerInfo(pointerId, out var ptrInfo))
            {
                return false;
            }

            Point winPos;
            try
            {
                winPos = PointFromScreen(new Point(ptrInfo.ptPixelLocation.X, ptrInfo.ptPixelLocation.Y));
            }
            catch
            {
                return false;
            }

            // Hit-test which page row in PagesListPanel was pressed
            TouchPageDropTarget? hitRow = null;
            foreach (var pt in _touchPageDropTargets)
            {
                if (!pt.RowHost.IsVisible || pt.RowHost.ActualHeight <= 0) continue;
                try
                {
                    var origin = pt.RowHost.TransformToAncestor(this).Transform(new Point(0, 0));
                    var rect = new Rect(origin, new Size(pt.RowHost.ActualWidth, pt.RowHost.ActualHeight));
                    if (rect.Contains(winPos))
                    {
                        // Ignore clicks on the left 22px expand/collapse chevron column
                        if (winPos.X - rect.Left < 24.0) return false;
                        hitRow = pt;
                        break;
                    }
                }
                catch { }
            }

            if (hitRow == null) return false;

            CancelNativePageLongPress();
            ClearNativePageDropVisuals();

            _activeNativePagePointerId = pointerId;
            _activeNativePageDragSource = hitRow;
            _pageDragStartPoint = winPos;
            _pageDragCandidate = hitRow.Page;
            _pageDragMode = PageDragMode.None;
            _pageDragIsStylusOrTouch = true;
            _pageLongPressArmed = false;
            _suppressNextPageClick = false;
            _pageLongPressBorder = hitRow.RowBorder;
            _pageLongPressRestoreBorderBrush = hitRow.NormalBorder;

            var accentBrush = (Brush)FindResource("OneNotePurple");
            var activeBrush = (Brush)FindResource("BgActiveDark");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_pageLongPressTimer != timer) return;
                _pageLongPressTimer = null;
                if (_activeNativePagePointerId == pointerId && _activeNativePageDragSource == hitRow)
                {
                    _pageLongPressArmed = true;
                    _suppressNextPageClick = true;
                    hitRow.RowBorder.BorderBrush = accentBrush;
                    hitRow.RowBorder.BorderThickness = new Thickness(1.8);
                    hitRow.RowBorder.Background = activeBrush;
                    ShowTransientStatus("Drag to move page · Release for menu");
                }
            };
            _pageLongPressTimer = timer;
            timer.Start();

            // Do NOT consume WM_POINTERDOWN yet so quick taps & quick touch scrolling still work natively
            return false;
        }

        if (_activeNativePagePointerId != pointerId || _activeNativePageDragSource == null)
        {
            return false;
        }

        var src = _activeNativePageDragSource;
        Point currentPos = _pageDragStartPoint;
        if (NativePointerInput.GetPointerInfo(pointerId, out var moveInfo))
        {
            try
            {
                currentPos = PointFromScreen(new Point(moveInfo.ptPixelLocation.X, moveInfo.ptPixelLocation.Y));
            }
            catch { }
        }

        if (msg == NativePointerInput.WM_POINTERUPDATE)
        {
            double dx = currentPos.X - _pageDragStartPoint.X;
            double dy = currentPos.Y - _pageDragStartPoint.Y;

            if (!_pageLongPressArmed)
            {
                if (Math.Abs(dx) > 14.0 || Math.Abs(dy) > 14.0)
                {
                    CancelNativePageLongPress();
                    _activeNativePagePointerId = null;
                    _activeNativePageDragSource = null;
                    _pageDragCandidate = null;
                    _pageDragIsStylusOrTouch = false;
                }
                return false;
            }

            UpdateNativePageDragVisuals(src, currentPos, dx, dy);
            return true; // Consume update so ScrollViewer never steals the armed drag!
        }

        if (msg == NativePointerInput.WM_POINTERUP || msg == NativePointerInput.WM_POINTERCAPTURECHANGED)
        {
            bool wasArmed = _pageLongPressArmed;
            FinishNativePageDrag(src, currentPos, cancelled: msg == NativePointerInput.WM_POINTERCAPTURECHANGED);
            return wasArmed;
        }

        return false;
    }

    private void ClearNativePageDropVisuals()
    {
        if (_activeTouchPageDrop != null)
        {
            _activeTouchPageDrop.TopLine.Visibility = Visibility.Collapsed;
            _activeTouchPageDrop.BottomLine.Visibility = Visibility.Collapsed;
            _activeTouchPageDrop = null;
        }
        if (_activeTouchSectionDrop != null)
        {
            _activeTouchSectionDrop.HighlightBorder.BorderBrush = _activeTouchSectionDrop.RestoreBorder;
            _activeTouchSectionDrop.HighlightBorder.BorderThickness = new Thickness(1);
            _activeTouchSectionDrop = null;
        }
    }

    private void CancelNativePageLongPress()
    {
        if (_pageLongPressTimer != null)
        {
            _pageLongPressTimer.Stop();
            _pageLongPressTimer = null;
        }
        if (_pageLongPressBorder != null)
        {
            _pageLongPressBorder.BorderThickness = new Thickness(1);
            if (_pageLongPressRestoreBorderBrush != null)
            {
                _pageLongPressBorder.BorderBrush = _pageLongPressRestoreBorderBrush;
            }
            _pageLongPressBorder = null;
            _pageLongPressRestoreBorderBrush = null;
        }
        _pageLongPressArmed = false;
    }

    private void UpdateNativePageDragVisuals(TouchPageDropTarget src, Point currentPos, double dx, double dy)
    {
        var accentBrush = (Brush)FindResource("OneNotePurple");

        // 1. Check if hovering over another Section (sidebar or top tabs)
        TouchSectionDropTarget? hoveredSection = null;
        foreach (var secTarget in _touchSectionDropTargets)
        {
            if (secTarget.Sec.Id == _currentSection?.Id || !secTarget.Host.IsVisible || secTarget.Host.ActualWidth <= 0) continue;
            try
            {
                var origin = secTarget.Host.TransformToAncestor(this).Transform(new Point(0, 0));
                var rect = new Rect(origin, new Size(secTarget.Host.ActualWidth, secTarget.Host.ActualHeight));
                if (rect.Contains(currentPos))
                {
                    hoveredSection = secTarget;
                    break;
                }
            }
            catch { }
        }

        if (hoveredSection != null)
        {
            _pageDragMode = PageDragMode.VerticalOrFolder;
            src.RowBorder.RenderTransform = null;
            src.RowBorder.Opacity = 0.5;
            if (_activeTouchPageDrop != null)
            {
                _activeTouchPageDrop.TopLine.Visibility = Visibility.Collapsed;
                _activeTouchPageDrop.BottomLine.Visibility = Visibility.Collapsed;
                _activeTouchPageDrop = null;
            }
            if (!ReferenceEquals(_activeTouchSectionDrop, hoveredSection))
            {
                if (_activeTouchSectionDrop != null)
                {
                    _activeTouchSectionDrop.HighlightBorder.BorderBrush = _activeTouchSectionDrop.RestoreBorder;
                    _activeTouchSectionDrop.HighlightBorder.BorderThickness = new Thickness(1);
                }
                _activeTouchSectionDrop = hoveredSection;
                hoveredSection.HighlightBorder.BorderBrush = accentBrush;
                hoveredSection.HighlightBorder.BorderThickness = new Thickness(1.8);
            }
            return;
        }
        else if (_activeTouchSectionDrop != null)
        {
            _activeTouchSectionDrop.HighlightBorder.BorderBrush = _activeTouchSectionDrop.RestoreBorder;
            _activeTouchSectionDrop.HighlightBorder.BorderThickness = new Thickness(1);
            _activeTouchSectionDrop = null;
        }

        if (_pageDragMode == PageDragMode.None)
        {
            if (Math.Abs(dx) < 8.0 && Math.Abs(dy) < 8.0) return;

            bool multiSelected = _selectedPageIds.Count > 1 && _selectedPageIds.Contains(src.Page.Id);
            bool horizontalDominant = !multiSelected && Math.Abs(dx) > Math.Abs(dy) * 1.25;
            bool canSlideHorizontally = src.AllowDragReorder && horizontalDominant && !(dx < 0 && src.Page.IndentLevel == 0);

            if (canSlideHorizontally)
            {
                _pageDragMode = PageDragMode.HorizontalIndent;
            }
            else
            {
                _pageDragMode = PageDragMode.VerticalOrFolder;
                src.RowBorder.Opacity = 0.5;
            }
        }

        if (_pageDragMode == PageDragMode.HorizontalIndent && _currentSection != null)
        {
            if (Math.Abs(dy) > 22.0)
            {
                src.RowBorder.RenderTransform = null;
                _pageDragMode = PageDragMode.VerticalOrFolder;
                src.RowBorder.Opacity = 0.5;
            }
            else
            {
                int idx = _currentSection.Pages.FindIndex(p => p.Id == src.Page.Id);
                bool canIndentRight = idx > 0 && src.Page.IndentLevel < PageHierarchyService.GetMaxAllowedIndentAfter(_currentSection.Pages, idx - 1);
                bool canOutdentLeft = src.Page.IndentLevel > 0;

                double clampedSlide = 0;
                if (dx > 0 && canIndentRight) clampedSlide = Math.Min(dx, 24.0);
                else if (dx < 0 && canOutdentLeft) clampedSlide = Math.Max(dx, -24.0);

                src.RowBorder.RenderTransform = new TranslateTransform(clampedSlide, 0);
                src.RowBorder.BorderBrush = Math.Abs(clampedSlide) >= 16.0 ? accentBrush : src.NormalBorder;
                return;
            }
        }

        if (_pageDragMode == PageDragMode.VerticalOrFolder && src.AllowDragReorder)
        {
            // Auto-scroll PagesListPanel ScrollViewer when near top or bottom edge
            if (VisualTreeHelper.GetParent(PagesListPanel) is ScrollViewer sv)
            {
                try
                {
                    var svOrigin = sv.TransformToAncestor(this).Transform(new Point(0, 0));
                    double localY = currentPos.Y - svOrigin.Y;
                    if (localY < 28.0 && sv.VerticalOffset > 0)
                    {
                        sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - 14.0));
                    }
                    else if (localY > sv.ActualHeight - 28.0 && sv.VerticalOffset < sv.ScrollableHeight)
                    {
                        sv.ScrollToVerticalOffset(Math.Min(sv.ScrollableHeight, sv.VerticalOffset + 14.0));
                    }
                }
                catch { }
            }

            // Hit-test target page row
            TouchPageDropTarget? hit = null;
            bool insertBefore = true;
            foreach (var pt in _touchPageDropTargets)
            {
                if (pt.Page.Id == src.Page.Id || !pt.RowHost.IsVisible || pt.RowHost.ActualHeight <= 0) continue;
                try
                {
                    var rOrigin = pt.RowHost.TransformToAncestor(this).Transform(new Point(0, 0));
                    var rect = new Rect(rOrigin, new Size(pt.RowHost.ActualWidth, pt.RowHost.ActualHeight));
                    if (currentPos.X >= rect.Left - 24 && currentPos.X <= rect.Right + 24 &&
                        currentPos.Y >= rect.Top && currentPos.Y <= rect.Bottom)
                    {
                        hit = pt;
                        insertBefore = (currentPos.Y - rect.Top) < (rect.Height * 0.5);
                        break;
                    }
                }
                catch { }
            }

            if (_activeTouchPageDrop != null && !ReferenceEquals(_activeTouchPageDrop, hit))
            {
                _activeTouchPageDrop.TopLine.Visibility = Visibility.Collapsed;
                _activeTouchPageDrop.BottomLine.Visibility = Visibility.Collapsed;
            }
            _activeTouchPageDrop = hit;
            _activeTouchPageInsertBefore = insertBefore;
            if (hit != null)
            {
                hit.TopLine.Visibility = insertBefore ? Visibility.Visible : Visibility.Collapsed;
                hit.BottomLine.Visibility = insertBefore ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }

    private void FinishNativePageDrag(TouchPageDropTarget src, Point endPos, bool cancelled)
    {
        bool wasArmed = _pageLongPressArmed;
        var mode = _pageDragMode;
        var secDrop = _activeTouchSectionDrop;
        var pageDrop = _activeTouchPageDrop;
        bool insertBefore = _activeTouchPageInsertBefore;

        _activeNativePagePointerId = null;
        _activeNativePageDragSource = null;
        CancelNativePageLongPress();
        ClearNativePageDropVisuals();

        src.RowBorder.RenderTransform = null;
        src.RowBorder.Opacity = src.IsCutPending ? 0.5 : 1.0;
        src.RowBorder.BorderBrush = src.NormalBorder;
        src.RowBorder.BorderThickness = new Thickness(1);

        _pageDragMode = PageDragMode.None;
        _pageDragCandidate = null;
        _pageDragIsStylusOrTouch = false;

        if (cancelled || (!wasArmed && mode == PageDragMode.None))
        {
            return;
        }

        _suppressNextPageClick = true;

        if (secDrop != null && _currentSection != null && secDrop.Sec.Id != _currentSection.Id)
        {
            var moving = (_selectedPageIds.Count > 1 && _selectedPageIds.Contains(src.Page.Id))
                ? GetSelectedPagesInSectionOrder(src.Page)
                : [src.Page];
            _ = MovePagesToSectionAsync(moving, secDrop.Nb, secDrop.Sec);
            return;
        }

        if (mode == PageDragMode.HorizontalIndent && _currentSection != null)
        {
            double dx = endPos.X - _pageDragStartPoint.X;
            int idx = _currentSection.Pages.FindIndex(p => p.Id == src.Page.Id);
            bool changed = false;
            if (dx >= 16.0)
            {
                changed = PageHierarchyService.TryIndentRight(_currentSection.Pages, idx);
            }
            else if (dx <= -16.0)
            {
                changed = PageHierarchyService.TryOutdentLeft(_currentSection.Pages, idx);
            }
            if (changed)
            {
                _repository.SaveSectionPageOrder(_currentSection.Pages);
                RebuildPagesList();
            }
            return;
        }

        if (mode == PageDragMode.VerticalOrFolder && pageDrop != null && _currentSection != null && src.DisplayPages != null)
        {
            int dropIndent = PageHierarchyService.ComputeVerticalDropIndent(src.DisplayPages, pageDrop.DisplayIndex, insertBefore);
            if (PageHierarchyService.TryMoveSubtree(_currentSection.Pages, src.Page.Id, pageDrop.Page.Id, insertBefore, dropIndent))
            {
                _repository.SaveSectionPageOrder(_currentSection.Pages);
                RebuildPagesList();
            }
            return;
        }

        // Long-pressed without dragging -> open the page's context menu!
        if (wasArmed && mode == PageDragMode.None && secDrop == null && pageDrop == null)
        {
            OpenPageRowContextMenu(src.RowBorder, src.Page, _currentNotebook, _currentSection, isSearchRow: false);
        }
    }

    private void OpenPageRowContextMenu(Border rowBorder, NotePage page, Notebook? nb, Section? sec, bool isSearchRow)
    {
        var ctx = rowBorder.ContextMenu ?? new ContextMenu();
        rowBorder.ContextMenu = ctx;
        PopulatePageRowContextMenu(ctx, page, nb, sec, isSearchRow);
        ctx.PlacementTarget = rowBorder;
        ctx.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ctx.IsOpen = true;
    }

    private void FocusPageTitleAtPoint(Point ptInTitle, bool showTouchKeyboard = true)
    {
        if (TxtPageTitle.Visibility != Visibility.Visible || _currentPage == null) return;
        _canvas.CommitActiveTextEdit();
        bool wasFocused = TxtPageTitle.IsKeyboardFocused;
        if (!wasFocused)
        {
            TxtPageTitle.Focus();
            Keyboard.Focus(TxtPageTitle);
        }

        if (!wasFocused)
        {
            if (string.Equals(TxtPageTitle.Text, "Untitled page", StringComparison.OrdinalIgnoreCase))
            {
                TxtPageTitle.SelectAll();
            }
            else
            {
                int charIdx = TxtPageTitle.GetCharacterIndexFromPoint(ptInTitle, snapToText: true);
                TxtPageTitle.CaretIndex = charIdx >= 0 ? charIdx : TxtPageTitle.Text.Length;
            }
        }

        if (showTouchKeyboard)
        {
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);
        }
    }

    // ==================== DYNAMIC ONENOTE PEN / MARKER / ERASER GALLERY ====================

    private void LoadDrawingToolGallery()
    {
        _penCustomColors = _repository.LoadPenCustomColors();
        _markerCustomColors = _repository.LoadMarkerCustomColors();
        _drawingTools = _repository.LoadOrCreateDefaultDrawingTools();
        var defaultPen = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Pen) ?? _drawingTools.FirstOrDefault();
        // Restore saved Eraser preset size & mode immediately on startup (even before switching to Eraser,
        // so the stylus hardware eraser button also uses the persisted size right away!)
        var savedEraser = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Eraser);
        if (savedEraser != null)
        {
            _canvas.EraserRadiusPx = savedEraser.Thickness;
            _canvas.EraserMode = savedEraser.EraserMode;
        }
        // Always initialize per-device defaults fresh on every app launch:
        // Pen -> first Pen preset, Mouse -> Select, Touch -> Pan
        _deviceToolState.ResetToDefaults(defaultPen?.Id);
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void OnCanvasInputDeviceActivated(InputDeviceKind device, CanvasTool? temporaryOverride)
    {
        bool deviceChanged = _deviceToolState.SwitchActiveDevice(device);
        bool overrideChanged = _temporaryRibbonToolOverride != temporaryOverride;
        _temporaryRibbonToolOverride = temporaryOverride;

        // Always sync the canvas to this device's remembered tool/preset before the gesture runs
        ApplyActiveDeviceSelectionToCanvas();

        if (deviceChanged || overrideChanged)
        {
            RefreshRibbonHighlights();
        }
    }

    private DrawingToolPreset? GetActiveDevicePreset()
    {
        var sel = _deviceToolState.ActiveSelection;
        if (sel.PresetId == null) return null;
        return _drawingTools.FirstOrDefault(t => t.Id == sel.PresetId);
    }

    private void ApplyActiveDeviceSelectionToCanvas()
    {
        if (_isSnapshotArmed)
        {
            _canvas.CancelShapeDrag();
            _canvas.CurrentTool = CanvasTool.Snapshot;
            return;
        }

        var sel = _deviceToolState.ActiveSelection;
        if (sel.Tool != CanvasTool.Shape)
        {
            _canvas.CancelShapeDrag();
        }
        _canvas.SelectionMode = sel.SelectionMode;
        if (sel.Tool is CanvasTool.Pen or CanvasTool.Highlighter or CanvasTool.Eraser)
        {
            var preset = GetActiveDevicePreset() ?? _drawingTools.FirstOrDefault();
            if (preset != null)
            {
                if (preset.Kind is DrawingToolKind.Pen or DrawingToolKind.Highlighter)
                {
                    _lastShapeInkPresetId = preset.Id;
                }
                _canvas.ApplyToolPreset(preset);
                return;
            }
        }

        if (sel.Tool == CanvasTool.Shape)
        {
            var inkPreset = ResolveShapeInkPreset(sel.PresetId);
            if (inkPreset != null)
            {
                _canvas.ApplyShapeDrawingPreset(inkPreset);
            }
        }

        _canvas.CurrentTool = sel.Tool;
    }

    private DrawingToolPreset? ResolveShapeInkPreset(string? preferredPresetId)
    {
        if (!string.IsNullOrEmpty(preferredPresetId))
        {
            var p = _drawingTools.FirstOrDefault(t =>
                t.Id == preferredPresetId && t.Kind is DrawingToolKind.Pen or DrawingToolKind.Highlighter);
            if (p != null) return p;
        }
        if (!string.IsNullOrEmpty(_lastShapeInkPresetId))
        {
            var p = _drawingTools.FirstOrDefault(t =>
                t.Id == _lastShapeInkPresetId && t.Kind is DrawingToolKind.Pen or DrawingToolKind.Highlighter);
            if (p != null) return p;
        }
        return _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Pen)
            ?? _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Highlighter);
    }

    private void ApplyActiveDeviceSelectionToCanvasAndRibbon()
    {
        ApplyActiveDeviceSelectionToCanvas();
        RefreshRibbonHighlights();
    }

    private void RefreshRibbonHighlights()
    {
        UpdateSelectionToolButtonVisual();
        UpdateNonGalleryToolHighlights();
        RebuildToolGallery();
        UpdateTextFormatBarVisibility();
    }

    private void OnCanvasTextEditingStateChanged(bool isEditing)
    {
        SyncTextRibbonTabVisibility(switchToTextTab: isEditing);
    }

    private void OnCanvasSelectionChanged()
    {
        SyncTextRibbonTabVisibility(switchToTextTab: _canvas.HasSelectedTextOrEquation);
    }

    private void SyncTextRibbonTabVisibility(bool switchToTextTab)
    {
        bool shouldShow = _canvas.IsEditingText || _canvas.HasSelectedTextOrEquation;
        if (shouldShow)
        {
            if (TabText.Visibility != Visibility.Visible && _activeRibbonTab != "Text")
            {
                _tabBeforeTextEdit = _activeRibbonTab;
            }
            TabText.Visibility = Visibility.Visible;
            if (switchToTextTab)
            {
                SwitchRibbonTab("Text");
            }
            _richTextFormatBar.UpdateFromState(_canvas.GetActiveTextFormatState());
        }
        else
        {
            TabText.Visibility = Visibility.Collapsed;
            if (_activeRibbonTab == "Text")
            {
                SwitchRibbonTab(_tabBeforeTextEdit);
            }
        }
    }

    private void UpdateTextFormatBarVisibility()
    {
        SyncTextRibbonTabVisibility(switchToTextTab: false);
    }

    private List<uint> GetCustomPaletteList(bool isMarker) => isMarker ? _markerCustomColors : _penCustomColors;

    private void SaveCustomPaletteList(bool isMarker)
    {
        if (isMarker) _repository.SaveMarkerCustomColors(_markerCustomColors);
        else _repository.SavePenCustomColors(_penCustomColors);
    }

    private void AddCustomPaletteColor(uint argb, bool isMarker)
    {
        byte alpha = (byte)((argb >> 24) & 0xFF);
        // Pen palette stores ONLY opaque colours; Marker palette stores ONLY transparent colours
        // (the user can still apply any transparency to the active tool).
        if (!isMarker && alpha < 0xFF) return;
        if (isMarker && alpha == 0xFF) return;

        if (!isMarker && (argb == DrawingToolUiBuilder.PaletteWhiteArgb || argb == DrawingToolUiBuilder.PaletteBlackArgb))
        {
            return;
        }

        var list = GetCustomPaletteList(isMarker);
        list.Remove(argb);
        list.Insert(0, argb);
        if (list.Count > 12)
        {
            list.RemoveRange(12, list.Count - 12);
        }
        SaveCustomPaletteList(isMarker);
    }

    private void ReplaceCustomPaletteColor(uint oldArgb, uint newArgb, bool isMarker)
    {
        var list = GetCustomPaletteList(isMarker);
        byte alpha = (byte)((newArgb >> 24) & 0xFF);
        bool allowedInList = isMarker ? alpha < 0xFF : alpha == 0xFF;

        if (!allowedInList || (!isMarker && (newArgb == DrawingToolUiBuilder.PaletteWhiteArgb || newArgb == DrawingToolUiBuilder.PaletteBlackArgb)))
        {
            list.Remove(oldArgb);
            SaveCustomPaletteList(isMarker);
            return;
        }

        int idx = list.IndexOf(oldArgb);
        if (idx >= 0)
        {
            list[idx] = newArgb;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (i != idx && list[i] == newArgb)
                {
                    list.RemoveAt(i);
                }
            }
        }
        else
        {
            list.Remove(newArgb);
            list.Insert(0, newArgb);
            if (list.Count > 12)
            {
                list.RemoveRange(12, list.Count - 12);
            }
        }

        SaveCustomPaletteList(isMarker);
    }

    private void RemoveCustomPaletteColor(uint argb, bool isMarker)
    {
        var list = GetCustomPaletteList(isMarker);
        if (list.Remove(argb))
        {
            SaveCustomPaletteList(isMarker);
        }
    }

    private void RebuildToolGallery()
    {
        PenGalleryPanel.Children.Clear();
        _toolButtonsById.Clear();

        var activeSelection = _deviceToolState.ActiveSelection;
        var displayedTool = _temporaryRibbonToolOverride ?? activeSelection.Tool;
        bool isGalleryToolActive = displayedTool is CanvasTool.Pen or CanvasTool.Highlighter or CanvasTool.Eraser or CanvasTool.Shape;
        string? activePresetId = _temporaryRibbonToolOverride == null ? activeSelection.PresetId : null;
        var activeStyle = (Style)FindResource("ActivePenSlotButtonStyle");
        var normalStyle = (Style)FindResource("PenSlotButtonStyle");
        var dropIndicatorBrush = new SolidColorBrush(Color.FromRgb(167, 139, 250));

        foreach (var preset in _drawingTools)
        {
            bool isSelected = isGalleryToolActive && activePresetId == preset.Id;
            var btn = new Button
            {
                Style = isSelected ? activeStyle : normalStyle,
                Content = DrawingToolUiBuilder.BuildSlotIcon(preset, isSelected),
                ToolTip = BuildToolTooltip(preset),
                AllowDrop = true
            };

            // Wrapper border shows crisp purple left/right insertion line during drag-and-drop
            var slotWrapper = new Border
            {
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(1, 0, 1, 0),
                AllowDrop = true,
                Child = btn
            };

            var captured = preset;

            btn.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _toolDragStartPoint = e.GetPosition(this);
                _toolDragCandidate = captured;
                _isDraggingTool = false;
            };

            btn.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _toolDragCandidate?.Id != captured.Id || _isDraggingTool)
                {
                    return;
                }

                var currentPos = e.GetPosition(this);
                double dx = Math.Abs(currentPos.X - _toolDragStartPoint.X);
                double dy = Math.Abs(currentPos.Y - _toolDragStartPoint.Y);
                if (dx > 14.0 && dx > dy)
                {
                    _isDraggingTool = true;
                    ToolConfigPopup.IsOpen = false;
                    AddToolPopup.IsOpen = false;
                    btn.Opacity = 0.45;
                    try
                    {
                        var data = new DataObject("BetterNotesToolId", captured.Id);
                        DragDrop.DoDragDrop(btn, data, DragDropEffects.Move);
                    }
                    finally
                    {
                        btn.Opacity = 1.0;
                        _isDraggingTool = false;
                        _toolDragCandidate = null;
                    }
                }
            };

            btn.PreviewMouseLeftButtonUp += (_, _) =>
            {
                _toolDragCandidate = null;
            };

            void HandleDragOver(object _, DragEventArgs e)
            {
                if (!e.Data.GetDataPresent("BetterNotesToolId"))
                {
                    e.Effects = DragDropEffects.None;
                    return;
                }

                string? draggedId = e.Data.GetData("BetterNotesToolId") as string;
                if (string.IsNullOrEmpty(draggedId) || draggedId == captured.Id)
                {
                    slotWrapper.BorderBrush = Brushes.Transparent;
                    slotWrapper.BorderThickness = new Thickness(0);
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }

                var localPos = e.GetPosition(slotWrapper);
                bool insertBefore = localPos.X < (slotWrapper.ActualWidth * 0.5);
                slotWrapper.BorderBrush = dropIndicatorBrush;
                slotWrapper.BorderThickness = insertBefore ? new Thickness(2, 0, 0, 0) : new Thickness(0, 0, 2, 0);
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }

            void HandleDragLeave(object _, DragEventArgs e)
            {
                slotWrapper.BorderBrush = Brushes.Transparent;
                slotWrapper.BorderThickness = new Thickness(0);
            }

            void HandleDrop(object _, DragEventArgs e)
            {
                slotWrapper.BorderBrush = Brushes.Transparent;
                slotWrapper.BorderThickness = new Thickness(0);

                if (!e.Data.GetDataPresent("BetterNotesToolId")) return;
                if (e.Data.GetData("BetterNotesToolId") is not string draggedId || draggedId == captured.Id) return;

                var localPos = e.GetPosition(slotWrapper);
                bool insertBefore = localPos.X < (slotWrapper.ActualWidth * 0.5);
                ReorderDrawingTool(draggedId, captured.Id, insertBefore);
                e.Handled = true;
            }

            slotWrapper.DragOver += HandleDragOver;
            slotWrapper.DragLeave += HandleDragLeave;
            slotWrapper.Drop += HandleDrop;

            btn.Click += (_, _) =>
            {
                if (_isDraggingTool) return;
                var sel = _deviceToolState.ActiveSelection;
                bool alreadySelected = _temporaryRibbonToolOverride == null
                                       && (sel.Tool is CanvasTool.Pen or CanvasTool.Highlighter or CanvasTool.Eraser)
                                       && sel.PresetId == captured.Id;
                if (alreadySelected)
                {
                    OpenToolConfigPopup(captured, btn);
                }
                else
                {
                    SelectDrawingToolPreset(captured, openPopup: false);
                }
            };

            btn.MouseRightButtonUp += (_, e) =>
            {
                SelectDrawingToolPreset(captured, openPopup: true);
                e.Handled = true;
            };

            _toolButtonsById[preset.Id] = btn;
            PenGalleryPanel.Children.Add(slotWrapper);
        }
    }

    private void ReorderDrawingTool(string draggedId, string targetId, bool insertBefore)
    {
        int fromIdx = _drawingTools.FindIndex(t => t.Id == draggedId);
        int targetIdx = _drawingTools.FindIndex(t => t.Id == targetId);
        if (fromIdx < 0 || targetIdx < 0 || fromIdx == targetIdx) return;

        var item = _drawingTools[fromIdx];
        _drawingTools.RemoveAt(fromIdx);

        int insertIdx = _drawingTools.FindIndex(t => t.Id == targetId);
        if (!insertBefore) insertIdx++;
        insertIdx = Math.Clamp(insertIdx, 0, _drawingTools.Count);

        _drawingTools.Insert(insertIdx, item);
        _repository.SaveAllDrawingTools(_drawingTools);
        RebuildToolGallery();
    }

    private static string BuildToolTooltip(DrawingToolPreset preset)
    {
        return preset.Kind switch
        {
            DrawingToolKind.Pen => $"{AppLocalization.L("Pen")} ({preset.Thickness:0.#} px, #{preset.ColorArgb:X8})",
            DrawingToolKind.Highlighter => $"{AppLocalization.L("Marker / Highlighter")} ({preset.Thickness:0.#} px, #{preset.ColorArgb:X8})",
            DrawingToolKind.Eraser => $"{AppLocalization.L(preset.EraserMode == EraserMode.Point ? "Point Eraser" : "Stroke Eraser")} ({preset.Thickness:0.#} px)",
            _ => AppLocalization.L("Pen")
        };
    }

    private void SelectDrawingToolPreset(DrawingToolPreset preset, bool openPopup)
    {
        _isSnapshotArmed = false;
        _canvas.CommitActiveTextEdit();
        _temporaryRibbonToolOverride = null;
        var canvasTool = preset.Kind switch
        {
            DrawingToolKind.Highlighter => CanvasTool.Highlighter,
            DrawingToolKind.Eraser => CanvasTool.Eraser,
            _ => CanvasTool.Pen
        };
        if (preset.Kind is DrawingToolKind.Pen or DrawingToolKind.Highlighter)
        {
            _lastShapeInkPresetId = preset.Id;
        }
        _deviceToolState.SetToolForActiveDevice(canvasTool, preset.Id);
        ApplyActiveDeviceSelectionToCanvasAndRibbon();

        if (openPopup && _toolButtonsById.TryGetValue(preset.Id, out var anchorBtn))
        {
            OpenToolConfigPopup(preset, anchorBtn);
        }
    }

    private void OpenToolConfigPopup(DrawingToolPreset preset, UIElement anchor)
    {
        bool isMarker = preset.Kind == DrawingToolKind.Highlighter;
        var paletteList = GetCustomPaletteList(isMarker);

        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildToolConfigPopup(
            preset,
            paletteList,
            canDelete: _drawingTools.Count > 1,
            onChanged: () =>
            {
                _canvas.ApplyToolPreset(preset);
                _repository.SaveAllDrawingTools(_drawingTools);
                if (_toolButtonsById.TryGetValue(preset.Id, out var btn))
                {
                    btn.Content = DrawingToolUiBuilder.BuildSlotIcon(preset, isActive: true);
                    btn.ToolTip = BuildToolTooltip(preset);
                }
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    byte alpha = isMarker
                        ? (preset.Alpha < 255 ? preset.Alpha : (byte)0x80)
                        : (byte)0xFF;
                    uint argb = DrawingToolPreset.MakeArgb(alpha, col.R, col.G, col.B);
                    preset.ColorArgb = argb;
                    AddCustomPaletteColor(argb, isMarker);
                    _repository.SaveAllDrawingTools(_drawingTools);
                    SelectDrawingToolPreset(preset, openPopup: true);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint initialArgb = isMarker && preset.Alpha == 255
                    ? (0x80000000u | (preset.ColorArgb & 0x00FFFFFFu))
                    : preset.ColorArgb;
                var dlg = new RgbaColorPickerWindow(initialArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = dlg.SelectedArgb;
                    preset.ColorArgb = argb;
                    AddCustomPaletteColor(argb, isMarker);
                    _repository.SaveAllDrawingTools(_drawingTools);
                    SelectDrawingToolPreset(preset, openPopup: true);
                }
            },
            onDelete: () =>
            {
                ToolConfigPopup.IsOpen = false;
                if (_drawingTools.Count <= 1) return;
                int idx = _drawingTools.IndexOf(preset);
                _drawingTools.Remove(preset);
                _repository.SaveAllDrawingTools(_drawingTools);
                var fallback = _drawingTools[Math.Clamp(idx, 0, _drawingTools.Count - 1)];
                _deviceToolState.HandlePresetDeleted(preset.Id, fallback);
                ApplyActiveDeviceSelectionToCanvasAndRibbon();
            },
            onEditCustomColor: oldArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(oldArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint newArgb = dlg.SelectedArgb;
                    ReplaceCustomPaletteColor(oldArgb, newArgb, isMarker);
                    if (preset.ColorArgb == oldArgb)
                    {
                        preset.ColorArgb = newArgb;
                        _repository.SaveAllDrawingTools(_drawingTools);
                    }
                    SelectDrawingToolPreset(preset, openPopup: true);
                }
                else
                {
                    OpenToolConfigPopup(preset, anchor);
                }
            },
            onDeleteCustomColor: targetArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                RemoveCustomPaletteColor(targetArgb, isMarker);
                OpenToolConfigPopup(preset, anchor);
            },
            eraseAllLayers: _appSettings.EraseAllLayers,
            onEraseAllLayersChanged: allLayers =>
            {
                _appSettings.EraseAllLayers = allLayers;
                _canvas.EraseAllLayers = allLayers;
                _repository.SaveAppSettings(_appSettings);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void BtnAddTool_Click(object sender, RoutedEventArgs e)
    {
        ToolConfigPopup.IsOpen = false;
        AddToolPopup.PlacementTarget = BtnAddTool;
        AddToolPopup.Child = DrawingToolUiBuilder.BuildAddToolMenuPopup(kind =>
        {
            AddToolPopup.IsOpen = false;
            var created = kind switch
            {
                DrawingToolKind.Pen => new DrawingToolPreset
                {
                    Kind = DrawingToolKind.Pen,
                    ColorArgb = 0xFF9333EA,
                    Thickness = 2.4
                },
                DrawingToolKind.Highlighter => new DrawingToolPreset
                {
                    Kind = DrawingToolKind.Highlighter,
                    ColorArgb = 0x80F472B6,
                    Thickness = 22.0
                },
                _ => new DrawingToolPreset
                {
                    Kind = DrawingToolKind.Eraser,
                    ColorArgb = 0xFFA855F7,
                    Thickness = 18.0,
                    EraserMode = EraserMode.Point
                }
            };

            _drawingTools.Add(created);
            _repository.SaveAllDrawingTools(_drawingTools);
            SelectDrawingToolPreset(created, openPopup: true);
        });
        AddToolPopup.IsOpen = true;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            RootWindowBorder.BorderThickness = new Thickness(7);
            BtnMaximize.Content = "❐";
        }
        else
        {
            RootWindowBorder.BorderThickness = new Thickness(1);
            BtnMaximize.Content = "☐";
        }
    }

    private async Task LoadInitialDataAsync(Action<double, string>? reportProgress = null)
    {
        TxtSaveStatus.Text = "Loading notebook...";
        List<(string Id, string FilePath, int SortOrder)> deferredNotebooks = [];
        List<Notebook> initialNotebooks;
        string? priorityNbId = _appSettings.LastOpenedNotebookId;
        string? prioritySecId = _appSettings.LastOpenedSectionId;
        try
        {
            initialNotebooks = await Task.Run(() =>
            {
                var list = _repository.EnsureDefaultNotebookAndLoadHierarchyFast(
                    out var deferredLinks,
                    deferCloudPlaceholders: true,
                    priorityNotebookId: priorityNbId,
                    progressCallback: (frac, msg) => reportProgress?.Invoke(frac * 0.85, msg),
                    prioritySectionId: prioritySecId,
                    onlyPriorityNotebook: true,
                    deferRemoteSync: true);
                deferredNotebooks = deferredLinks;
                return list;
            });
        }
        catch
        {
            initialNotebooks = [];
        }

        _deferredNotebookLinks.Clear();
        foreach (var (linkId, filePath, sortOrder) in deferredNotebooks)
        {
            _deferredNotebookLinks[linkId] = (filePath, sortOrder);
            if (!initialNotebooks.Any(n => n.Id == linkId))
            {
                _collapsedNotebookIds.Add(linkId);
                initialNotebooks.Add(new Notebook
                {
                    Id = linkId,
                    Name = Path.GetFileNameWithoutExtension(filePath),
                    ColorHex = "#3B82F6",
                    FilePath = filePath,
                    SortOrder = sortOrder
                });
            }
        }
        initialNotebooks.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));

        if (initialNotebooks.Count > 0)
        {
            reportProgress?.Invoke(0.90, "Opening last page...");
            ReloadHierarchyAndSelect(
                _appSettings.LastOpenedNotebookId,
                _appSettings.LastOpenedSectionId,
                _appSettings.LastOpenedPageId,
                preloadedNotebooks: initialNotebooks);
        }

        reportProgress?.Invoke(1.0, "Ready");

        if (initialNotebooks.Count == 0)
        {
            TxtSaveStatus.Text = "Saved";
        }
        else
        {
            if (_currentNotebook != null)
            {
                var openedNb = _currentNotebook;
                _ = Dispatcher.BeginInvoke(() => CheckNotebookSyncWarnings(openedNb), DispatcherPriority.ContextIdle);
            }
            // Replay any remote OneDrive/.sync updates cleanly AFTER the window & last page are already open!
            _ = Dispatcher.BeginInvoke(() => _ = PollMultiUserSyncAsync(), DispatcherPriority.ContextIdle);
        }
    }

    private void CheckNotebookSyncWarnings(Notebook nb)
    {
        if (string.IsNullOrWhiteSpace(nb.Id)) return;

        if (_repository.IsNotebookReadOnlyNewerSchema(nb.Id) && _warnedNewerSchemaIds.Add(nb.Id))
        {
            int fileVer = _repository.GetNotebookFileSchemaVersion(nb.Id);
            TxtSaveStatus.Text = "Read-only (update required)";
            AppDialog.ShowInfo(
                this,
                "Update BetterNotes Required",
                $"\"{nb.Name}\" uses a newer notebook format (schema v{fileVer}).\n\nIt has been opened in Read-Only mode to protect your data. Please update BetterNotes to edit this notebook.");
        }

        if (_repository.IsNotebookCloudPlaceholder(nb.Id) && _warnedCloudPlaceholderIds.Add(nb.Id))
        {
            AppDialog.ShowInfo(
                this,
                "OneDrive Files On-Demand Detected",
                $"\"{nb.Name}\" is currently stored as a cloud-only OneDrive placeholder.\n\nTo prevent download freezes while taking notes, right-click \"{Path.GetFileName(nb.FilePath)}\" in File Explorer and enable \"Always keep on this device\".");
        }
    }

    private async Task<Notebook?> EnsureNotebookLoadedAsync(Notebook nb)
    {
        if (_repository.IsNotebookMounted(nb.Id))
        {
            return nb;
        }

        if (!_deferredNotebookLinks.TryGetValue(nb.Id, out var link))
        {
            if (string.IsNullOrWhiteSpace(nb.FilePath)) return nb;
            link = (nb.FilePath, nb.SortOrder);
        }

        TxtSaveStatus.Text = $"Opening \"{nb.Name}\"...";
        Notebook? loadedNb = await Task.Run(() => _repository.MountDeferredNotebookLink(nb.Id, link.FilePath, link.SortOrder));
        if (loadedNb == null)
        {
            TxtSaveStatus.Text = "Saved";
            return null;
        }

        _deferredNotebookLinks.Remove(nb.Id);
        int existingIdx = _notebooks.FindIndex(n => n.Id == nb.Id);
        if (existingIdx >= 0)
        {
            _notebooks[existingIdx] = loadedNb;
        }
        else
        {
            _notebooks.Add(loadedNb);
            _notebooks = _notebooks.OrderBy(n => n.SortOrder).ToList();
        }
        TxtSaveStatus.Text = "Saved";
        CheckNotebookSyncWarnings(loadedNb);
        return loadedNb;
    }

    private async Task MountDeferredCloudNotebooksAsync(List<(string Id, string FilePath, int SortOrder)> deferredLinks)
    {
        int total = deferredLinks.Count;
        int done = 0;
        foreach (var (linkId, filePath, sortOrder) in deferredLinks)
        {
            string nbName = Path.GetFileNameWithoutExtension(filePath);
            TxtSaveStatus.Text = total == 1
                ? $"Downloading \"{nbName}\" from OneDrive..."
                : $"Downloading \"{nbName}\" ({done + 1}/{total}) from OneDrive...";

            Notebook? loadedNb = await Task.Run(() => _repository.MountDeferredNotebookLink(linkId, filePath, sortOrder));
            done++;

            if (loadedNb == null) continue;

            if (!_notebooks.Any(n => n.Id == loadedNb.Id))
            {
                _notebooks.Add(loadedNb);
                _notebooks = _notebooks.OrderBy(n => n.SortOrder).ToList();
            }

            if (_currentNotebook == null ||
                (_appSettings.LastOpenedNotebookId == loadedNb.Id && !_hasUnsavedChanges))
            {
                _currentNotebook = loadedNb;
                _currentSection = loadedNb.Sections.FirstOrDefault(s => s.Id == _appSettings.LastOpenedSectionId)
                                  ?? loadedNb.Sections.FirstOrDefault();
                _currentPage = _currentSection?.Pages.FirstOrDefault(p => p.Id == _appSettings.LastOpenedPageId)
                               ?? _currentSection?.Pages.FirstOrDefault();
                SetSingleSelectedPage(_currentPage);
                RebuildNotebooksTree();
                RebuildPagesList();
                LoadSelectedPageDocument();
            }
            else
            {
                RebuildNotebooksTree();
            }
        }

        if (_notebooks.Count == 0)
        {
            var fallback = await Task.Run(() => _repository.EnsureDefaultNotebookAndLoadHierarchy());
            ReloadHierarchyAndSelect(null, null, null, preloadedNotebooks: fallback);
        }
        else
        {
            ShowTransientStatus(total == 1 ? "Downloaded notebook from OneDrive" : $"Downloaded {total} notebooks from OneDrive");
        }
    }

    private void ReloadHierarchyAndSelect(
        string? notebookId,
        string? sectionId,
        string? pageId,
        List<Notebook>? preloadedNotebooks = null)
    {
        _isLoadingUi = true;
        try
        {
            _notebooks = preloadedNotebooks ?? _repository.LoadHierarchy();

            // Resolve active notebook/section/page
            if (sectionId != null)
            {
                foreach (var nb in _notebooks)
                {
                    var foundSec = nb.Sections.FirstOrDefault(s => s.Id == sectionId);
                    if (foundSec != null)
                    {
                        _currentNotebook = nb;
                        _currentSection = foundSec;
                        break;
                    }
                }
            }

            if (notebookId != null)
            {
                var explicitNb = _notebooks.FirstOrDefault(n => n.Id == notebookId);
                if (explicitNb != null)
                {
                    _currentNotebook = explicitNb;
                }
            }

            if (_currentNotebook == null || !_notebooks.Any(n => n.Id == _currentNotebook.Id))
            {
                _currentNotebook = _notebooks.FirstOrDefault(n => n.Id == notebookId) ?? _notebooks.FirstOrDefault();
            }

            if (_currentSection == null || !(_currentNotebook?.Sections.Any(s => s.Id == _currentSection.Id) ?? false))
            {
                _currentSection = _currentNotebook?.Sections.FirstOrDefault(s => s.Id == sectionId)
                                  ?? _currentNotebook?.Sections.FirstOrDefault();
            }

            var pages = _currentSection?.Pages ?? [];
            _currentPage = pages.FirstOrDefault(p => p.Id == pageId) ?? pages.FirstOrDefault();
            SetSingleSelectedPage(_currentPage);

            RebuildNotebooksTree();
            RebuildPagesList();
        }
        finally
        {
            _isLoadingUi = false;
        }

        LoadSelectedPageDocument();
    }

    // ==================== TWO-COLUMN ONENOTE SIDEBAR BUILDERS ====================

    private void RebuildNotebooksTree()
    {
        NotebooksTreePanel.Children.Clear();
        _touchSectionDropTargets.RemoveAll(t => !t.IsTopTab);

        foreach (var nb in _notebooks)
        {
            bool isExpanded = !_collapsedNotebookIds.Contains(nb.Id);
            var nbRow = CreateNotebookRow(nb, isExpanded);
            NotebooksTreePanel.Children.Add(nbRow);

            if (isExpanded)
            {
                foreach (var sec in nb.Sections)
                {
                    NotebooksTreePanel.Children.Add(CreateSectionRow(nb, sec));
                }
            }
        }

        RebuildTopSectionTabs();
    }

    private Border CreateNotebookRow(Notebook nb, bool isExpanded)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 7, 8, 7),
            Margin = new Thickness(2, 2, 2, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        var hoverBrush = (Brush)FindResource("BgHoverDark");
        var primaryText = (Brush)FindResource("TextPrimaryDark");
        var mutedText = (Brush)FindResource("TextMutedDark");

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        panel.Children.Add(new TextBlock
        {
            Text = isExpanded ? "⌄" : "›",
            Foreground = mutedText,
            FontSize = 12,
            Width = 14,
            VerticalAlignment = VerticalAlignment.Center
        });

        // Colored Notebook Icon
        var icon = new Border
        {
            Width = 14,
            Height = 16,
            CornerRadius = new CornerRadius(2),
            Background = ParseBrush(nb.ColorHex, "#3B82F6"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(icon);

        panel.Children.Add(new TextBlock
        {
            Text = nb.Name,
            Foreground = primaryText,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        border.Child = panel;

        border.MouseEnter += (_, _) => border.Background = hoverBrush;
        border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        border.MouseLeftButtonUp += async (_, _) =>
        {
            Notebook targetNb = nb;
            if (!_repository.IsNotebookMounted(nb.Id))
            {
                var loaded = await EnsureNotebookLoadedAsync(nb);
                if (loaded == null) return;
                targetNb = loaded;
                _collapsedNotebookIds.Remove(targetNb.Id);
                SaveCurrentPageNow();
                _currentNotebook = targetNb;
                _currentSection = targetNb.Sections.FirstOrDefault();
                _currentPage = _currentSection?.Pages.FirstOrDefault();
                SetSingleSelectedPage(_currentPage);
                RebuildNotebooksTree();
                RebuildPagesList();
                LoadSelectedPageDocument();
                return;
            }

            if (_collapsedNotebookIds.Contains(targetNb.Id)) _collapsedNotebookIds.Remove(targetNb.Id);
            else _collapsedNotebookIds.Add(targetNb.Id);
            _currentNotebook = targetNb;
            RebuildNotebooksTree();
        };

        border.ContextMenu = BuildNotebookContextMenu(nb);

        return border;
    }

    private ContextMenu BuildNotebookContextMenu(Notebook nb)
    {
        var ctx = new ContextMenu();
        var miNewSec = new MenuItem { Header = AppLocalization.T("ctx.new_section") };
        miNewSec.Click += (_, _) => CreateSectionInNotebook(nb);
        var miColor = new MenuItem { Header = AppLocalization.T("ctx.change_color") };
        miColor.Click += (_, _) => ChangeNotebookColor(nb);
        var miShowExplorer = new MenuItem { Header = AppLocalization.T("ctx.show_explorer") };
        miShowExplorer.Click += (_, _) => ShowNotebookInExplorer(nb);
        var miExport = new MenuItem { Header = AppLocalization.T("ctx.export_notebook") };
        miExport.Click += (_, _) => _ = OpenExportDialogForScopeAsync(nb, null, null, ExportScope.Notebook);
        var miRename = new MenuItem { Header = AppLocalization.T("ctx.rename_notebook") };
        miRename.Click += (_, _) => RenameNotebook(nb);
        var miUnlink = new MenuItem { Header = AppLocalization.T("ctx.remove_list") };
        miUnlink.Click += (_, _) => UnlinkNotebook(nb);
        var miDelete = new MenuItem
        {
            Header = AppLocalization.T("ctx.delete_notebook"),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113))
        };
        miDelete.Click += (_, _) => DeleteNotebook(nb);

        ctx.Items.Add(miNewSec);
        ctx.Items.Add(miColor);
        ctx.Items.Add(miShowExplorer);
        ctx.Items.Add(miExport);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(miRename);
        ctx.Items.Add(miUnlink);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(miDelete);
        return ctx;
    }

    private async Task ConvertNotebookToSplitSectionsAsync(Notebook nb)
    {
        if (_repository.IsNotebookSplitFormat(nb.Id)) return;
        SaveCurrentPageNow();

        if (!AppDialog.ConfirmDelete(
                this,
                "Split Notebook into Section Files?",
                $"Convert \"{nb.Name}\" from a single .notes file into a split-section folder ({nb.Name}\\{nb.Name}.notes + one file per section)?\n\nThis dramatically speeds up OneDrive syncing and startup for large notebooks. You can still export the full notebook as a single .notes file anytime.",
                confirmLabel: "Split Notebook"))
        {
            return;
        }

        ImportProgressDialog? progressDlg = null;
        try
        {
            progressDlg = new ImportProgressDialog(this, $"Splitting {nb.Name}", "Preparing section files...");
            progressDlg.Show();

            var progress = new Progress<(int Current, int Total, string Status)>(p =>
            {
                progressDlg?.UpdateProgress(p.Current, p.Total, p.Status);
            });

            var converted = await Task.Run(() => _repository.ConvertNotebookToSplitSections(nb.Id, progress));
            progressDlg.Close();
            progressDlg = null;

            ReloadHierarchyAndSelect(converted.Id, _currentSection?.Id, _currentPage?.Id);
            ShowTransientStatus($"Split \"{converted.Name}\" into {converted.Sections.Count} section files");
        }
        catch (Exception ex)
        {
            try { progressDlg?.Close(); } catch { }
            AppDialog.ShowError(this, "Split Notebook", $"Could not split notebook:\n{ex.Message}");
        }
    }

    private void ShowNotebookInExplorer(Notebook nb)
    {
        if (string.IsNullOrWhiteSpace(nb.FilePath)) return;
        try
        {
            if (File.Exists(nb.FilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{nb.FilePath}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                string? dir = Path.GetDirectoryName(nb.FilePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppDialog.ShowError(this, "Show in Explorer", $"Could not open Explorer:\n{ex.Message}");
        }
    }

    private Grid CreateSectionRow(Notebook nb, Section sec)
    {
        bool isSelected = _currentSection?.Id == sec.Id;
        var activeBrush = (Brush)FindResource("BgActiveDark");
        var hoverBrush = (Brush)FindResource("BgHoverDark");
        var primaryText = (Brush)FindResource("TextPrimaryDark");
        var mutedText = (Brush)FindResource("TextMutedDark");
        var accentBrush = (Brush)FindResource("OneNotePurple");
        var normalBg = isSelected ? activeBrush : Brushes.Transparent;

        var rowHost = new Grid { AllowDrop = true };
        var topDropLine = new Border
        {
            Height = 2,
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 0, 6, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        var bottomDropLine = new Border
        {
            Height = 2,
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(14, 0, 6, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(18, 6, 8, 6),
            Margin = new Thickness(2, 1, 2, 1),
            Background = normalBg,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1.5),
            AllowDrop = true,
            Cursor = Cursors.Hand
        };
        Stylus.SetIsPressAndHoldEnabled(border, false);

        void CancelSectionLongPress()
        {
            if (_sectionLongPressTimer != null)
            {
                _sectionLongPressTimer.Stop();
                _sectionLongPressTimer = null;
            }
            _sectionLongPressArmed = false;
        }

        border.PreviewMouseLeftButtonDown += (_, e) =>
        {
            CancelSectionLongPress();
            _sectionDragStartPoint = e.GetPosition(this);
            _sectionDragCandidate = (nb.Id, sec.Id);
            _sectionDragIsStylusOrTouch = e.StylusDevice != null;
            _suppressNextSectionClick = false;
            if (_sectionDragIsStylusOrTouch)
            {
                _sectionLongPressArmed = false;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (_sectionLongPressTimer != timer) return;
                    _sectionLongPressTimer = null;
                    if (_sectionDragCandidate == (nb.Id, sec.Id) && Mouse.LeftButton == MouseButtonState.Pressed)
                    {
                        _sectionLongPressArmed = true;
                        border.BorderBrush = accentBrush;
                    }
                };
                _sectionLongPressTimer = timer;
                timer.Start();
            }
            else
            {
                _sectionLongPressArmed = true;
            }
        };

        border.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _sectionDragCandidate != (nb.Id, sec.Id)) return;
            var pos = e.GetPosition(this);
            double dx = pos.X - _sectionDragStartPoint.X;
            double dy = pos.Y - _sectionDragStartPoint.Y;
            if (_sectionDragIsStylusOrTouch && !_sectionLongPressArmed)
            {
                if (Math.Abs(dx) > 12.0 || Math.Abs(dy) > 12.0)
                {
                    CancelSectionLongPress();
                    _sectionDragCandidate = null;
                }
                return;
            }
            if (Math.Abs(dx) < 8.0 && Math.Abs(dy) < 8.0) return;

            CancelSectionLongPress();
            _suppressNextSectionClick = true;
            border.Opacity = 0.45;
            try
            {
                var data = new DataObject();
                data.SetData("BetterNotesSectionDrag", $"{nb.Id}|{sec.Id}");
                DragDrop.DoDragDrop(border, data, DragDropEffects.Move);
            }
            finally
            {
                border.Opacity = 1.0;
                border.BorderBrush = Brushes.Transparent;
                _sectionDragCandidate = null;
                _sectionDragIsStylusOrTouch = false;
                _sectionLongPressArmed = false;
            }
        };

        border.PreviewMouseLeftButtonUp += (_, _) =>
        {
            CancelSectionLongPress();
            _sectionDragCandidate = null;
            _sectionDragIsStylusOrTouch = false;
        };

        rowHost.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent("BetterNotesSectionDrag") &&
                e.Data.GetData("BetterNotesSectionDrag") is string payload)
            {
                var parts = payload.Split('|');
                if (parts.Length == 2 && parts[0] == nb.Id && parts[1] != sec.Id)
                {
                    var localPos = e.GetPosition(rowHost);
                    bool insertBefore = localPos.Y < (rowHost.ActualHeight * 0.5);
                    topDropLine.Visibility = insertBefore ? Visibility.Visible : Visibility.Collapsed;
                    bottomDropLine.Visibility = insertBefore ? Visibility.Collapsed : Visibility.Visible;
                    border.BorderBrush = Brushes.Transparent;
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }
                topDropLine.Visibility = Visibility.Collapsed;
                bottomDropLine.Visibility = Visibility.Collapsed;
                e.Effects = DragDropEffects.None;
                return;
            }

            topDropLine.Visibility = Visibility.Collapsed;
            bottomDropLine.Visibility = Visibility.Collapsed;
            if ((!e.Data.GetDataPresent("BetterNotesPageId") && !e.Data.GetDataPresent("BetterNotesPageIds")) ||
                _currentSection?.Id == sec.Id)
            {
                e.Effects = DragDropEffects.None;
                return;
            }
            border.BorderBrush = accentBrush;
            border.Background = hoverBrush;
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        };
        rowHost.DragLeave += (_, _) =>
        {
            topDropLine.Visibility = Visibility.Collapsed;
            bottomDropLine.Visibility = Visibility.Collapsed;
            border.BorderBrush = Brushes.Transparent;
            border.Background = _currentSection?.Id == sec.Id ? activeBrush : Brushes.Transparent;
        };
        rowHost.Drop += (_, e) =>
        {
            topDropLine.Visibility = Visibility.Collapsed;
            bottomDropLine.Visibility = Visibility.Collapsed;
            border.BorderBrush = Brushes.Transparent;
            border.Background = _currentSection?.Id == sec.Id ? activeBrush : Brushes.Transparent;

            if (e.Data.GetDataPresent("BetterNotesSectionDrag") &&
                e.Data.GetData("BetterNotesSectionDrag") is string payload)
            {
                var parts = payload.Split('|');
                if (parts.Length == 2 && parts[0] == nb.Id && parts[1] != sec.Id)
                {
                    bool insertBefore = e.GetPosition(rowHost).Y < (rowHost.ActualHeight * 0.5);
                    ReorderSectionInNotebook(nb, parts[1], sec.Id, insertBefore);
                    e.Handled = true;
                }
                return;
            }

            if (_currentSection?.Id == sec.Id) return;
            if (e.Data.GetDataPresent("BetterNotesPageIds") &&
                e.Data.GetData("BetterNotesPageIds") is string[] pageIds &&
                pageIds.Length > 0)
            {
                _ = MovePageIdsToSectionAsync(pageIds, nb, sec);
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent("BetterNotesPageId") &&
                e.Data.GetData("BetterNotesPageId") is string pageId)
            {
                _ = MovePageIdsToSectionAsync([pageId], nb, sec);
                e.Handled = true;
            }
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // Iconic OneNote colored vertical section tab bar
        panel.Children.Add(new Border
        {
            Width = 4,
            Height = 15,
            CornerRadius = new CornerRadius(2),
            Background = ParseBrush(sec.ColorHex, "#0EA5E9"),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        panel.Children.Add(new TextBlock
        {
            Text = sec.Name,
            Foreground = isSelected ? primaryText : mutedText,
            FontSize = 12.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        border.Child = panel;
        _touchSectionDropTargets.Add(new TouchSectionDropTarget(rowHost, border, Brushes.Transparent, nb, sec, IsTopTab: false));

        border.MouseEnter += (_, _) =>
        {
            if (_currentSection?.Id != sec.Id)
                border.Background = hoverBrush;
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = _currentSection?.Id == sec.Id
                ? activeBrush
                : Brushes.Transparent;
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            if (_suppressNextSectionClick)
            {
                _suppressNextSectionClick = false;
                return;
            }
            CloseSettingsView();
            if (_currentSection?.Id == sec.Id) return;
            SaveCurrentPageNow();
            _currentNotebook = nb;
            _currentSection = sec;
            _currentPage = sec.Pages.FirstOrDefault();
            SetSingleSelectedPage(_currentPage);
            RebuildNotebooksTree();
            RebuildPagesList();
            LoadSelectedPageDocument();
        };

        var ctx = new ContextMenu();
        var miRename = new MenuItem { Header = AppLocalization.T("ctx.rename_section") };
        miRename.Click += (_, _) => RenameSection(sec);
        var miColor = new MenuItem { Header = AppLocalization.T("ctx.change_color") };
        miColor.Click += (_, _) => ChangeSectionColor(sec);
        var miExportSec = new MenuItem { Header = AppLocalization.T("ctx.export_section") };
        miExportSec.Click += (_, _) => _ = OpenExportDialogForScopeAsync(nb, sec, null, ExportScope.Section);
        var miDelete = new MenuItem
        {
            Header = AppLocalization.T("ctx.delete_section"),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113))
        };
        miDelete.Click += (_, _) => DeleteSection(nb, sec);
        ctx.Items.Add(miRename);
        ctx.Items.Add(miColor);
        ctx.Items.Add(miExportSec);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(miDelete);
        border.ContextMenu = ctx;

        rowHost.Children.Add(border);
        rowHost.Children.Add(topDropLine);
        rowHost.Children.Add(bottomDropLine);
        return rowHost;
    }

    private void ReorderSectionInNotebook(Notebook nb, string draggedSectionId, string targetSectionId, bool insertBefore)
    {
        int srcIdx = nb.Sections.FindIndex(s => s.Id == draggedSectionId);
        int dstIdx = nb.Sections.FindIndex(s => s.Id == targetSectionId);
        if (srcIdx < 0 || dstIdx < 0 || srcIdx == dstIdx) return;

        var moving = nb.Sections[srcIdx];
        nb.Sections.RemoveAt(srcIdx);
        int newDstIdx = nb.Sections.FindIndex(s => s.Id == targetSectionId);
        int insertIdx = insertBefore ? newDstIdx : newDstIdx + 1;
        insertIdx = Math.Clamp(insertIdx, 0, nb.Sections.Count);
        nb.Sections.Insert(insertIdx, moving);

        for (int i = 0; i < nb.Sections.Count; i++)
        {
            nb.Sections[i].SortOrder = i;
        }

        _repository.SaveNotebookSectionOrder(nb.Id, nb.Sections);
        RebuildNotebooksTree();
    }

    private void SetSingleSelectedPage(NotePage? page)
    {
        _selectedPageIds.Clear();
        if (page != null)
        {
            _selectedPageIds.Add(page.Id);
            _pageSelectionAnchorId = page.Id;
        }
        else
        {
            _pageSelectionAnchorId = null;
        }
    }

    private List<NotePage> GetSelectedPagesInSectionOrder(NotePage? fallbackPage = null)
    {
        if (_currentSection == null) return [];
        var list = new List<NotePage>();
        if (_selectedPageIds.Count > 0)
        {
            foreach (var p in _currentSection.Pages)
            {
                if (_selectedPageIds.Contains(p.Id))
                {
                    list.Add(p);
                }
            }
        }
        if (list.Count == 0)
        {
            var fb = fallbackPage ?? _currentPage;
            if (fb != null && _currentSection.Pages.Any(p => p.Id == fb.Id))
            {
                list.Add(fb);
            }
        }
        return list;
    }

    private List<NotePage> ExpandSingleOrMultiSelectionForMove(IReadOnlyList<NotePage> pages)
    {
        if (_currentSection == null || pages.Count == 0) return [];
        // When moving a single page, include its nested subpages (classic OneNote behavior).
        // When moving an explicit multi-selection, also include any collapsed hidden subpages of selected parents.
        var included = new HashSet<string>(pages.Select(p => p.Id), StringComparer.Ordinal);
        if (pages.Count == 1)
        {
            int idx = _currentSection.Pages.FindIndex(p => p.Id == pages[0].Id);
            if (idx >= 0)
            {
                var (start, count) = PageHierarchyService.GetSubtreeRange(_currentSection.Pages, idx);
                for (int i = start; i < start + count; i++)
                {
                    included.Add(_currentSection.Pages[i].Id);
                }
            }
        }
        else
        {
            for (int i = 0; i < _currentSection.Pages.Count; i++)
            {
                var p = _currentSection.Pages[i];
                if (included.Contains(p.Id) && _collapsedPageIds.Contains(p.Id))
                {
                    var (start, count) = PageHierarchyService.GetSubtreeRange(_currentSection.Pages, i);
                    for (int k = start; k < start + count; k++)
                    {
                        included.Add(_currentSection.Pages[k].Id);
                    }
                }
            }
        }

        return _currentSection.Pages.Where(p => included.Contains(p.Id)).ToList();
    }

    private void SelectAllVisiblePages()
    {
        if (_currentSection == null || _lastVisiblePages.Count == 0) return;
        _selectedPageIds.Clear();
        foreach (var p in _lastVisiblePages)
        {
            _selectedPageIds.Add(p.Id);
        }
        _pageSelectionAnchorId ??= _currentPage?.Id ?? _lastVisiblePages[0].Id;
        RebuildPagesList();
        ShowTransientStatus($"{_selectedPageIds.Count} page{(_selectedPageIds.Count == 1 ? "" : "s")} selected");
    }

    private void CopySelectedPagesToClipboard(bool isCut, NotePage? fallbackPage = null)
    {
        if (_currentSection == null) return;
        var selected = GetSelectedPagesInSectionOrder(fallbackPage);
        if (selected.Count == 0) return;

        SaveCurrentPageNow();
        var entries = selected
            .Select(p => new PageClipboardEntry(p.Id, p.SectionId, p.Title, p.IndentLevel))
            .ToList();
        _pageClipboard = new PageClipboardBatch(entries, isCut);
        RebuildPagesList();

        string verb = isCut ? "Cut" : "Copied";
        ShowTransientStatus(entries.Count == 1
            ? $"{verb} \"{entries[0].SourceTitle}\""
            : $"{verb} {entries.Count} pages");
    }

    private async Task MovePageIdsToSectionAsync(IReadOnlyList<string> pageIds, Notebook targetNb, Section targetSec)
    {
        if (_currentSection == null || _currentSection.Id == targetSec.Id || pageIds.Count == 0) return;
        var idSet = new HashSet<string>(pageIds, StringComparer.Ordinal);
        var selected = _currentSection.Pages.Where(p => idSet.Contains(p.Id)).ToList();
        if (selected.Count == 0) return;

        var moving = ExpandSingleOrMultiSelectionForMove(selected);
        await MovePagesToSectionAsync(moving, targetNb, targetSec);
    }

    private async Task MovePagesToSectionAsync(IReadOnlyList<NotePage> movingPages, Notebook targetNb, Section targetSec)
    {
        if (_isPageOperationBusy || _currentSection == null || _currentSection.Id == targetSec.Id || movingPages.Count == 0) return;
        SaveCurrentPageNow();

        var sourceSec = _currentSection;
        var movingIds = new HashSet<string>(movingPages.Select(p => p.Id), StringComparer.Ordinal);
        var moving = sourceSec.Pages.Where(p => movingIds.Contains(p.Id)).ToList();
        if (moving.Count == 0) return;

        // Keep at least one page in source section
        if (sourceSec.Pages.Count - moving.Count < 1)
        {
            AppDialog.ShowInfo(this, "Move Page", "A section must keep at least one page.");
            return;
        }

        _isPageOperationBusy = true;
        string prevStatus = TxtSaveStatus.Text;
        if (moving.Count > 1)
        {
            TxtSaveStatus.Text = $"Moving {moving.Count} pages...";
        }

        try
        {
            sourceSec.Pages.RemoveAll(p => movingIds.Contains(p.Id));
            PageHierarchyService.NormalizeHierarchy(sourceSec.Pages);
            var remainingSnapshot = sourceSec.Pages.ToList();

            await Task.Run(() =>
            {
                _repository.SaveSectionPageOrder(remainingSnapshot);
                _repository.MovePagesToSection(moving, targetSec.Id);
            });

            foreach (var p in moving)
            {
                targetSec.Pages.Add(p);
            }
            PageHierarchyService.NormalizeHierarchy(targetSec.Pages);

            _currentNotebook = targetNb;
            _currentSection = targetSec;
            _currentPage = moving[0];
            _selectedPageIds.Clear();
            foreach (var p in moving) _selectedPageIds.Add(p.Id);
            _pageSelectionAnchorId = moving[0].Id;

            RebuildNotebooksTree();
            RebuildPagesList();
            LoadSelectedPageDocument();
            ShowTransientStatus(moving.Count == 1
                ? $"Moved \"{moving[0].Title}\" to {targetSec.Name}"
                : $"Moved {moving.Count} pages to {targetSec.Name}");
        }
        catch (Exception ex)
        {
            TxtSaveStatus.Text = prevStatus;
            AppDialog.ShowError(this, "Move Page", $"Could not move pages:\n{ex.Message}");
            ReloadHierarchyAndSelect(targetNb.Id, targetSec.Id, null);
        }
        finally
        {
            _isPageOperationBusy = false;
        }
    }

    private void RebuildPagesList()
    {
        PagesListPanel.Children.Clear();
        _touchPageDropTargets.Clear();
        string query = TxtSearchPages.Text?.Trim() ?? string.Empty;

        if (_searchScope != SearchScope.Page && !string.IsNullOrEmpty(query))
        {
            RebuildSearchResultsSidebar(query);
            return;
        }

        if (_currentSection == null) return;

        // Context menu on empty area of Pages pane for quick New Page, Select All & Paste
        var paneCtx = new ContextMenu();
        var miNewPage = new MenuItem { Header = "New Page" };
        miNewPage.Click += (_, _) => BtnAddPage_Click(this, new RoutedEventArgs());
        var miSelectAll = new MenuItem { Header = "Select All Pages", InputGestureText = "Ctrl+A" };
        miSelectAll.Click += (_, _) => SelectAllVisiblePages();
        int clipCount = _pageClipboard?.Entries.Count ?? 0;
        var miPasteHere = new MenuItem
        {
            Header = clipCount > 1 ? $"Paste {clipCount} Pages" : "Paste",
            InputGestureText = "Ctrl+V",
            IsEnabled = clipCount > 0
        };
        miPasteHere.Click += (_, _) => _ = PastePagesAfterAsync(null);
        paneCtx.Items.Add(miNewPage);
        paneCtx.Items.Add(miSelectAll);
        paneCtx.Items.Add(miPasteHere);
        PanePages.ContextMenu = paneCtx;

        PageHierarchyService.NormalizeHierarchy(_currentSection.Pages);
        var displayPages = PageHierarchyService.GetDisplayOrder(_currentSection.Pages, _pageSortMode);
        bool canReorder = _pageSortMode == PageSortMode.None;

        var visiblePages = new List<NotePage>(displayPages.Count);
        int? hiddenBelowIndent = null;
        for (int i = 0; i < displayPages.Count; i++)
        {
            var page = displayPages[i];

            if (hiddenBelowIndent.HasValue)
            {
                if (page.IndentLevel > hiddenBelowIndent.Value)
                {
                    continue;
                }
                hiddenBelowIndent = null;
            }

            bool hasChildren = PageHierarchyService.HasChildren(displayPages, i);
            if (hasChildren && _collapsedPageIds.Contains(page.Id))
            {
                hiddenBelowIndent = page.IndentLevel;
            }

            visiblePages.Add(page);
            PagesListPanel.Children.Add(CreatePageRow(
                page, _currentNotebook, _currentSection, subtitle: null,
                displayIndex: i, hasChildren: hasChildren, allowDragReorder: canReorder, displayPages: displayPages));
        }
        _lastVisiblePages = visiblePages;
    }

    private Grid CreatePageRow(
        NotePage page,
        Notebook? nb,
        Section? sec,
        string? subtitle,
        int displayIndex,
        bool hasChildren,
        bool allowDragReorder,
        IReadOnlyList<NotePage>? displayPages)
    {
        bool isCurrent = _currentPage?.Id == page.Id;
        bool isMultiSelected = subtitle == null && _selectedPageIds.Contains(page.Id);
        bool isHighlighted = isCurrent || isMultiSelected;
        bool isCutPending = _pageClipboard is { IsCut: true } clip &&
                            clip.Entries.Any(e => e.SourcePageId == page.Id);

        var activeBrush = (Brush)FindResource("BgActiveDark");
        var hoverBrush = (Brush)FindResource("BgHoverDark");
        var primaryText = (Brush)FindResource("TextPrimaryDark");
        var mutedText = (Brush)FindResource("TextMutedDark");
        var accentBrush = (Brush)FindResource("OneNotePurple");
        var normalBg = isHighlighted ? activeBrush : Brushes.Transparent;
        var normalBorder = (isMultiSelected && _selectedPageIds.Count > 1) ? accentBrush : Brushes.Transparent;
        double leftPad = 6 + (subtitle == null ? page.IndentLevel * 20 : 0);

        // Outer host holds the top/bottom drop indicator lines + the row border
        var rowHost = new Grid { AllowDrop = allowDragReorder };

        var topDropLine = new Border
        {
            Height = 2,
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        var bottomDropLine = new Border
        {
            Height = 2,
            Background = accentBrush,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(leftPad, 6, 8, 6),
            Margin = new Thickness(2, 1, 2, 1),
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            Opacity = isCutPending ? 0.5 : 1.0,
            Cursor = Cursors.Hand
        };

        var rowDock = new DockPanel { LastChildFill = true };

        // Fixed 18px chevron column so parent & sibling page titles align cleanly (like OneNote screenshot)
        if (subtitle == null)
        {
            var chevronHolder = new Grid { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
            if (hasChildren)
            {
                bool isCollapsed = _collapsedPageIds.Contains(page.Id);
                var chevronBtn = new Button
                {
                    Content = isCollapsed ? "›" : "⌄",
                    Foreground = primaryText,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    FontSize = 13,
                    Padding = new Thickness(0),
                    Width = 18,
                    Height = 18,
                    Cursor = Cursors.Hand,
                    ToolTip = isCollapsed ? "Expand subpages" : "Collapse subpages"
                };
                chevronBtn.Click += (_, e) =>
                {
                    if (_collapsedPageIds.Contains(page.Id)) _collapsedPageIds.Remove(page.Id);
                    else _collapsedPageIds.Add(page.Id);
                    RebuildPagesList();
                    e.Handled = true;
                };
                chevronHolder.Children.Add(chevronBtn);
            }
            DockPanel.SetDock(chevronHolder, Dock.Left);
            rowDock.Children.Add(chevronHolder);
        }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(page.Title) ? "Untitled page" : page.Title,
            Foreground = isHighlighted ? primaryText : mutedText,
            FontSize = 12.5,
            FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (!string.IsNullOrEmpty(subtitle))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                Foreground = mutedText,
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        rowDock.Children.Add(titleStack);
        border.Child = rowDock;

        rowHost.Children.Add(border);
        rowHost.Children.Add(topDropLine);
        rowHost.Children.Add(bottomDropLine);

        border.MouseEnter += (_, _) =>
        {
            if (_currentPage?.Id != page.Id && !_selectedPageIds.Contains(page.Id))
                border.Background = hoverBrush;
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = (_currentPage?.Id == page.Id || _selectedPageIds.Contains(page.Id))
                ? activeBrush
                : Brushes.Transparent;
        };

        // Right-clicking an unselected page selects it; right-clicking inside an existing multi-selection preserves it
        border.PreviewMouseRightButtonDown += (_, _) =>
        {
            PanePages.Focus();
            if (subtitle == null && !_selectedPageIds.Contains(page.Id))
            {
                SetSingleSelectedPage(page);
                RebuildPagesList();
            }
        };

        // Two separate, clean drag movements:
        // 1. Horizontal slide (left / right inside the page list) -> indent one level deeper or outdent one level up
        // 2. Vertical drag (up / down) or pulling across into Column 1 -> reorder or move into another folder/section
        // With Pen / Touch, native WM_POINTER in WindowMessageHook handles the 380 ms long-press & drag directly
        // so ScrollViewer and OLE DoDragDrop can never hijack or break touch/pen dragging.
        if (subtitle == null)
        {
            _touchPageDropTargets.Add(new TouchPageDropTarget(
                rowHost, border, normalBorder, page, displayIndex,
                topDropLine, bottomDropLine, allowDragReorder, displayPages, isCutPending));
            Stylus.SetIsPressAndHoldEnabled(border, false);

            void CancelPageLongPress()
            {
                if (_pageLongPressTimer != null)
                {
                    _pageLongPressTimer.Stop();
                    _pageLongPressTimer = null;
                }
                if (_pageLongPressBorder != null)
                {
                    _pageLongPressBorder.BorderThickness = new Thickness(1);
                    if (_pageLongPressRestoreBorderBrush != null)
                    {
                        _pageLongPressBorder.BorderBrush = _pageLongPressRestoreBorderBrush;
                    }
                    _pageLongPressBorder = null;
                    _pageLongPressRestoreBorderBrush = null;
                }
                _pageLongPressArmed = false;
            }

            void BeginVerticalOrFolderDrag()
            {
                CancelPageLongPress();
                _pageDragMode = PageDragMode.VerticalOrFolder;
                border.RenderTransform = null;
                border.BorderBrush = normalBorder;
                border.Opacity = 0.45;
                try
                {
                    var data = new DataObject();
                    data.SetData("BetterNotesPageId", page.Id);
                    if (_selectedPageIds.Count > 1 && _selectedPageIds.Contains(page.Id))
                    {
                        var draggedIds = GetSelectedPagesInSectionOrder(page).Select(p => p.Id).ToArray();
                        data.SetData("BetterNotesPageIds", draggedIds);
                    }
                    DragDrop.DoDragDrop(border, data, DragDropEffects.Move);
                }
                finally
                {
                    border.Opacity = isCutPending ? 0.5 : 1.0;
                    _pageDragMode = PageDragMode.None;
                    _pageDragCandidate = null;
                    _pageDragIsStylusOrTouch = false;
                    _pageLongPressArmed = false;
                }
            }

            // Mouse-only drag-and-drop + long-press context menu (skips promoted Touch/Stylus events which use native WM_POINTER)
            bool mouseLongPressMenuArmed = false;
            DispatcherTimer? mouseLongPressTimer = null;

            void CancelMouseLongPress()
            {
                if (mouseLongPressTimer != null)
                {
                    mouseLongPressTimer.Stop();
                    mouseLongPressTimer = null;
                }
                mouseLongPressMenuArmed = false;
            }

            border.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.StylusDevice != null || _activeNativePagePointerId.HasValue) return;
                if (e.OriginalSource is FrameworkElement fe && fe.TemplatedParent is Button) return;
                CancelPageLongPress();
                CancelMouseLongPress();

                // Don't start drag gestures when user is Ctrl+Clicking or Shift+Clicking to multi-select
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                {
                    _pageDragCandidate = null;
                    _pageDragMode = PageDragMode.None;
                    return;
                }

                _pageDragStartPoint = e.GetPosition(this);
                _pageDragCandidate = page;
                _pageDragMode = PageDragMode.None;
                _suppressNextPageClick = false;
                _pageDragIsStylusOrTouch = false;
                _pageLongPressArmed = true;

                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    if (mouseLongPressTimer != t) return;
                    mouseLongPressTimer = null;
                    if (Mouse.LeftButton == MouseButtonState.Pressed &&
                        _pageDragCandidate?.Id == page.Id &&
                        _pageDragMode == PageDragMode.None)
                    {
                        mouseLongPressMenuArmed = true;
                        border.BorderBrush = accentBrush;
                        border.BorderThickness = new Thickness(1.6);
                    }
                };
                mouseLongPressTimer = t;
                t.Start();
            };

            border.PreviewMouseMove += (_, e) =>
            {
                if (e.StylusDevice != null || _pageDragIsStylusOrTouch || _activeNativePagePointerId.HasValue) return;
                if (e.LeftButton != MouseButtonState.Pressed || _pageDragCandidate?.Id != page.Id)
                {
                    return;
                }

                var currentPos = e.GetPosition(this);
                double dx = currentPos.X - _pageDragStartPoint.X;
                double dy = currentPos.Y - _pageDragStartPoint.Y;

                if (_pageDragMode == PageDragMode.None)
                {
                    if (Math.Abs(dx) < 8.0 && Math.Abs(dy) < 8.0) return;
                    CancelMouseLongPress();
                    border.BorderBrush = normalBorder;
                    border.BorderThickness = new Thickness(1);

                    bool multiSelected = _selectedPageIds.Count > 1 && _selectedPageIds.Contains(page.Id);
                    bool horizontalDominant = !multiSelected && Math.Abs(dx) > Math.Abs(dy) * 1.25;
                    bool canSlideHorizontally = allowDragReorder && horizontalDominant && !(dx < 0 && page.IndentLevel == 0);

                    if (canSlideHorizontally)
                    {
                        CancelPageLongPress();
                        _pageDragMode = PageDragMode.HorizontalIndent;
                        border.CaptureMouse();
                    }
                    else
                    {
                        BeginVerticalOrFolderDrag();
                        return;
                    }
                }

                if (_pageDragMode == PageDragMode.HorizontalIndent && _currentSection != null)
                {
                    // If user pulls far left into the Notebooks/Sections column, seamlessly hand off to cross-section move
                    if (_appSettings.SectionsPosition == SectionsPanePosition.Left &&
                        _appSettings.PagesPosition == PagesPanePosition.Left &&
                        currentPos.X < ColLeft.ActualWidth)
                    {
                        border.ReleaseMouseCapture();
                        BeginVerticalOrFolderDrag();
                        return;
                    }

                    int idx = _currentSection.Pages.FindIndex(p => p.Id == page.Id);
                    bool canIndentRight = idx > 0 && page.IndentLevel < PageHierarchyService.GetMaxAllowedIndentAfter(_currentSection.Pages, idx - 1);
                    bool canOutdentLeft = page.IndentLevel > 0;

                    double clampedSlide = 0;
                    if (dx > 0 && canIndentRight) clampedSlide = Math.Min(dx, 24.0);
                    else if (dx < 0 && canOutdentLeft) clampedSlide = Math.Max(dx, -24.0);

                    border.RenderTransform = new TranslateTransform(clampedSlide, 0);
                    border.BorderBrush = Math.Abs(clampedSlide) >= 16.0 ? accentBrush : normalBorder;
                }
            };

            border.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (e.StylusDevice != null || _pageDragIsStylusOrTouch || _activeNativePagePointerId.HasValue) return;
                bool openMenu = mouseLongPressMenuArmed && _pageDragMode == PageDragMode.None;
                CancelMouseLongPress();
                CancelPageLongPress();
                if (openMenu)
                {
                    border.BorderBrush = normalBorder;
                    border.BorderThickness = new Thickness(1);
                    _suppressNextPageClick = true;
                    _pageDragCandidate = null;
                    _pageDragIsStylusOrTouch = false;
                    OpenPageRowContextMenu(border, page, nb, sec, subtitle != null);
                    e.Handled = true;
                    return;
                }
                if (_pageDragMode == PageDragMode.HorizontalIndent)
                {
                    border.ReleaseMouseCapture();
                    border.RenderTransform = null;
                    border.BorderBrush = normalBorder;
                    _suppressNextPageClick = true;

                    double dx = e.GetPosition(this).X - _pageDragStartPoint.X;
                    _pageDragMode = PageDragMode.None;
                    _pageDragCandidate = null;

                    if (_currentSection != null)
                    {
                        int idx = _currentSection.Pages.FindIndex(p => p.Id == page.Id);
                        bool changed = false;
                        if (dx >= 16.0)
                        {
                            changed = PageHierarchyService.TryIndentRight(_currentSection.Pages, idx);
                        }
                        else if (dx <= -16.0)
                        {
                            changed = PageHierarchyService.TryOutdentLeft(_currentSection.Pages, idx);
                        }

                        if (changed)
                        {
                            _repository.SaveSectionPageOrder(_currentSection.Pages);
                            RebuildPagesList();
                        }
                    }
                    e.Handled = true;
                    return;
                }

                _pageDragCandidate = null;
                _pageDragIsStylusOrTouch = false;
            };
        }

        // Vertical drop target inside the Pages List (pure up/down ordering, no horizontal jitter)
        if (allowDragReorder && displayPages != null)
        {
            rowHost.DragOver += (_, e) =>
            {
                if (!e.Data.GetDataPresent("BetterNotesPageId") ||
                    e.Data.GetData("BetterNotesPageId") is not string draggedId ||
                    draggedId == page.Id)
                {
                    topDropLine.Visibility = Visibility.Collapsed;
                    bottomDropLine.Visibility = Visibility.Collapsed;
                    e.Effects = DragDropEffects.None;
                    return;
                }

                var localPos = e.GetPosition(rowHost);
                bool insertBefore = localPos.Y < (rowHost.ActualHeight * 0.5);
                int dropIndent = PageHierarchyService.ComputeVerticalDropIndent(displayPages, displayIndex, insertBefore);
                var margin = new Thickness(8 + (dropIndent * 20), 0, 6, 0);

                topDropLine.Margin = margin;
                bottomDropLine.Margin = margin;
                topDropLine.Visibility = insertBefore ? Visibility.Visible : Visibility.Collapsed;
                bottomDropLine.Visibility = insertBefore ? Visibility.Collapsed : Visibility.Visible;

                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            };

            rowHost.DragLeave += (_, _) =>
            {
                topDropLine.Visibility = Visibility.Collapsed;
                bottomDropLine.Visibility = Visibility.Collapsed;
            };

            rowHost.Drop += (_, e) =>
            {
                topDropLine.Visibility = Visibility.Collapsed;
                bottomDropLine.Visibility = Visibility.Collapsed;

                if (!e.Data.GetDataPresent("BetterNotesPageId") ||
                    e.Data.GetData("BetterNotesPageId") is not string draggedId ||
                    draggedId == page.Id ||
                    _currentSection == null)
                {
                    return;
                }

                var localPos = e.GetPosition(rowHost);
                bool insertBefore = localPos.Y < (rowHost.ActualHeight * 0.5);
                int dropIndent = PageHierarchyService.ComputeVerticalDropIndent(displayPages, displayIndex, insertBefore);

                if (PageHierarchyService.TryMoveSubtree(_currentSection.Pages, draggedId, page.Id, insertBefore, dropIndent))
                {
                    _repository.SaveSectionPageOrder(_currentSection.Pages);
                    RebuildPagesList();
                }
                e.Handled = true;
            };
        }

        border.MouseLeftButtonUp += (_, _) =>
        {
            if (_suppressNextPageClick || _pageDragMode != PageDragMode.None)
            {
                _suppressNextPageClick = false;
                return;
            }
            CloseSettingsView();

            var mods = Keyboard.Modifiers;
            if (subtitle == null && (mods & ModifierKeys.Shift) != 0 && _lastVisiblePages.Count > 0)
            {
                string? anchorId = _pageSelectionAnchorId ?? _currentPage?.Id;
                int anchorIdx = anchorId != null ? _lastVisiblePages.FindIndex(p => p.Id == anchorId) : -1;
                int clickIdx = _lastVisiblePages.FindIndex(p => p.Id == page.Id);
                if (clickIdx >= 0)
                {
                    if ((mods & ModifierKeys.Control) == 0)
                    {
                        _selectedPageIds.Clear();
                    }
                    int start = anchorIdx >= 0 ? Math.Min(anchorIdx, clickIdx) : clickIdx;
                    int end = anchorIdx >= 0 ? Math.Max(anchorIdx, clickIdx) : clickIdx;
                    for (int k = start; k <= end; k++)
                    {
                        _selectedPageIds.Add(_lastVisiblePages[k].Id);
                    }
                    if (anchorIdx < 0) _pageSelectionAnchorId = page.Id;
                    RebuildPagesList();
                    ShowTransientStatus($"{_selectedPageIds.Count} page{(_selectedPageIds.Count == 1 ? "" : "s")} selected");
                    PanePages.Focus();
                    return;
                }
            }

            if (subtitle == null && (mods & ModifierKeys.Control) != 0)
            {
                if (_selectedPageIds.Count == 0 && _currentPage != null)
                {
                    _selectedPageIds.Add(_currentPage.Id);
                }

                if (_selectedPageIds.Contains(page.Id))
                {
                    if (_selectedPageIds.Count > 1)
                    {
                        _selectedPageIds.Remove(page.Id);
                    }
                }
                else
                {
                    _selectedPageIds.Add(page.Id);
                }
                _pageSelectionAnchorId = page.Id;
                RebuildPagesList();
                if (_selectedPageIds.Count > 1)
                {
                    ShowTransientStatus($"{_selectedPageIds.Count} pages selected");
                }
                PanePages.Focus();
                return;
            }

            bool sectionChanged = (nb != null && _currentNotebook?.Id != nb.Id) ||
                                  (sec != null && _currentSection?.Id != sec.Id);
            bool samePage = _currentPage?.Id == page.Id && !sectionChanged;
            bool hadMultiSelection = _selectedPageIds.Count > 1;

            SetSingleSelectedPage(page);

            if (samePage)
            {
                if (hadMultiSelection) RebuildPagesList();
                PanePages.Focus();
                return;
            }

            SaveCurrentPageNow();
            if (nb != null) _currentNotebook = nb;
            if (sec != null) _currentSection = sec;
            _currentPage = page;
            if (sectionChanged)
            {
                RebuildNotebooksTree();
            }
            RebuildPagesList();
            LoadSelectedPageDocument();
            PanePages.Focus();
        };

        // Lazy context menu: populated on demand when right-clicked so rebuilding hundreds of rows stays instant!
        var lazyCtx = new ContextMenu();
        border.ContextMenu = lazyCtx;
        border.ContextMenuOpening += (_, _) =>
        {
            PopulatePageRowContextMenu(lazyCtx, page, nb, sec, subtitle != null);
        };

        return rowHost;
    }

    private void PopulatePageRowContextMenu(ContextMenu ctx, NotePage page, Notebook? nb, Section? sec, bool isSearchRow)
    {
        ctx.Items.Clear();

        var selectedPages = (!isSearchRow && _selectedPageIds.Count > 1 && _selectedPageIds.Contains(page.Id))
            ? GetSelectedPagesInSectionOrder(page)
            : new List<NotePage> { page };
        int selCount = selectedPages.Count;
        bool isMulti = selCount > 1;

        if (!isMulti)
        {
            var miRename = new MenuItem { Header = "Rename" };
            miRename.Click += (_, _) => RenamePageViaPrompt(page);
            ctx.Items.Add(miRename);
        }

        var miDuplicate = new MenuItem { Header = isMulti ? $"Duplicate {selCount} Pages" : "Duplicate" };
        miDuplicate.Click += (_, _) => _ = DuplicatePagesInCurrentSectionAsync(selectedPages);
        ctx.Items.Add(miDuplicate);

        ctx.Items.Add(new Separator());

        var miCopy = new MenuItem { Header = isMulti ? $"Copy {selCount} Pages" : "Copy", InputGestureText = "Ctrl+C" };
        miCopy.Click += (_, _) => CopySelectedPagesToClipboard(isCut: false, fallbackPage: page);
        ctx.Items.Add(miCopy);

        var miCut = new MenuItem { Header = isMulti ? $"Cut {selCount} Pages" : "Cut", InputGestureText = "Ctrl+X" };
        miCut.Click += (_, _) => CopySelectedPagesToClipboard(isCut: true, fallbackPage: page);
        ctx.Items.Add(miCut);

        int clipCount = _pageClipboard?.Entries.Count ?? 0;
        var miPaste = new MenuItem
        {
            Header = clipCount > 1 ? $"Paste {clipCount} Pages" : "Paste",
            InputGestureText = "Ctrl+V",
            IsEnabled = clipCount > 0
        };
        miPaste.Click += (_, _) => _ = PastePagesAfterAsync(page);
        ctx.Items.Add(miPaste);

        ctx.Items.Add(new Separator());

        var miMove = new MenuItem { Header = isMulti ? $"Move {selCount} Pages..." : "Move..." };
        miMove.Click += (_, _) => OpenMovePagesDialog(selectedPages);
        ctx.Items.Add(miMove);

        if (!isMulti)
        {
            var miCopyLink = new MenuItem { Header = "Copy Link to Page" };
            miCopyLink.Click += (_, _) =>
            {
                var ownerNb = nb ?? _currentNotebook;
                var ownerSec = sec ?? _currentSection;
                if (ownerNb == null || ownerSec == null) return;
                string uri = InfiniteCanvasControl.BuildInternalLinkUri(ownerNb.Id, ownerSec.Id, page.Id, page.Title);
                try { Clipboard.SetText(uri); ShowTransientStatus($"Link to \"{page.Title}\" copied"); } catch { }
            };
            ctx.Items.Add(miCopyLink);

            var miExportPage = new MenuItem { Header = "Export Page..." };
            miExportPage.Click += (_, _) =>
            {
                var ownerNb = nb ?? _currentNotebook;
                var ownerSec = sec ?? _currentSection;
                if (ownerNb == null || ownerSec == null) return;
                _ = OpenExportDialogForScopeAsync(ownerNb, ownerSec, page, ExportScope.Page);
            };
            ctx.Items.Add(miExportPage);
        }

        ctx.Items.Add(new Separator());

        var miDel = new MenuItem
        {
            Header = isMulti ? $"{AppLocalization.T("ctx.delete_page")} ({selCount})" : AppLocalization.T("ctx.delete_page"),
            InputGestureText = "Del",
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113))
        };
        miDel.Click += (_, _) => _ = DeletePagesAsync(selectedPages);
        ctx.Items.Add(miDel);
        AppLocalization.TranslateVisualTree(ctx);
    }

    private void RenamePageViaPrompt(NotePage page)
    {
        string? newTitle = PromptText("Rename Page", "Page title:", page.Title);
        if (string.IsNullOrWhiteSpace(newTitle)) return;

        string clean = newTitle.Trim();
        page.Title = clean;
        _repository.RenamePage(page.Id, clean);
        if (_currentPage?.Id == page.Id)
        {
            _isLoadingUi = true;
            TxtPageTitle.Text = clean;
            TxtWindowTitle.Text = $"{clean}  -  BetterNotes";
            _isLoadingUi = false;
        }
        RebuildPagesList();
    }

    private async Task DuplicatePagesInCurrentSectionAsync(IReadOnlyList<NotePage> sourcePages)
    {
        if (_isPageOperationBusy || _currentSection == null || sourcePages.Count == 0) return;
        SaveCurrentPageNow();

        var targetSec = _currentSection;
        var items = sourcePages
            .Select(p => (p.Id, $"{p.Title} (Copy)", p.IndentLevel))
            .ToList();

        _isPageOperationBusy = true;
        string prevStatus = TxtSaveStatus.Text;
        TxtSaveStatus.Text = items.Count == 1 ? "Duplicating page..." : $"Duplicating {items.Count} pages...";

        try
        {
            var copies = await Task.Run(() => _repository.DuplicatePages(items, targetSec.Id));
            if (copies.Count == 0) return;

            var lastSrc = sourcePages[^1];
            int insertAfterIdx = targetSec.Pages.FindIndex(p => p.Id == lastSrc.Id);
            int targetIdx = targetSec.Pages.Count;
            if (insertAfterIdx >= 0)
            {
                var (_, count) = PageHierarchyService.GetSubtreeRange(targetSec.Pages, insertAfterIdx);
                targetIdx = Math.Clamp(insertAfterIdx + count, 0, targetSec.Pages.Count);
            }

            targetSec.Pages.InsertRange(targetIdx, copies);
            PageHierarchyService.NormalizeHierarchy(targetSec.Pages);
            var orderedSnapshot = targetSec.Pages.ToList();
            await Task.Run(() => _repository.SaveSectionPageOrder(orderedSnapshot));

            _currentPage = copies[0];
            _selectedPageIds.Clear();
            foreach (var c in copies) _selectedPageIds.Add(c.Id);
            _pageSelectionAnchorId = copies[0].Id;

            RebuildPagesList();
            LoadSelectedPageDocument();
            ShowTransientStatus(copies.Count == 1 ? "Page duplicated" : $"Duplicated {copies.Count} pages");
        }
        catch (Exception ex)
        {
            TxtSaveStatus.Text = prevStatus;
            AppDialog.ShowError(this, "Duplicate Page", $"Could not duplicate page(s):\n{ex.Message}");
        }
        finally
        {
            _isPageOperationBusy = false;
        }
    }

    private async Task PastePagesAfterAsync(NotePage? anchorPage)
    {
        if (_isPageOperationBusy || _pageClipboard is not { Entries.Count: > 0 } clip || _currentSection == null) return;
        SaveCurrentPageNow();

        var targetSec = _currentSection;
        var targetNb = _currentNotebook;

        if (!clip.IsCut)
        {
            // Copy -> duplicate all clipboard entries into current section, preserving relative indentation
            int anchorIndent = anchorPage?.IndentLevel ?? 0;
            int minSrcIndent = clip.Entries.Min(e => e.IndentLevel);
            var items = new List<(string SourcePageId, string NewTitle, int IndentLevel)>(clip.Entries.Count);
            foreach (var entry in clip.Entries)
            {
                string title = entry.SourceSectionId == targetSec.Id
                    ? $"{entry.SourceTitle} (Copy)"
                    : entry.SourceTitle;
                int indent = Math.Clamp(anchorIndent + (entry.IndentLevel - minSrcIndent), 0, 2);
                items.Add((entry.SourcePageId, title, indent));
            }

            _isPageOperationBusy = true;
            string prevStatus = TxtSaveStatus.Text;
            TxtSaveStatus.Text = items.Count == 1 ? "Pasting page..." : $"Pasting {items.Count} pages...";

            try
            {
                var copies = await Task.Run(() => _repository.DuplicatePages(items, targetSec.Id));
                if (copies.Count == 0) return;

                int insertIdx = targetSec.Pages.Count;
                if (anchorPage != null)
                {
                    int idx = targetSec.Pages.FindIndex(p => p.Id == anchorPage.Id);
                    if (idx >= 0)
                    {
                        var (_, count) = PageHierarchyService.GetSubtreeRange(targetSec.Pages, idx);
                        insertIdx = Math.Clamp(idx + count, 0, targetSec.Pages.Count);
                    }
                }

                targetSec.Pages.InsertRange(insertIdx, copies);
                PageHierarchyService.NormalizeHierarchy(targetSec.Pages);
                var orderedSnapshot = targetSec.Pages.ToList();
                await Task.Run(() => _repository.SaveSectionPageOrder(orderedSnapshot));

                _currentPage = copies[0];
                _selectedPageIds.Clear();
                foreach (var c in copies) _selectedPageIds.Add(c.Id);
                _pageSelectionAnchorId = copies[0].Id;

                RebuildPagesList();
                LoadSelectedPageDocument();
                ShowTransientStatus(copies.Count == 1 ? "Page pasted" : $"Pasted {copies.Count} pages");
            }
            catch (Exception ex)
            {
                TxtSaveStatus.Text = prevStatus;
                AppDialog.ShowError(this, "Paste Page", $"Could not paste page(s):\n{ex.Message}");
            }
            finally
            {
                _isPageOperationBusy = false;
            }
            return;
        }

        // Cut -> move all cut pages into current section
        string sourceSecId = clip.Entries[0].SourceSectionId;
        Section? sourceSec = null;
        foreach (var nb in _notebooks)
        {
            sourceSec = nb.Sections.FirstOrDefault(s => s.Id == sourceSecId);
            if (sourceSec != null) break;
        }

        if (sourceSec == null)
        {
            _pageClipboard = null;
            return;
        }

        var cutIdSet = new HashSet<string>(clip.Entries.Select(e => e.SourcePageId), StringComparer.Ordinal);
        var moving = sourceSec.Pages.Where(p => cutIdSet.Contains(p.Id)).ToList();
        if (moving.Count == 0)
        {
            _pageClipboard = null;
            return;
        }

        // For a single cut page, preserve OneNote subtree cut behavior
        if (clip.Entries.Count == 1)
        {
            int srcIdx = sourceSec.Pages.FindIndex(p => p.Id == clip.Entries[0].SourcePageId);
            if (srcIdx >= 0)
            {
                var (subStart, subCount) = PageHierarchyService.GetSubtreeRange(sourceSec.Pages, srcIdx);
                moving = sourceSec.Pages.GetRange(subStart, subCount);
                cutIdSet = new HashSet<string>(moving.Select(p => p.Id), StringComparer.Ordinal);
            }
        }

        if (sourceSec.Id == targetSec.Id)
        {
            // Moving within the same section
            if (anchorPage != null && !cutIdSet.Contains(anchorPage.Id))
            {
                if (clip.Entries.Count == 1)
                {
                    PageHierarchyService.TryMoveSubtree(
                        targetSec.Pages,
                        clip.Entries[0].SourcePageId,
                        anchorPage.Id,
                        insertBefore: false,
                        desiredIndentLevel: anchorPage.IndentLevel);
                }
                else
                {
                    targetSec.Pages.RemoveAll(p => cutIdSet.Contains(p.Id));
                    int anchorIdx = targetSec.Pages.FindIndex(p => p.Id == anchorPage.Id);
                    int insertIdx = anchorIdx >= 0 ? anchorIdx + 1 : targetSec.Pages.Count;
                    targetSec.Pages.InsertRange(insertIdx, moving);
                    PageHierarchyService.NormalizeHierarchy(targetSec.Pages);
                }
                var orderedSnapshot = targetSec.Pages.ToList();
                await Task.Run(() => _repository.SaveSectionPageOrder(orderedSnapshot));
            }
            _pageClipboard = null;
            _currentPage = moving[0];
            _selectedPageIds.Clear();
            foreach (var p in moving) _selectedPageIds.Add(p.Id);
            _pageSelectionAnchorId = moving[0].Id;
            RebuildPagesList();
            LoadSelectedPageDocument();
            return;
        }

        // Moving across sections
        if (sourceSec.Pages.Count - moving.Count < 1)
        {
            AppDialog.ShowInfo(this, "Paste Page", "Cannot cut the last remaining page of a section.");
            return;
        }

        _isPageOperationBusy = true;
        string prevMoveStatus = TxtSaveStatus.Text;
        if (moving.Count > 1) TxtSaveStatus.Text = $"Moving {moving.Count} pages...";

        try
        {
            sourceSec.Pages.RemoveAll(p => cutIdSet.Contains(p.Id));
            PageHierarchyService.NormalizeHierarchy(sourceSec.Pages);
            var remainingSource = sourceSec.Pages.ToList();

            await Task.Run(() =>
            {
                _repository.SaveSectionPageOrder(remainingSource);
                _repository.MovePagesToSection(moving, targetSec.Id);
            });

            int insertIdx = targetSec.Pages.Count;
            if (anchorPage != null)
            {
                int aIdx = targetSec.Pages.FindIndex(p => p.Id == anchorPage.Id);
                if (aIdx >= 0)
                {
                    var (_, count) = PageHierarchyService.GetSubtreeRange(targetSec.Pages, aIdx);
                    insertIdx = Math.Clamp(aIdx + count, 0, targetSec.Pages.Count);
                }
            }
            targetSec.Pages.InsertRange(insertIdx, moving);
            PageHierarchyService.NormalizeHierarchy(targetSec.Pages);
            var orderedTarget = targetSec.Pages.ToList();
            await Task.Run(() => _repository.SaveSectionPageOrder(orderedTarget));

            _pageClipboard = null;
            if (targetNb != null) _currentNotebook = targetNb;
            _currentSection = targetSec;
            _currentPage = moving[0];
            _selectedPageIds.Clear();
            foreach (var p in moving) _selectedPageIds.Add(p.Id);
            _pageSelectionAnchorId = moving[0].Id;

            RebuildPagesList();
            LoadSelectedPageDocument();
            ShowTransientStatus(moving.Count == 1 ? "Page moved" : $"Moved {moving.Count} pages");
        }
        catch (Exception ex)
        {
            TxtSaveStatus.Text = prevMoveStatus;
            AppDialog.ShowError(this, "Paste Page", $"Could not move page(s):\n{ex.Message}");
        }
        finally
        {
            _isPageOperationBusy = false;
        }
    }

    private void OpenMovePagesDialog(IReadOnlyList<NotePage> pages)
    {
        if (_currentSection == null || pages.Count == 0) return;
        SaveCurrentPageNow();

        string label = pages.Count == 1 ? pages[0].Title : $"{pages.Count} selected pages";
        var dlg = new MovePageDialog(_notebooks, label, _currentSection.Id) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedNotebook != null && dlg.SelectedSection != null)
        {
            var moving = ExpandSingleOrMultiSelectionForMove(pages);
            _ = MovePagesToSectionAsync(moving, dlg.SelectedNotebook, dlg.SelectedSection);
        }
    }

    // ==================== PAGE DOCUMENT LOADING & SAVING ====================

    private void LoadSelectedPageDocument(PageDocument? preloadedDoc = null)
    {
        if (_currentPage == null)
        {
            TxtPageTitle.Text = string.Empty;
            TxtPageDate.Text = string.Empty;
            TxtPageTime.Text = string.Empty;
            TxtPdfBadge.Text = string.Empty;
            TxtWindowTitle.Text = "BetterNotes";
            _canvas.LoadDocument(new PageDocument());
            return;
        }

        _isLoadingUi = true;
        try
        {
            TxtPageTitle.Text = _currentPage.Title;
            var localCreated = _currentPage.CreatedAtUtc.ToLocalTime();
            TxtPageDate.Text = localCreated.ToString("D", AppLocalization.CurrentCulture);
            TxtPageTime.Text = localCreated.ToString("HH:mm", AppLocalization.CurrentCulture);
            TxtWindowTitle.Text = $"{_currentPage.Title}  -  BetterNotes";

            var doc = preloadedDoc ?? _repository.LoadPageDocument(_currentPage.Id);
            _canvas.LoadDocument(doc);
            _widgetsLayer.BindDocument(doc, _canvas.Camera);
            ApplyPagePaperTheme(doc.PagePaperColorArgb);
            UpdatePdfBadge(doc);
            TxtSaveStatus.Text = "Saved";
            _hasUnsavedChanges = false;
            MigrateLegacyPdfsInBackground(_currentPage.Id, doc);

            string activeQuery = TxtSearchPages.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(activeQuery))
            {
                if (_searchScope == SearchScope.Page)
                {
                    LaunchSearchFromUi(activeQuery);
                }
                else
                {
                    // Keep the ongoing Section/Notebook scan running untouched — just highlight this newly opened page!
                    // Pass FTS-matched PDF page indices directly so pdfium.dll only opens matching pages!
                    var snap = CreateCurrentPageSnapshot();
                    if (snap != null)
                    {
                        _currentPageSearchFinished = false;
                        var matchedPdfs = _searchPageSummaries.TryGetValue(_currentPage.Id, out var existingSum)
                            ? existingSum.MatchedPdfPages
                            : null;
                        _searchEngine.RequestHighlightForOpenedPage(
                            _activeSearchGen, activeQuery, _appSettings.EnableHandwritingSearch, snap, matchedPdfs);
                    }
                }
            }

            // Remember last opened notebook/section/page asynchronously (debounced so rapid page switching never stalls on SQLite!)
            if (_linkPickerSession == null && _currentNotebook != null && _currentSection != null)
            {
                if (_appSettings.LastOpenedNotebookId != _currentNotebook.Id ||
                    _appSettings.LastOpenedSectionId != _currentSection.Id ||
                    _appSettings.LastOpenedPageId != _currentPage.Id)
                {
                    _appSettings.LastOpenedNotebookId = _currentNotebook.Id;
                    _appSettings.LastOpenedSectionId = _currentSection.Id;
                    _appSettings.LastOpenedPageId = _currentPage.Id;
                    ScheduleSaveLastOpenedSettings();
                }
            }
            else if (_linkPickerSession != null)
            {
                TxtLinkPickerPrompt.Text = $"📍 Target: \"{_currentPage.Title}\" — scroll to spot, then click OK";
            }
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void ScheduleSaveLastOpenedSettings()
    {
        _saveLastOpenedCts?.Cancel();
        var cts = new CancellationTokenSource();
        _saveLastOpenedCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token);
                if (!token.IsCancellationRequested)
                {
                    _repository.SaveAppSettings(_appSettings);
                }
            }
            catch { }
        }, token);
    }

    private void MigrateLegacyPdfsInBackground(string pageId, PageDocument doc)
    {
        var legacyPdfs = doc.PdfPlacements
            .Where(p => string.IsNullOrWhiteSpace(p.EmbeddedAssetId) &&
                        !string.IsNullOrWhiteSpace(p.FilePath) &&
                        File.Exists(p.FilePath))
            .Select(p => (p.Id, p.FilePath))
            .ToList();

        if (legacyPdfs.Count == 0) return;

        _ = Task.Run(() =>
        {
            var embeddedMap = new Dictionary<string, string>();
            foreach (var (placementId, path) in legacyPdfs)
            {
                try
                {
                    string? assetId = _repository.EmbedPdfForPage(pageId, path);
                    if (!string.IsNullOrWhiteSpace(assetId))
                    {
                        embeddedMap[placementId] = assetId;
                    }
                }
                catch { }
            }

            if (embeddedMap.Count == 0) return;

            Dispatcher.BeginInvoke(() =>
            {
                if (_currentPage?.Id == pageId)
                {
                    bool changed = false;
                    foreach (var pdf in _canvas.Document.PdfPlacements)
                    {
                        if (embeddedMap.TryGetValue(pdf.Id, out var assetId) && string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                        {
                            pdf.EmbeddedAssetId = assetId;
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        _repository.SavePageDocument(_canvas.Document);
                    }
                }
                else
                {
                    var latest = _repository.LoadPageDocument(pageId);
                    bool changed = false;
                    foreach (var pdf in latest.PdfPlacements)
                    {
                        if (embeddedMap.TryGetValue(pdf.Id, out var assetId) && string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                        {
                            pdf.EmbeddedAssetId = assetId;
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        _repository.SavePageDocument(latest);
                    }
                }
            });
        });
    }

    private void UpdatePdfBadge(PageDocument doc)
    {
        if (doc.PdfPlacements.Count == 0)
        {
            TxtPdfBadge.Text = string.Empty;
            BtnFocusPdf.Visibility = Visibility.Collapsed;
            BtnRemovePdf.Visibility = Visibility.Collapsed;
            return;
        }

        int totalPages = doc.PdfPlacements.Sum(p => p.Pages.Count);
        string names = string.Join(", ", doc.PdfPlacements.Select(p => p.DisplayName));
        TxtPdfBadge.Text = $"📄 {names} ({totalPages} pages)";
        BtnFocusPdf.Visibility = Visibility.Visible;
        BtnRemovePdf.Visibility = Visibility.Visible;
    }

    private void ScheduleAutoSave()
    {
        if (_currentPage == null) return;
        _hasUnsavedChanges = true;
        TxtSaveStatus.Text = "Saving...";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void SaveCurrentPageNow(bool commitTextEdit = true)
    {
        if (_currentPage == null || !_hasUnsavedChanges) return;
        if (_currentNotebook != null && _repository.IsNotebookReadOnlyNewerSchema(_currentNotebook.Id))
        {
            _hasUnsavedChanges = false;
            TxtSaveStatus.Text = "Read-only (update required)";
            return;
        }
        if (_canvas.Document.PageId != _currentPage.Id)
        {
            _hasUnsavedChanges = false;
            return;
        }
        if (commitTextEdit)
        {
            _canvas.CommitActiveTextEdit();
        }
        else
        {
            _canvas.SyncActiveTextEdit();
        }
        _widgetsLayer.FlushRunningStopwatchesToModels();
        _canvas.SyncCameraToDocument();
        try
        {
            _repository.SavePageDocument(_canvas.Document);
            _currentPage.UpdatedAtUtc = DateTime.UtcNow;
            _hasUnsavedChanges = false;
            TxtSaveStatus.Text = "Saved";
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Transient lock (e.g. OneDrive syncing the .notes file) — keep dirty flag and retry cleanly instead of crashing!
            _hasUnsavedChanges = true;
            TxtSaveStatus.Text = "File busy — retrying save...";
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
            _ = ex;
        }
    }

    private async Task PollMultiUserSyncAsync()
    {
        if (_isSyncPolling || _hasFlushedOnShutdown) return;
        _isSyncPolling = true;
        try
        {
            // Flush any pending local edits first so local LWW versions are stamped before applying remote deltas
            if (_hasUnsavedChanges && !_canvas.IsActivelyInteracting && _currentPage != null)
            {
                SaveCurrentPageNow(commitTextEdit: false);
            }

            var results = await Task.Run(() => _repository.PollSyncUpdates(allowIdleCanonicalFlush: true));
            if (_hasFlushedOnShutdown) return;

            bool anyRemoteOps = false;
            int totalConflictsMerged = 0;
            bool anyHierarchyChanged = false;
            bool currentPageChanged = false;

            foreach (var res in results)
            {
                if (res.AppliedRemoteOps > 0) anyRemoteOps = true;
                totalConflictsMerged += res.MergedConflictCopies;
                if (res.HierarchyChanged) anyHierarchyChanged = true;
                if (_currentPage != null && res.ChangedPageIds.Contains(_currentPage.Id))
                {
                    currentPageChanged = true;
                }
            }

            if (anyHierarchyChanged)
            {
                ReloadHierarchyAndSelect(_currentNotebook?.Id, _currentSection?.Id, _currentPage?.Id);
            }
            else if (currentPageChanged && _currentPage != null && !_canvas.IsActivelyInteracting)
            {
                double panX = _canvas.Camera.PanX;
                double panY = _canvas.Camera.PanY;
                double zoom = _canvas.Camera.Zoom;
                var mergedDoc = _repository.LoadPageDocument(_currentPage.Id);
                mergedDoc.CameraPanX = panX;
                mergedDoc.CameraPanY = panY;
                mergedDoc.CameraZoom = zoom;
                _canvas.LoadDocument(mergedDoc);
                _widgetsLayer.BindDocument(mergedDoc, _canvas.Camera);
            }

            if (totalConflictsMerged > 0)
            {
                TxtSaveStatus.Text = "Merged OneDrive conflict copy";
            }
            else if (anyRemoteOps)
            {
                TxtSaveStatus.Text = "Synced";
            }
        }
        catch { }
        finally
        {
            _isSyncPolling = false;
        }
    }

    private void EmergencyFlushOnExitOrCrash(bool isCrash)
    {
        if (_hasFlushedOnShutdown && !isCrash) return;
        _hasFlushedOnShutdown = true;

        try { _autoSaveTimer.Stop(); } catch { }
        try { _syncPollTimer.Stop(); } catch { }

        try
        {
            if (Dispatcher.CheckAccess())
            {
                bool anyRunningSw = _widgetsLayer?.FlushRunningStopwatchesToModels() == true;
                if (_currentPage != null && (_hasUnsavedChanges || anyRunningSw))
                {
                    if (anyRunningSw) _hasUnsavedChanges = true;
                    SaveCurrentPageNow(commitTextEdit: !isCrash);
                }
            }
        }
        catch { }

        try
        {
            if (isCrash)
            {
                _repository.FlushAllNotebooksToCanonicalFiles();
            }
            else
            {
                _repository.ShutdownSync();
            }
        }
        catch { }
    }

    // ==================== CANVAS EVENTS ====================

    private void OnCanvasDocumentModified()
    {
        ScheduleAutoSave();
        UpdatePdfBadge(_canvas.Document);
        ScheduleLiveInkIndex();
    }

    private void OnCanvasCameraChanged()
    {
        SyncTitleHeaderTransform();
        ScheduleAutoSave();
    }

    private void SyncTitleHeaderTransform()
    {
        TitleHeaderTransform.X = _canvas.Camera.PanX;
        TitleHeaderTransform.Y = _canvas.Camera.PanY;
        _widgetsLayer.SyncLayout();
    }

    private void OnCanvasHistoryChanged()
    {
        BtnQuickUndo.IsEnabled = _canvas.History.CanUndo;
        BtnQuickRedo.IsEnabled = _canvas.History.CanRedo;
    }

    // ==================== RIBBON TABS & TOOL ACTIONS ====================

    private void MenuTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tabName) return;
        SwitchRibbonTab(tabName);
    }

    private void SwitchRibbonTab(string tabName)
    {
        _activeRibbonTab = tabName;
        var activeStyle = (Style)FindResource("ActiveMenuTabButtonStyle");
        var normalStyle = (Style)FindResource("MenuTabButtonStyle");

        TabHome.Style = tabName == "Home" ? activeStyle : normalStyle;
        TabInsert.Style = tabName == "Insert" ? activeStyle : normalStyle;
        TabDraw.Style = tabName == "Draw" ? activeStyle : normalStyle;
        TabView.Style = tabName == "View" ? activeStyle : normalStyle;
        TabText.Style = tabName == "Text" ? activeStyle : normalStyle;

        RibbonHome.Visibility = tabName == "Home" ? Visibility.Visible : Visibility.Collapsed;
        RibbonInsert.Visibility = tabName == "Insert" ? Visibility.Visible : Visibility.Collapsed;
        RibbonDraw.Visibility = tabName == "Draw" ? Visibility.Visible : Visibility.Collapsed;
        RibbonView.Visibility = tabName == "View" ? Visibility.Visible : Visibility.Collapsed;
        RibbonText.Visibility = tabName == "Text" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentPageNow();

        var dlg = new OpenFileDialog
        {
            Title = "Import BetterNotes or OneNote File",
            Filter = "All Supported Notes (*.notes;*.one;*.onepkg)|*.notes;*.one;*.onepkg|BetterNotes File (*.notes)|*.notes|OneNote File (*.one;*.onepkg)|*.one;*.onepkg|All Files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(_repository.DefaultNotebooksFolder) ? _repository.DefaultNotebooksFolder : null
        };

        if (dlg.ShowDialog(this) != true) return;
        HandleExternalNotesFile(dlg.FileName, forceImportDialog: true);
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNotebook == null) return;
        _ = OpenExportDialogForScopeAsync(_currentNotebook, _currentSection, _currentPage, ExportScope.Notebook);
    }

    private void BtnSwitchToDraw_Click(object sender, RoutedEventArgs e)
    {
        SwitchRibbonTab("Draw");
        var pen = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Pen) ?? _drawingTools.FirstOrDefault();
        if (pen != null) SelectDrawingToolPreset(pen, openPopup: false);
    }

    private void BtnTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<CanvasTool>(btn.Tag?.ToString(), out var tool))
        {
            var displayedTool = _temporaryRibbonToolOverride ?? _deviceToolState.ActiveSelection.Tool;
            if (tool == CanvasTool.LaserPointer && displayedTool == CanvasTool.LaserPointer)
            {
                OpenLaserOptionsPopup(BtnToolLaser);
                return;
            }
            SetNonGalleryTool(tool);
        }
    }

    private void BtnLaserDropdown_Click(object sender, RoutedEventArgs e)
    {
        OpenLaserOptionsPopup(BtnToolLaser);
    }

    private void BtnLaserDropdown_RightClick(object sender, MouseButtonEventArgs e)
    {
        OpenLaserOptionsPopup(BtnToolLaser);
        e.Handled = true;
    }

    private void OpenLaserOptionsPopup(UIElement anchor)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildLaserPointerPopup(
            _canvas.LaserColorArgb,
            _canvas.LaserHoldAfterLift,
            onColorSelected: argb =>
            {
                _canvas.LaserColorArgb = argb;
                _appSettings.LaserColorArgb = argb;
                _repository.SaveAppSettings(_appSettings);
                SetNonGalleryTool(CanvasTool.LaserPointer);
                OpenLaserOptionsPopup(anchor);
            },
            onRequestCustomColor: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(_canvas.LaserColorArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = 0xFF000000u | (dlg.SelectedArgb & 0x00FFFFFFu);
                    _canvas.LaserColorArgb = argb;
                    _appSettings.LaserColorArgb = argb;
                    _repository.SaveAppSettings(_appSettings);
                    SetNonGalleryTool(CanvasTool.LaserPointer);
                    OpenLaserOptionsPopup(anchor);
                }
            },
            onHoldModeChanged: holdAfterLift =>
            {
                _canvas.LaserHoldAfterLift = holdAfterLift;
                _appSettings.LaserHoldAfterLift = holdAfterLift;
                _repository.SaveAppSettings(_appSettings);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void BtnToolSelect_Click(object sender, RoutedEventArgs e)
    {
        var displayedTool = _temporaryRibbonToolOverride ?? _deviceToolState.ActiveSelection.Tool;
        if (displayedTool == CanvasTool.Select)
        {
            OpenSelectionModePopup(BtnToolSelect);
        }
        else
        {
            SetNonGalleryTool(CanvasTool.Select);
        }
    }

    private void BtnToolSelect_RightClick(object sender, MouseButtonEventArgs e)
    {
        OpenSelectionModePopup(BtnToolSelect);
        e.Handled = true;
    }

    private void BtnSelectModeDropdown_Click(object sender, RoutedEventArgs e)
    {
        OpenSelectionModePopup(BtnToolSelect);
    }

    private void OpenSelectionModePopup(UIElement anchor)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildSelectionModePopup(
            _canvas.SelectionMode,
            mode =>
            {
                ToolConfigPopup.IsOpen = false;
                _deviceToolState.SetSelectionModeForActiveDevice(mode);
                _canvas.SelectionMode = mode;
                UpdateSelectionToolButtonVisual();
            },
            selectAllLayers: _appSettings.SelectAllLayers,
            onSelectAllLayersChanged: allLayers =>
            {
                _appSettings.SelectAllLayers = allLayers;
                _canvas.SelectAllLayers = allLayers;
                _repository.SaveAppSettings(_appSettings);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void OpenSelectionColorPopup(UIElement anchor, uint currentColorArgb)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        var (hasStrokes, curThickness, isHighlighter, curLineStyle) = _canvas.GetPrimarySelectedStrokeStyle();
        var paletteList = GetCustomPaletteList(isHighlighter);

        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildSelectionColorPopup(
            currentColorArgb,
            paletteList,
            onColorSelected: (argb, isCustom) =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelection(argb, useExactAlpha: isCustom);
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    byte alpha = isHighlighter ? (byte)0x80 : (byte)0xFF;
                    uint argb = DrawingToolPreset.MakeArgb(alpha, col.R, col.G, col.B);
                    AddCustomPaletteColor(argb, isHighlighter);
                    _canvas.RecolorSelection(argb, useExactAlpha: isHighlighter);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(currentColorArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = dlg.SelectedArgb;
                    AddCustomPaletteColor(argb, isHighlighter);
                    _canvas.RecolorSelection(argb, useExactAlpha: true);
                }
            },
            title: hasStrokes ? "Selection Style & Colour" : "Selection Colour",
            currentThickness: hasStrokes ? curThickness : null,
            isHighlighterThickness: isHighlighter,
            onThicknessSelected: hasStrokes ? t => _canvas.RestyleSelectionThickness(t) : null,
            currentLineStyle: hasStrokes ? curLineStyle : null,
            onLineStyleSelected: hasStrokes ? st => _canvas.RestyleSelectionLineStyle(st) : null,
            onEditCustomColor: oldArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(oldArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint newArgb = dlg.SelectedArgb;
                    ReplaceCustomPaletteColor(oldArgb, newArgb, isHighlighter);
                    _canvas.RecolorSelection(newArgb, useExactAlpha: true);
                    OpenSelectionColorPopup(anchor, newArgb);
                }
                else
                {
                    OpenSelectionColorPopup(anchor, currentColorArgb);
                }
            },
            onDeleteCustomColor: targetArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                RemoveCustomPaletteColor(targetArgb, isHighlighter);
                OpenSelectionColorPopup(anchor, currentColorArgb);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void OpenShapeFillColorPopup(UIElement anchor, uint currentFillArgb)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildSelectionColorPopup(
            currentFillArgb,
            _penCustomColors,
            onColorSelected: (argb, _) =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedShapeFill(argb);
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    uint argb = DrawingToolPreset.MakeArgb(255, col.R, col.G, col.B);
                    AddCustomPaletteColor(argb, isMarker: false);
                    _canvas.RecolorSelectedShapeFill(argb);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint initial = (currentFillArgb >> 24) == 0 ? 0x803B82F6u : currentFillArgb;
                var dlg = new RgbaColorPickerWindow(initial) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = dlg.SelectedArgb;
                    AddCustomPaletteColor(argb, isMarker: (argb >> 24) < 0xFF);
                    _canvas.RecolorSelectedShapeFill(argb);
                }
            },
            title: "Shape Fill Colour",
            allowNoColor: true,
            onNoColor: () =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedShapeFill(0x00000000);
            },
            onEditCustomColor: oldArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(oldArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint newArgb = dlg.SelectedArgb;
                    ReplaceCustomPaletteColor(oldArgb, newArgb, isMarker: false);
                    _canvas.RecolorSelectedShapeFill(newArgb);
                    OpenShapeFillColorPopup(anchor, newArgb);
                }
                else
                {
                    OpenShapeFillColorPopup(anchor, currentFillArgb);
                }
            },
            onDeleteCustomColor: targetArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                RemoveCustomPaletteColor(targetArgb, isMarker: false);
                OpenShapeFillColorPopup(anchor, currentFillArgb);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void OpenTextNoteBoxBackgroundPopup(UIElement anchor, uint currentBgArgb)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildSelectionColorPopup(
            currentBgArgb,
            _penCustomColors,
            onColorSelected: (argb, _) =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedTextNoteBox(argb, null);
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    uint argb = DrawingToolPreset.MakeArgb(255, col.R, col.G, col.B);
                    AddCustomPaletteColor(argb, isMarker: false);
                    _canvas.RecolorSelectedTextNoteBox(argb, null);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint initial = (currentBgArgb >> 24) == 0 ? 0xFFFEF9C3u : currentBgArgb;
                var dlg = new RgbaColorPickerWindow(initial) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = dlg.SelectedArgb;
                    AddCustomPaletteColor(argb, isMarker: (argb >> 24) < 0xFF);
                    _canvas.RecolorSelectedTextNoteBox(argb, null);
                }
            },
            title: "Text Box Background",
            allowNoColor: true,
            noColorLabel: "No Background",
            onNoColor: () =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedTextNoteBox(0x00000000, null);
            },
            onEditCustomColor: oldArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(oldArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint newArgb = dlg.SelectedArgb;
                    ReplaceCustomPaletteColor(oldArgb, newArgb, isMarker: false);
                    _canvas.RecolorSelectedTextNoteBox(newArgb, null);
                    OpenTextNoteBoxBackgroundPopup(anchor, newArgb);
                }
                else
                {
                    OpenTextNoteBoxBackgroundPopup(anchor, currentBgArgb);
                }
            },
            onDeleteCustomColor: targetArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                RemoveCustomPaletteColor(targetArgb, isMarker: false);
                OpenTextNoteBoxBackgroundPopup(anchor, currentBgArgb);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void OpenTextNoteBoxBorderPopup(UIElement anchor, uint currentBorderArgb)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildSelectionColorPopup(
            currentBorderArgb,
            _penCustomColors,
            onColorSelected: (argb, _) =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedTextNoteBox(null, argb);
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    uint argb = DrawingToolPreset.MakeArgb(255, col.R, col.G, col.B);
                    AddCustomPaletteColor(argb, isMarker: false);
                    _canvas.RecolorSelectedTextNoteBox(null, argb);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint initial = (currentBorderArgb >> 24) == 0 ? 0xFF64748Bu : currentBorderArgb;
                var dlg = new RgbaColorPickerWindow(initial) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint argb = dlg.SelectedArgb;
                    AddCustomPaletteColor(argb, isMarker: (argb >> 24) < 0xFF);
                    _canvas.RecolorSelectedTextNoteBox(null, argb);
                }
            },
            title: "Text Box Border",
            allowNoColor: true,
            noColorLabel: "No Border",
            onNoColor: () =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.RecolorSelectedTextNoteBox(null, 0x00000000);
            },
            onEditCustomColor: oldArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                var dlg = new RgbaColorPickerWindow(oldArgb) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint newArgb = dlg.SelectedArgb;
                    ReplaceCustomPaletteColor(oldArgb, newArgb, isMarker: false);
                    _canvas.RecolorSelectedTextNoteBox(null, newArgb);
                    OpenTextNoteBoxBorderPopup(anchor, newArgb);
                }
                else
                {
                    OpenTextNoteBoxBorderPopup(anchor, currentBorderArgb);
                }
            },
            onDeleteCustomColor: targetArgb =>
            {
                ToolConfigPopup.IsOpen = false;
                RemoveCustomPaletteColor(targetArgb, isMarker: false);
                OpenTextNoteBoxBorderPopup(anchor, currentBorderArgb);
            },
            currentBorderThickness: _canvas.GetPrimarySelectedTextNoteBorderThickness(),
            onBorderThicknessSelected: t =>
            {
                _canvas.RestyleSelectedTextNoteBoxChrome(t, null);
                OpenTextNoteBoxBorderPopup(anchor, _canvas.GetPrimarySelectedTextNoteBoxBorderArgb());
            },
            currentCornerRadius: _canvas.GetPrimarySelectedTextNoteCornerRadius(),
            onCornerRadiusSelected: r =>
            {
                _canvas.RestyleSelectedTextNoteBoxChrome(null, r);
                OpenTextNoteBoxBorderPopup(anchor, _canvas.GetPrimarySelectedTextNoteBoxBorderArgb());
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void UpdateSelectionToolButtonVisual()
    {
        var mode = _canvas.SelectionMode;
        BtnToolSelect.Content = DrawingToolUiBuilder.BuildSelectionToolButtonContent(mode);
        BtnToolSelect.ToolTip = AppLocalization.L(mode == CanvasSelectionMode.Lasso
            ? "Lasso Select (4) — Draw a shape to select completely surrounded objects (Click ⌄ for Rectangle)"
            : "Rectangle Select (4) — Drag a rectangle to select objects (Click ⌄ for Lasso)");
    }

    private void BtnLineStyle_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = BtnLineStyle;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildLineStylePopup(_canvas.ActiveLineStyle, style =>
        {
            ToolConfigPopup.IsOpen = false;
            _canvas.ActiveLineStyle = style;
            UpdateLineStyleButtonVisual();
        });
        ToolConfigPopup.IsOpen = true;
    }

    private void UpdateLineStyleButtonVisual()
    {
        var style = _canvas.ActiveLineStyle;
        BtnLineStyle.Content = DrawingToolUiBuilder.BuildLineStyleButtonContent(style);
        BtnLineStyle.Style = (Style)FindResource(style != StrokeLineStyle.Solid
            ? "ActiveRibbonToolButtonStyle"
            : "RibbonToolButtonStyle");

        string label = style switch
        {
            StrokeLineStyle.Dots => "Dots",
            StrokeLineStyle.TightDash => "Tight Dashes",
            StrokeLineStyle.MediumDash => "Medium Dashes",
            StrokeLineStyle.WideDash => "Half & Half Dashes",
            _ => "Solid Line"
        };
        BtnLineStyle.ToolTip = $"Line Style: {label} (applies to Pens & Markers)";
    }

    private void BtnShapes_Click(object sender, RoutedEventArgs e)
    {
        OpenShapesPopup(BtnShapes);
    }

    private void OpenShapesPopup(UIElement anchor)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        var displayedTool = _temporaryRibbonToolOverride ?? _deviceToolState.ActiveSelection.Tool;
        CanvasShapeKind? currentShape = displayedTool == CanvasTool.Shape ? _canvas.ActiveShapeKind : null;

        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildShapesPopup(
            currentShape,
            _canvas.LockShapeDrawingMode,
            _canvas.SnapShapeToGrid,
            onSelectShape: kind =>
            {
                ToolConfigPopup.IsOpen = false;
                SelectShapeKind(kind);
            },
            onToggleLockMode: () =>
            {
                _canvas.LockShapeDrawingMode = !_canvas.LockShapeDrawingMode;
                OpenShapesPopup(anchor);
            },
            onToggleSnapToGrid: () =>
            {
                _canvas.SnapShapeToGrid = !_canvas.SnapShapeToGrid;
                OpenShapesPopup(anchor);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void SelectShapeKind(CanvasShapeKind kind)
    {
        _canvas.CommitActiveTextEdit();
        _temporaryRibbonToolOverride = null;

        var activeSel = _deviceToolState.ActiveSelection;
        if (activeSel.Tool != CanvasTool.Shape)
        {
            _toolBeforeShape = (activeSel.Tool, activeSel.PresetId);
        }

        var inkPreset = ResolveShapeInkPreset(activeSel.PresetId);
        if (inkPreset != null)
        {
            _lastShapeInkPresetId = inkPreset.Id;
            _canvas.ApplyShapeDrawingPreset(inkPreset);
        }

        _canvas.ActiveShapeKind = kind;
        _deviceToolState.SetToolForActiveDevice(CanvasTool.Shape, presetId: inkPreset?.Id);
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void OnCanvasShapePlacementCompleted()
    {
        if (_canvas.LockShapeDrawingMode) return;

        if (_toolBeforeShape is { } prev && prev.Tool != CanvasTool.Shape)
        {
            _deviceToolState.SetToolForActiveDevice(prev.Tool, prev.PresetId);
        }
        else
        {
            var inkPreset = ResolveShapeInkPreset(_lastShapeInkPresetId);
            var fallbackTool = inkPreset?.Kind == DrawingToolKind.Highlighter ? CanvasTool.Highlighter : CanvasTool.Pen;
            _deviceToolState.SetToolForActiveDevice(fallbackTool, inkPreset?.Id);
        }
        _toolBeforeShape = null;
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void UpdateShapesButtonVisual()
    {
        BtnShapes.Content = DrawingToolUiBuilder.BuildShapesButtonContent();
    }

    private void SetNonGalleryTool(CanvasTool tool)
    {
        if (tool == CanvasTool.Snapshot)
        {
            _canvas.CommitActiveTextEdit();
            ToolConfigPopup.IsOpen = false;
            AddToolPopup.IsOpen = false;
            _isSnapshotArmed = !_isSnapshotArmed;
            ApplyActiveDeviceSelectionToCanvasAndRibbon();
            SnapshotArmedBanner.Visibility = _isSnapshotArmed ? Visibility.Visible : Visibility.Collapsed;
            _canvas.Cursor = _isSnapshotArmed ? Cursors.Cross : Cursors.Arrow;
            return;
        }

        _isSnapshotArmed = false;
        SnapshotArmedBanner.Visibility = Visibility.Collapsed;
        if (tool != CanvasTool.Text)
        {
            _canvas.CommitActiveTextEdit();
        }
        ToolConfigPopup.IsOpen = false;
        AddToolPopup.IsOpen = false;
        _temporaryRibbonToolOverride = null;
        _deviceToolState.SetToolForActiveDevice(tool, presetId: null);
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void UpdateNonGalleryToolHighlights()
    {
        var activeRibbon = (Style)FindResource("ActiveRibbonToolButtonStyle");
        var normalRibbon = (Style)FindResource("RibbonToolButtonStyle");
        var displayedTool = _isSnapshotArmed
            ? CanvasTool.Snapshot
            : (_temporaryRibbonToolOverride ?? _deviceToolState.ActiveSelection.Tool);

        BtnToolSelect.Style = displayedTool == CanvasTool.Select ? activeRibbon : normalRibbon;
        BtnToolText.Style = displayedTool == CanvasTool.Text ? activeRibbon : normalRibbon;
        BtnToolPan.Style = displayedTool == CanvasTool.Pan ? activeRibbon : normalRibbon;
        BtnToolSelectText.Style = displayedTool == CanvasTool.SelectText ? activeRibbon : normalRibbon;
        BtnShapes.Style = displayedTool == CanvasTool.Shape ? activeRibbon : normalRibbon;
        BtnToolLaser.Style = displayedTool == CanvasTool.LaserPointer ? activeRibbon : normalRibbon;
        BtnToolSnapshot.Style = displayedTool == CanvasTool.Snapshot ? activeRibbon : normalRibbon;
        BtnInsertSnapshot.Style = displayedTool == CanvasTool.Snapshot ? activeRibbon : normalRibbon;
        BtnToggleRuler.Style = _canvas.IsRulerVisible ? activeRibbon : normalRibbon;
    }

    private void BtnFormatBackground_Click(object sender, RoutedEventArgs e)
    {
        var anchor = sender as UIElement ?? BtnFormatBackground;
        OpenFormatBackgroundPopup(anchor);
    }

    private void OpenFormatBackgroundPopup(UIElement anchor)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        var doc = _canvas.Document;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildFormatBackgroundPopup(
            doc.Background,
            doc.BackgroundSpacing,
            doc.BackgroundLineColorArgb,
            onSelectPattern: (bg, spacing) =>
            {
                _canvas.SetBackground(bg, spacing);
            },
            onSelectLineColor: argb =>
            {
                _canvas.SetBackgroundLineColor(argb);
            },
            onRequestEyedropper: () =>
            {
                ToolConfigPopup.IsOpen = false;
                var picker = new ScreenColorPickerWindow();
                if (picker.ShowDialog() == true && picker.PickedColor is { } col)
                {
                    uint argb = DrawingToolPreset.MakeArgb(255, col.R, col.G, col.B);
                    _canvas.SetBackgroundLineColor(argb);
                    OpenFormatBackgroundPopup(anchor);
                }
            },
            onRequestCustomRgba: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint current = doc.BackgroundLineColorArgb == 0 ? 0xFF93C5FDu : doc.BackgroundLineColorArgb;
                var dlg = new RgbaColorPickerWindow(current) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    _canvas.SetBackgroundLineColor(dlg.SelectedArgb);
                    OpenFormatBackgroundPopup(anchor);
                }
            },
            currentPaperColorArgb: doc.PagePaperColorArgb,
            onSelectPaperColor: argb =>
            {
                _canvas.SetPagePaperColor(argb);
                ApplyPagePaperTheme(argb);
                SaveCurrentPageNow(commitTextEdit: false);
                OpenFormatBackgroundPopup(anchor);
            },
            onRequestPaperCustomColor: () =>
            {
                ToolConfigPopup.IsOpen = false;
                uint current = doc.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : doc.PagePaperColorArgb;
                var dlg = new RgbaColorPickerWindow(current) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    uint opaque = 0xFF000000u | (dlg.SelectedArgb & 0x00FFFFFFu);
                    _canvas.SetPagePaperColor(opaque);
                    ApplyPagePaperTheme(opaque);
                    SaveCurrentPageNow(commitTextEdit: false);
                    OpenFormatBackgroundPopup(anchor);
                }
            },
            currentLayout: doc.PageLayout,
            onSelectLayout: layout =>
            {
                _canvas.SetPageLayout(layout);
                SaveCurrentPageNow(commitTextEdit: false);
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e) => SetSidebarVisible(!_sidebarVisible);
    private void BtnToggleFullPage_Click(object sender, RoutedEventArgs e) => SetSidebarVisible(!_sidebarVisible);

    private void SetSidebarVisible(bool visible)
    {
        Point? beforeWidgetsOrigin = null;
        if (WidgetsHost.IsVisible && WidgetsHost.ActualWidth > 0)
        {
            try { beforeWidgetsOrigin = WidgetsHost.TranslatePoint(new Point(0, 0), this); } catch { }
        }

        _sidebarVisible = visible;
        ApplyNavigationLayout();

        // Keep pinned stopwatches & todo lists at the exact same visual screen position when toggling fullscreen!
        if (beforeWidgetsOrigin is Point before)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!WidgetsHost.IsVisible || WidgetsHost.ActualWidth <= 0) return;
                try
                {
                    var after = WidgetsHost.TranslatePoint(new Point(0, 0), this);
                    _widgetsLayer.OffsetPinnedWidgetsBy(before.X - after.X, before.Y - after.Y);
                }
                catch { }
            }, DispatcherPriority.Loaded);
        }
    }

    private void ApplyNavigationLayout()
    {
        _appSettings.EnsureLayoutNormalized();
        _appSettings.NormalizeWidgetDefaults();
        var secPos = _appSettings.SectionsPosition;
        var pgPos = _appSettings.PagesPosition;
        bool sectionsOnTop = secPos == SectionsPanePosition.Top;
        double nbWidth = _appSettings.NotebooksPaneWidth;
        double pgWidth = _appSettings.PagesPaneWidth;

        TopSectionsBar.Visibility = sectionsOnTop && _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        PaneNotebooks.Visibility = !sectionsOnTop && _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        PanePages.Visibility = _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        PagesSettingsFooter.Visibility = sectionsOnTop ? Visibility.Visible : Visibility.Collapsed;

        // Reset column constraints before configuring active layout
        ColLeft.MinWidth = 0; ColLeft.MaxWidth = double.PositiveInfinity;
        ColMid.MinWidth = 0; ColMid.MaxWidth = double.PositiveInfinity;
        ColRight.MinWidth = 0; ColRight.MaxWidth = double.PositiveInfinity;

        if (!_sidebarVisible)
        {
            ColLeft.Width = new GridLength(0);
            ColSplit1.Width = new GridLength(0);
            ColMid.Width = new GridLength(0);
            ColSplit2.Width = new GridLength(0);
            ColRight.Width = new GridLength(1, GridUnitType.Star);
            PaneSplitter1.Visibility = Visibility.Collapsed;
            PaneSplitter2.Visibility = Visibility.Collapsed;
            Grid.SetColumn(WorkspaceContentGrid, 4);
        }
        else if (sectionsOnTop)
        {
            PaneSplitter1.Visibility = Visibility.Visible;
            PaneSplitter2.Visibility = Visibility.Collapsed;
            ColSplit1.Width = new GridLength(4);
            ColSplit2.Width = new GridLength(0);
            ColRight.Width = new GridLength(0);

            if (pgPos == PagesPanePosition.Right)
            {
                // Content (0) | Split1 (1) | Pages (2)
                ColLeft.MinWidth = 240;
                ColLeft.Width = new GridLength(1, GridUnitType.Star);
                ColMid.MinWidth = 140; ColMid.MaxWidth = 520;
                ColMid.Width = new GridLength(pgWidth);
                Grid.SetColumn(WorkspaceContentGrid, 0);
                Grid.SetColumn(PanePages, 2);
                PanePages.BorderThickness = new Thickness(0);
            }
            else
            {
                // Pages (0) | Split1 (1) | Content (2)
                ColLeft.MinWidth = 140; ColLeft.MaxWidth = 520;
                ColLeft.Width = new GridLength(pgWidth);
                ColMid.MinWidth = 240;
                ColMid.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(PanePages, 0);
                Grid.SetColumn(WorkspaceContentGrid, 2);
                PanePages.BorderThickness = new Thickness(0);
            }
        }
        else
        {
            PaneSplitter1.Visibility = Visibility.Visible;
            PaneSplitter2.Visibility = Visibility.Visible;
            ColSplit1.Width = new GridLength(4);
            ColSplit2.Width = new GridLength(4);

            if (secPos == SectionsPanePosition.Left && pgPos == PagesPanePosition.Left)
            {
                // Notebooks (0) | Split1 (1) | Pages (2) | Split2 (3) | Content (4)
                ColLeft.MinWidth = 130; ColLeft.MaxWidth = 480;
                ColLeft.Width = new GridLength(nbWidth);
                ColMid.MinWidth = 140; ColMid.MaxWidth = 520;
                ColMid.Width = new GridLength(pgWidth);
                ColRight.MinWidth = 240;
                ColRight.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(PaneNotebooks, 0);
                Grid.SetColumn(PanePages, 2);
                Grid.SetColumn(WorkspaceContentGrid, 4);
                PaneNotebooks.BorderThickness = new Thickness(0);
                PanePages.BorderThickness = new Thickness(0);
            }
            else if (secPos == SectionsPanePosition.Left && pgPos == PagesPanePosition.Right)
            {
                // Notebooks (0) | Split1 (1) | Content (2) | Split2 (3) | Pages (4)
                ColLeft.MinWidth = 130; ColLeft.MaxWidth = 480;
                ColLeft.Width = new GridLength(nbWidth);
                ColMid.MinWidth = 240;
                ColMid.Width = new GridLength(1, GridUnitType.Star);
                ColRight.MinWidth = 140; ColRight.MaxWidth = 520;
                ColRight.Width = new GridLength(pgWidth);
                Grid.SetColumn(PaneNotebooks, 0);
                Grid.SetColumn(WorkspaceContentGrid, 2);
                Grid.SetColumn(PanePages, 4);
                PaneNotebooks.BorderThickness = new Thickness(0);
                PanePages.BorderThickness = new Thickness(0);
            }
            else if (secPos == SectionsPanePosition.Right && pgPos == PagesPanePosition.Left)
            {
                // Pages (0) | Split1 (1) | Content (2) | Split2 (3) | Notebooks (4)
                ColLeft.MinWidth = 140; ColLeft.MaxWidth = 520;
                ColLeft.Width = new GridLength(pgWidth);
                ColMid.MinWidth = 240;
                ColMid.Width = new GridLength(1, GridUnitType.Star);
                ColRight.MinWidth = 130; ColRight.MaxWidth = 480;
                ColRight.Width = new GridLength(nbWidth);
                Grid.SetColumn(PanePages, 0);
                Grid.SetColumn(WorkspaceContentGrid, 2);
                Grid.SetColumn(PaneNotebooks, 4);
                PanePages.BorderThickness = new Thickness(0);
                PaneNotebooks.BorderThickness = new Thickness(0);
            }
            else
            {
                // Content (0) | Split1 (1) | Pages (2) | Split2 (3) | Notebooks (4)
                ColLeft.MinWidth = 240;
                ColLeft.Width = new GridLength(1, GridUnitType.Star);
                ColMid.MinWidth = 140; ColMid.MaxWidth = 520;
                ColMid.Width = new GridLength(pgWidth);
                ColRight.MinWidth = 130; ColRight.MaxWidth = 480;
                ColRight.Width = new GridLength(nbWidth);
                Grid.SetColumn(WorkspaceContentGrid, 0);
                Grid.SetColumn(PanePages, 2);
                Grid.SetColumn(PaneNotebooks, 4);
                PanePages.BorderThickness = new Thickness(0);
                PaneNotebooks.BorderThickness = new Thickness(0);
            }
        }

        BtnRestoreSidebar.Visibility = _sidebarVisible ? Visibility.Collapsed : Visibility.Visible;
        BtnCanvasExpand.Content = _sidebarVisible ? "⤢" : "⤡";

        if (sectionsOnTop)
        {
            RebuildTopSectionTabs();
        }
    }

    private void PaneSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (!_sidebarVisible) return;
        bool changed = false;

        if (PaneNotebooks.Visibility == Visibility.Visible && PaneNotebooks.ActualWidth >= 120)
        {
            double w = Math.Round(Math.Clamp(PaneNotebooks.ActualWidth, 130.0, 480.0));
            if (Math.Abs(_appSettings.NotebooksPaneWidth - w) >= 1.0)
            {
                _appSettings.NotebooksPaneWidth = w;
                changed = true;
            }
        }

        if (PanePages.Visibility == Visibility.Visible && PanePages.ActualWidth >= 130)
        {
            double w = Math.Round(Math.Clamp(PanePages.ActualWidth, 140.0, 520.0));
            if (Math.Abs(_appSettings.PagesPaneWidth - w) >= 1.0)
            {
                _appSettings.PagesPaneWidth = w;
                changed = true;
            }
        }

        if (changed)
        {
            try { _repository.SaveAppSettings(_appSettings); } catch { }
        }
    }

    private async void BtnInsertPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;

        var dialog = new OpenFileDialog
        {
            Title = "Insert PDF Printout",
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await InsertPdfFileAsync(dialog.FileName);
    }

    private async Task InsertPdfFileAsync(string filePath)
    {
        if (_currentPage == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        string displayName = Path.GetFileName(filePath);
        string targetPageId = _currentPage.Id;

        BtnInsertPdfQuick.IsEnabled = false;
        TxtSaveStatus.Text = $"Indexing & embedding {displayName}...";

        try
        {
            var pageSizesTask = _pdfService.ReadPageSizesAsync(filePath);
            var embedTask = Task.Run(() => _repository.EmbedPdfForPage(targetPageId, filePath));

            var pageSizes = await pageSizesTask;
            if (pageSizes.Count == 0)
            {
                AppDialog.ShowWarning(this, "Insert PDF", "This PDF contains no pages.");
                return;
            }

            string? embeddedAssetId = await embedTask;

            // Place cleanly on the left side of the canvas below the title so infinite space extends to the RIGHT and BOTTOM
            double originX = 40;
            double originY = 92;
            if (_canvas.Document.PdfPlacements.Count > 0)
            {
                var lastBounds = _canvas.Document.PdfPlacements[^1].GetTotalBounds();
                originX = lastBounds.Left;
                originY = lastBounds.Bottom + 96;
            }

            var placement = PdfPlacement.CreateFromPageSizes(
                filePath,
                displayName,
                pageSizes,
                originX: originX,
                originY: originY,
                embeddedAssetId: embeddedAssetId);

            var targetPage = _currentPage;
            string previousTitle = targetPage.Title;
            string? autoTitle = null;
            if (_appSettings.AutoNamePageFromPdf && IsDefaultPageTitle(previousTitle))
            {
                string pdfTitle = Path.GetFileNameWithoutExtension(filePath);
                if (!string.IsNullOrWhiteSpace(pdfTitle))
                {
                    autoTitle = pdfTitle;
                }
            }

            Action? onExecTitle = autoTitle != null
                ? () =>
                {
                    targetPage.Title = autoTitle;
                    _repository.RenamePage(targetPageId, autoTitle);
                    if (_currentPage != null && _currentPage.Id == targetPageId)
                    {
                        _isLoadingUi = true;
                        try
                        {
                            TxtPageTitle.Text = autoTitle;
                            TxtWindowTitle.Text = $"{autoTitle}  -  BetterNotes";
                        }
                        finally
                        {
                            _isLoadingUi = false;
                        }
                    }
                    RebuildPagesList();
                }
                : null;

            Action? onUndoTitle = autoTitle != null
                ? () =>
                {
                    targetPage.Title = previousTitle;
                    _repository.RenamePage(targetPageId, previousTitle);
                    if (_currentPage != null && _currentPage.Id == targetPageId)
                    {
                        _isLoadingUi = true;
                        try
                        {
                            TxtPageTitle.Text = previousTitle;
                            TxtWindowTitle.Text = $"{previousTitle}  -  BetterNotes";
                        }
                        finally
                        {
                            _isLoadingUi = false;
                        }
                    }
                    RebuildPagesList();
                }
                : null;

            _canvas.AddPdfPlacement(placement, onExecTitle, onUndoTitle);

            // Ensure focus is NOT stuck in TxtPageTitle or a disabled button so Ctrl+Z immediately undoes the PDF insert!
            Keyboard.ClearFocus();
            _canvas.Focusable = true;
            _canvas.Focus();

            SaveCurrentPageNow();
        }
        catch (Exception ex)
        {
            AppDialog.ShowError(this, "Insert PDF Error", $"Could not open or embed PDF:\n{ex.Message}");
            TxtSaveStatus.Text = "Error loading PDF";
        }
        finally
        {
            BtnInsertPdfQuick.IsEnabled = true;
        }
    }

    private void MainWindow_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files ||
            files.Length == 0)
        {
            return;
        }

        bool hasSupported = files.Any(f =>
        {
            var kind = DropFileClassifier.Classify(f);
            return kind switch
            {
                DroppedFileKind.OneNote or DroppedFileKind.BetterNotes => true,
                DroppedFileKind.Pdf or DroppedFileKind.Image or DroppedFileKind.Video or DroppedFileKind.Audio => _currentPage != null,
                _ => false
            };
        });

        e.Effects = hasSupported ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void MainWindow_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files ||
            files.Length == 0)
        {
            return;
        }

        bool hasAnySupported = files.Any(DropFileClassifier.IsSupported);
        if (!hasAnySupported)
        {
            return;
        }

        e.Handled = true;

        var dropPt = e.GetPosition(_canvas);
        double baseWx;
        double baseWy;
        if (_canvas.IsVisible &&
            dropPt.X >= 0 && dropPt.Y >= 0 &&
            dropPt.X <= _canvas.ActualWidth && dropPt.Y <= _canvas.ActualHeight)
        {
            (baseWx, baseWy) = _canvas.Camera.ScreenToWorld(dropPt.X, dropPt.Y);
        }
        else
        {
            double cx = _canvas.ActualWidth > 40 ? _canvas.ActualWidth * 0.5 : 400.0;
            double cy = _canvas.ActualHeight > 40 ? _canvas.ActualHeight * 0.5 : 300.0;
            (baseWx, baseWy) = _canvas.Camera.ScreenToWorld(cx, cy);
        }

        int imageDropIndex = 0;

        foreach (string file in files)
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) continue;

            switch (DropFileClassifier.Classify(file))
            {
                case DroppedFileKind.OneNote:
                    await ImportOneNoteFileAsync(file);
                    break;

                case DroppedFileKind.BetterNotes:
                    HandleExternalNotesFile(file, forceImportDialog: false);
                    break;

                case DroppedFileKind.Pdf:
                    if (_currentPage != null)
                    {
                        CloseSettingsView();
                        await InsertPdfFileAsync(file);
                    }
                    break;

                case DroppedFileKind.Image:
                    if (_currentPage != null)
                    {
                        CloseSettingsView();
                        double offset = imageDropIndex * 28.0;
                        if (await TryInsertDroppedImageAsync(file, baseWx + offset, baseWy + offset))
                        {
                            imageDropIndex++;
                        }
                    }
                    break;

                case DroppedFileKind.Video:
                case DroppedFileKind.Audio:
                    if (_currentPage != null)
                    {
                        CloseSettingsView();
                        InsertLocalMediaFile(file, DropFileClassifier.Classify(file) == DroppedFileKind.Audio ? MediaItemKind.Audio : MediaItemKind.Video);
                    }
                    break;
            }
        }
    }

    private async Task<bool> TryInsertDroppedImageAsync(string filePath, double worldX, double worldY)
    {
        if (_currentPage == null) return false;
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(filePath);
            string fileName = Path.GetFileName(filePath);

            using var skDirect = SKImage.FromEncodedData(bytes);
            if (skDirect != null)
            {
                string? assetId = _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, fileName);
                if (!string.IsNullOrWhiteSpace(assetId))
                {
                    _canvas.InsertImage(assetId, fileName, skDirect.Width, skDirect.Height, worldX, worldY);
                    return true;
                }
                return false;
            }

            // Fallback for formats Skia may not decode directly (e.g. .tif/.tiff/.ico): decode via WPF WIC & store as PNG
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame == null) return false;

            using var pngMs = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            encoder.Save(pngMs);
            byte[] pngBytes = pngMs.ToArray();

            string pngName = Path.ChangeExtension(fileName, ".png");
            string? pngAssetId = _repository.EmbedImageBytesForPage(_currentPage.Id, pngBytes, pngName);
            if (!string.IsNullOrWhiteSpace(pngAssetId))
            {
                _canvas.InsertImage(pngAssetId, pngName, frame.PixelWidth, frame.PixelHeight, worldX, worldY);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static bool IsDefaultPageTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        string t = title.Trim();
        return t.Equals("Untitled page", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("Untitled page (", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Untitled", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("New page", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("New page (", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Unbenannte Seite", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("Unbenannte Seite (", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Neue Seite", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Page 1", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Seite 1", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Welcome", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Welcome to BetterNotes", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("Titel", StringComparison.OrdinalIgnoreCase);
    }

    private void BtnFocusPdf_Click(object sender, RoutedEventArgs e) => _canvas.FrameFirstPdfWithRightSpace();

    private void BtnRemovePdf_Click(object sender, RoutedEventArgs e)
    {
        var pdfs = _canvas.Document.PdfPlacements;
        if (pdfs.Count == 0) return;

        if (pdfs.Count == 1)
        {
            _canvas.RemovePdfPlacement(pdfs[0]);
            return;
        }

        var ctx = new ContextMenu();
        if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style menuStyle) ctx.Style = menuStyle;
        var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;

        foreach (var pdf in pdfs.ToList())
        {
            var captured = pdf;
            var mi = new MenuItem
            {
                Header = $"🗑 Remove \"{captured.DisplayName}\" ({captured.Pages.Count} pages)",
                Style = itemStyle
            };
            mi.Click += (_, _) => _canvas.RemovePdfPlacement(captured);
            ctx.Items.Add(mi);
        }

        ctx.Items.Add(new Separator());
        var miAll = new MenuItem { Header = $"🗑 Remove All PDFs ({pdfs.Count})", Style = itemStyle };
        miAll.Click += (_, _) => _canvas.RemoveAllPdfPlacements();
        ctx.Items.Add(miAll);

        ctx.PlacementTarget = BtnRemovePdf;
        ctx.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ctx.IsOpen = true;
    }
    private void BtnUndo_Click(object sender, RoutedEventArgs e) => _canvas.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => _canvas.Redo();
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) => _canvas.ZoomByFactor(1.2);
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) => _canvas.ZoomByFactor(1.0 / 1.2);
    private void BtnZoomReset_Click(object sender, RoutedEventArgs e) => _canvas.ResetView();

    // ==================== NOTEBOOKS, SECTIONS & PAGES CRUD ====================

    private void BtnAddNotebook_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentPageNow();

        string initialFolder = _repository.DefaultNotebooksFolder;
        if (_currentNotebook != null && !string.IsNullOrWhiteSpace(_currentNotebook.FilePath))
        {
            string? nbDir = Path.GetDirectoryName(_currentNotebook.FilePath);
            if (!string.IsNullOrWhiteSpace(nbDir))
            {
                if (_repository.IsNotebookSplitFormat(_currentNotebook.Id))
                {
                    initialFolder = Path.GetDirectoryName(nbDir) ?? nbDir;
                }
                else
                {
                    initialFolder = nbDir;
                }
            }
        }

        var dlg = new NewNotebookDialog($"Notebook {_notebooks.Count + 1}", initialFolder) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        try
        {
            string color = SectionPalette[_notebooks.Count % SectionPalette.Length];
            var nb = _repository.CreateNotebookInFolder(dlg.NotebookName, dlg.FolderPath, color, useSplitSections: true);
            var sec = _repository.CreateSection(nb.Id, "New Section", SectionPalette[(_notebooks.Count + 1) % SectionPalette.Length]);
            var page = _repository.CreatePage(sec.Id, "Untitled page");
            _repository.SavePageDocument(CreateDefaultPageDocument(page.Id));
            CloseSettingsView();
            ReloadHierarchyAndSelect(nb.Id, sec.Id, page.Id);
        }
        catch (Exception ex)
        {
            AppDialog.ShowError(this, "New Notebook", $"Could not create notebook:\n{ex.Message}");
        }
    }

    private void BtnOpenNotebook_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentPageNow();

        var dlg = new OpenFileDialog
        {
            Title = "Open Notebook or Import OneNote File",
            Filter = "All Supported Notes (*.notes;*.one;*.onepkg)|*.notes;*.one;*.onepkg|BetterNotes Notebook (*.notes)|*.notes|OneNote File (*.one;*.onepkg)|*.one;*.onepkg|All Files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(_repository.DefaultNotebooksFolder) ? _repository.DefaultNotebooksFolder : null
        };

        if (dlg.ShowDialog(this) != true) return;
        HandleExternalNotesFile(dlg.FileName, forceImportDialog: false);
    }

    private async void HandleExternalNotesFile(string filePath, bool forceImportDialog)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        if (OneNoteBinaryParser.IsOneNoteFile(filePath))
        {
            await ImportOneNoteFileAsync(filePath);
            return;
        }

        string stage = "inspecting file";
        ImportProgressDialog? progressDlg = null;
        try
        {
            string fileName = Path.GetFileName(filePath);
            progressDlg = new ImportProgressDialog(this, $"Opening {fileName}", "Inspecting notebook file...");
            progressDlg.Show();

            var info = await Task.Run(() => _repository.InspectNotesFile(filePath));
            bool shouldShowImportDialog = forceImportDialog || info.ExportScope is ExportScope.Page or ExportScope.Section;

            if (!shouldShowImportDialog)
            {
                stage = "opening notebook";
                progressDlg.SetIndeterminate($"Opening {fileName}...");
                var nb = await Task.Run(() => _repository.OpenExistingNotebookFile(filePath));
                progressDlg.Close();
                progressDlg = null;
                CloseSettingsView();
                ReloadHierarchyAndSelect(nb.Id, nb.Sections.FirstOrDefault()?.Id, nb.Sections.FirstOrDefault()?.Pages.FirstOrDefault()?.Id);
                CheckNotebookSyncWarnings(nb);
                return;
            }

            progressDlg.Close();
            progressDlg = null;

            var importDlg = new ImportNotesDialog(this, info, _notebooks, _currentNotebook, _currentSection);
            if (importDlg.ShowDialog() != true) return;

            stage = "saving current page";
            SaveCurrentPageNow();
            CloseSettingsView();

            progressDlg = new ImportProgressDialog(this, $"Importing {fileName}", "Importing pages and assets...");
            progressDlg.Show();

            switch (importDlg.SelectedMode)
            {
                case ImportNotesMode.OpenAsStandaloneNotebook:
                {
                    stage = "opening notebook";
                    var nb = await Task.Run(() => _repository.OpenExistingNotebookFile(filePath));
                    progressDlg.Close();
                    progressDlg = null;
                    ReloadHierarchyAndSelect(nb.Id, nb.Sections.FirstOrDefault()?.Id, nb.Sections.FirstOrDefault()?.Pages.FirstOrDefault()?.Id);
                    CheckNotebookSyncWarnings(nb);
                    break;
                }
                case ImportNotesMode.ImportSectionsIntoNotebook:
                {
                    if (importDlg.SelectedNotebook == null) return;
                    string targetNbId = importDlg.SelectedNotebook.Id;
                    stage = $"importing section into \"{importDlg.SelectedNotebook.Name}\"";
                    var importedSections = await Task.Run(() => _repository.ImportSectionsFromNotesFile(filePath, targetNbId));
                    progressDlg.Close();
                    progressDlg = null;
                    var firstSec = importedSections.FirstOrDefault();
                    ReloadHierarchyAndSelect(targetNbId, firstSec?.Id, firstSec?.Pages.FirstOrDefault()?.Id);
                    break;
                }
                case ImportNotesMode.ImportPagesIntoSection:
                {
                    if (importDlg.SelectedNotebook == null || importDlg.SelectedSection == null) return;
                    string targetNbId = importDlg.SelectedNotebook.Id;
                    string targetSecId = importDlg.SelectedSection.Id;
                    stage = $"importing page into \"{importDlg.SelectedNotebook.Name} / {importDlg.SelectedSection.Name}\"";
                    var importedPages = await Task.Run(() => _repository.ImportPagesFromNotesFile(filePath, targetSecId, targetNbId));
                    progressDlg.Close();
                    progressDlg = null;
                    var firstPage = importedPages.FirstOrDefault();
                    ReloadHierarchyAndSelect(targetNbId, firstPage?.SectionId ?? targetSecId, firstPage?.Id);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            try { progressDlg?.Close(); } catch { }
            AppDialog.ShowError(this, "Open / Import Notebook", $"Could not complete {stage}:\n{ex.Message}");
        }
        finally
        {
            try { progressDlg?.Close(); } catch { }
        }
    }

    private async Task ImportOneNoteFileAsync(string filePath)
    {
        if (_isImportingOneNote)
        {
            AppDialog.ShowInfo(this, "Import OneNote File", "Another OneNote import is currently in progress. Please wait for it to finish.");
            return;
        }

        _isImportingOneNote = true;
        string fileName = Path.GetFileName(filePath);
        string previousStatus = TxtSaveStatus.Text;
        TxtSaveStatus.Text = $"Importing {fileName}...";

        ImportProgressDialog? progressDlg = null;
        try
        {
            progressDlg = new ImportProgressDialog(this, $"Importing {fileName}", "Reading OneNote sections and pages...");
            progressDlg.Show();

            var bundle = await RunOnStaThreadAsync(() => OneNoteFileImporter.ImportFile(filePath));

            progressDlg.Close();
            progressDlg = null;

            if (bundle.TotalPageCount == 0)
            {
                string detail = bundle.Warnings.Count > 0
                    ? "\n\nDetails:\n• " + string.Join("\n• ", bundle.Warnings.Take(5))
                    : string.Empty;
                AppDialog.ShowInfo(
                    this,
                    "Import OneNote File",
                    $"No readable pages were found in \"{fileName}\".{detail}");
                TxtSaveStatus.Text = previousStatus;
                return;
            }

            var previewInfo = bundle.ToPreviewNotesFileInfo();
            var importDlg = new ImportNotesDialog(this, previewInfo, _notebooks, _currentNotebook, _currentSection);
            if (importDlg.ShowDialog() != true)
            {
                TxtSaveStatus.Text = previousStatus;
                return;
            }

            SaveCurrentPageNow();

            string? targetNbId = null;
            string? targetSecId = null;
            string? targetPageId = null;
            int pagesImported = 0;

            string? newNbFolder = null;
            if (importDlg.SelectedMode == ImportNotesMode.OpenAsStandaloneNotebook)
            {
                string initialFolder = !string.IsNullOrWhiteSpace(_currentNotebook?.FilePath)
                    ? (Path.GetDirectoryName(_currentNotebook.FilePath) ?? _repository.DefaultNotebooksFolder)
                    : _repository.DefaultNotebooksFolder;
                var newNbDlg = new NewNotebookDialog(bundle.Name, initialFolder) { Owner = this };
                if (newNbDlg.ShowDialog() != true)
                {
                    TxtSaveStatus.Text = previousStatus;
                    return;
                }
                bundle.Name = newNbDlg.NotebookName;
                newNbFolder = newNbDlg.FolderPath;
            }

            progressDlg = new ImportProgressDialog(this, $"Importing {bundle.Name}", $"Importing {bundle.TotalPageCount} page(s)...");
            progressDlg.Show();
            var reporter = new Progress<(int Current, int Total, string Status)>(p =>
            {
                progressDlg?.UpdateProgress(p.Current, p.Total, p.Status);
                TxtSaveStatus.Text = p.Status;
            });

            switch (importDlg.SelectedMode)
            {
                case ImportNotesMode.OpenAsStandaloneNotebook:
                {
                    string folder = newNbFolder!;
                    var res = await Task.Run(() => OneNoteImportWriter.ImportAsNewNotebook(
                        _repository,
                        bundle,
                        folder,
                        ResolveImageDimensions,
                        ResolvePdfPageSizes,
                        reporter));
                    targetNbId = res.NotebookId;
                    targetSecId = res.SectionId;
                    targetPageId = res.PageId;
                    pagesImported = res.PagesImported;
                    break;
                }
                case ImportNotesMode.ImportSectionsIntoNotebook:
                {
                    if (importDlg.SelectedNotebook == null)
                    {
                        TxtSaveStatus.Text = previousStatus;
                        return;
                    }
                    string nbId = importDlg.SelectedNotebook.Id;
                    var res = await Task.Run(() => OneNoteImportWriter.ImportSectionsIntoNotebook(
                        _repository,
                        bundle,
                        nbId,
                        ResolveImageDimensions,
                        ResolvePdfPageSizes,
                        reporter));
                    targetNbId = nbId;
                    targetSecId = res.SectionId;
                    targetPageId = res.PageId;
                    pagesImported = res.PagesImported;
                    break;
                }
                case ImportNotesMode.ImportPagesIntoSection:
                {
                    if (importDlg.SelectedNotebook == null || importDlg.SelectedSection == null)
                    {
                        TxtSaveStatus.Text = previousStatus;
                        return;
                    }
                    string nbId = importDlg.SelectedNotebook.Id;
                    string secId = importDlg.SelectedSection.Id;
                    var res = await Task.Run(() => OneNoteImportWriter.ImportPagesIntoSection(
                        _repository,
                        bundle,
                        secId,
                        ResolveImageDimensions,
                        ResolvePdfPageSizes,
                        reporter));
                    targetNbId = nbId;
                    targetSecId = secId;
                    targetPageId = res.PageId;
                    pagesImported = res.PagesImported;
                    break;
                }
            }

            progressDlg.Close();
            progressDlg = null;

            CloseSettingsView();
            ReloadHierarchyAndSelect(targetNbId, targetSecId, targetPageId);
            TxtSaveStatus.Text = $"Imported {pagesImported} page(s) ({bundle.EngineUsed})";

            if (bundle.Warnings.Count > 0)
            {
                string warnSummary = string.Join("\n• ", bundle.Warnings.Distinct().Take(5));
                AppDialog.ShowInfo(
                    this,
                    "OneNote Import Complete",
                    $"Imported {pagesImported} page(s) from \"{fileName}\" using {bundle.EngineUsed}.\n\nNotes:\n• {warnSummary}");
            }
        }
        catch (Exception ex)
        {
            try { progressDlg?.Close(); } catch { }
            TxtSaveStatus.Text = previousStatus;
            AppDialog.ShowError(this, "Import OneNote File", $"Could not import \"{fileName}\":\n{ex.Message}");
        }
        finally
        {
            _isImportingOneNote = false;
        }
    }

    private static Task<T> RunOnStaThreadAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "BetterNotes.OneNoteImportSta"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static (int Width, int Height)? ResolveImageDimensions(byte[] imageBytes)
    {
        try
        {
            using var ms = new MemoryStream(imageBytes);
            using var codec = SKCodec.Create(ms);
            if (codec != null && codec.Info.Width > 0 && codec.Info.Height > 0)
            {
                return (codec.Info.Width, codec.Info.Height);
            }
        }
        catch { }

        return null;
    }

    private IReadOnlyList<(double WidthPt, double HeightPt)> ResolvePdfPageSizes(byte[] pdfBytes)
    {
        string tempPdf = Path.Combine(Path.GetTempPath(), $"bn_one_size_{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(tempPdf, pdfBytes);
            return _pdfService.ReadPageSizesAsync(tempPdf).GetAwaiter().GetResult();
        }
        catch
        {
            return [];
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
        }
    }

    private void UnlinkNotebook(Notebook nb)
    {
        if (_notebooks.Count <= 1)
        {
            AppDialog.ShowInfo(this, "Remove Notebook", "You must keep at least one open notebook.");
            return;
        }

        _repository.UnlinkNotebook(nb.Id);
        _hasUnsavedChanges = false;
        ReloadHierarchyAndSelect(null, null, null);
    }

    private void RenameNotebook(Notebook nb)
    {
        string? name = PromptText("Rename Notebook", "Notebook name:", nb.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        _repository.RenameNotebook(nb.Id, name.Trim());
        ReloadHierarchyAndSelect(nb.Id, _currentSection?.Id, _currentPage?.Id);
    }

    private void ChangeNotebookColor(Notebook nb)
    {
        var dlg = new ColorChoiceDialog(this, $"Colour for \"{nb.Name}\"", nb.ColorHex);
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.SelectedColorHex))
        {
            _repository.SetNotebookColor(nb.Id, dlg.SelectedColorHex);
            nb.ColorHex = dlg.SelectedColorHex;
            RebuildNotebooksTree();
        }
    }

    private void DeleteNotebook(Notebook nb)
    {
        if (_notebooks.Count <= 1)
        {
            AppDialog.ShowInfo(this, "Delete Notebook", "You must keep at least one notebook.");
            return;
        }

        if (!AppDialog.ConfirmDelete(
                this,
                "Delete Notebook File?",
                $"Permanently delete \"{nb.Name}\" and its .notes file from disk? This cannot be undone.",
                confirmLabel: "Delete File",
                detailText: nb.FilePath))
        {
            return;
        }

        _repository.DeleteNotebook(nb.Id);
        _hasUnsavedChanges = false;
        ReloadHierarchyAndSelect(null, null, null);
    }

    private void BtnAddSection_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNotebook == null) return;
        CreateSectionInNotebook(_currentNotebook);
    }

    private void CreateSectionInNotebook(Notebook nb)
    {
        SaveCurrentPageNow();
        string? name = PromptText("New Section", "Section name:", $"Section {nb.Sections.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;

        string color = SectionPalette[nb.Sections.Count % SectionPalette.Length];
        var sec = _repository.CreateSection(nb.Id, name.Trim(), color);
        var defaultDoc = CreateDefaultPageDocument(string.Empty);
        var page = _repository.CreatePageWithDocument(sec.Id, "Untitled page", defaultDoc);
        sec.Pages.Add(page);
        nb.Sections.Add(sec);
        _collapsedNotebookIds.Remove(nb.Id);
        CloseSettingsView();

        _currentNotebook = nb;
        _currentSection = sec;
        _currentPage = page;
        SetSingleSelectedPage(page);
        RebuildNotebooksTree();
        RebuildPagesList();
        LoadSelectedPageDocument(preloadedDoc: defaultDoc);
    }

    private void RenameSection(Section sec)
    {
        string? name = PromptText("Rename Section", "Section name:", sec.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        string clean = name.Trim();
        _repository.RenameSection(sec.Id, clean);
        sec.Name = clean;
        RebuildNotebooksTree();
    }

    private void ChangeSectionColor(Section sec)
    {
        var dlg = new ColorChoiceDialog(this, $"Colour for \"{sec.Name}\"", sec.ColorHex);
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.SelectedColorHex))
        {
            _repository.SetSectionColor(sec.Id, dlg.SelectedColorHex);
            sec.ColorHex = dlg.SelectedColorHex;
            RebuildNotebooksTree();
        }
    }

    private void DeleteSection(Notebook nb, Section sec)
    {
        if (nb.Sections.Count <= 1)
        {
            AppDialog.ShowInfo(this, "Delete Section", "A notebook must keep at least one section.");
            return;
        }

        if (!AppDialog.ConfirmDelete(
                this,
                "Delete Section?",
                $"Are you sure you want to delete section \"{sec.Name}\" and all {sec.Pages.Count} page(s) inside it?",
                confirmLabel: "Delete Section"))
        {
            return;
        }

        _repository.DeleteSection(sec.Id, deferAssetPrune: true);
        _hasUnsavedChanges = false;
        int secIdx = nb.Sections.FindIndex(s => s.Id == sec.Id);
        if (secIdx >= 0) nb.Sections.RemoveAt(secIdx);

        if (_currentSection?.Id == sec.Id)
        {
            _currentNotebook = nb;
            _currentSection = nb.Sections.Count > 0 ? nb.Sections[Math.Clamp(secIdx, 0, nb.Sections.Count - 1)] : null;
            _currentPage = _currentSection?.Pages.FirstOrDefault();
            SetSingleSelectedPage(_currentPage);
            RebuildNotebooksTree();
            RebuildPagesList();
            LoadSelectedPageDocument();
        }
        else
        {
            RebuildNotebooksTree();
        }
    }

    private void BtnAddPage_Click(object sender, RoutedEventArgs e)
    {
        if (_isPageOperationBusy || _currentSection == null) return;
        SaveCurrentPageNow();
        var defaultDoc = CreateDefaultPageDocument(string.Empty);
        var page = _repository.CreatePageWithDocument(_currentSection.Id, "Untitled page", defaultDoc);
        _currentSection.Pages.Add(page);
        CloseSettingsView();

        _currentPage = page;
        SetSingleSelectedPage(page);
        RebuildPagesList();
        LoadSelectedPageDocument(preloadedDoc: defaultDoc);
        TxtPageTitle.Focus();
        TxtPageTitle.SelectAll();
    }

    private async Task DeletePagesAsync(IReadOnlyList<NotePage> pagesToDelete)
    {
        if (_isPageOperationBusy || _currentSection == null || pagesToDelete.Count == 0) return;

        var sec = _currentSection;
        var deleteSet = new HashSet<string>(pagesToDelete.Select(p => p.Id), StringComparer.Ordinal);
        var toDelete = sec.Pages.Where(p => deleteSet.Contains(p.Id)).ToList();
        if (toDelete.Count == 0) return;

        if (sec.Pages.Count - toDelete.Count < 1)
        {
            AppDialog.ShowInfo(this, "Delete Page", "A section must keep at least one page.");
            return;
        }

        string title = toDelete.Count == 1 ? "Delete Page?" : $"Delete {toDelete.Count} Pages?";
        string body = toDelete.Count == 1
            ? $"Are you sure you want to delete \"{toDelete[0].Title}\"? All notes and drawings on this page will be permanently removed."
            : $"Are you sure you want to delete {toDelete.Count} selected pages? All notes and drawings on these pages will be permanently removed.";
        string confirmLabel = toDelete.Count == 1 ? "Delete Page" : $"Delete {toDelete.Count} Pages";

        if (!AppDialog.ConfirmDelete(this, title, body, confirmLabel: confirmLabel))
        {
            return;
        }

        int firstIdx = sec.Pages.FindIndex(p => deleteSet.Contains(p.Id));
        var ids = toDelete.Select(p => p.Id).ToList();

        _isPageOperationBusy = true;
        try
        {
            if (_currentPage != null && deleteSet.Contains(_currentPage.Id))
            {
                _hasUnsavedChanges = false;
            }

            sec.Pages.RemoveAll(p => deleteSet.Contains(p.Id));
            PageHierarchyService.NormalizeHierarchy(sec.Pages);
            var remainingSnapshot = sec.Pages.ToList();

            await Task.Run(() =>
            {
                _repository.DeletePages(ids, deferAssetPrune: true);
                _repository.SaveSectionPageOrder(remainingSnapshot);
                foreach (var delId in ids) _searchIndexStore.DeletePage(delId);
            });

            if (_currentPage == null || deleteSet.Contains(_currentPage.Id))
            {
                _currentPage = sec.Pages.Count > 0
                    ? sec.Pages[Math.Clamp(firstIdx, 0, sec.Pages.Count - 1)]
                    : null;
            }
            SetSingleSelectedPage(_currentPage);
            RebuildPagesList();
            LoadSelectedPageDocument();
        }
        finally
        {
            _isPageOperationBusy = false;
        }
    }

    private void BtnSortPages_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = BtnSortPages;
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildPageSortPopup(_pageSortMode, mode =>
        {
            ToolConfigPopup.IsOpen = false;
            _pageSortMode = mode;
            BtnSortPages.Style = (Style)FindResource(_pageSortMode != PageSortMode.None
                ? "ActiveRibbonToolButtonStyle"
                : "RibbonToolButtonStyle");
            RebuildPagesList();
        });
        ToolConfigPopup.IsOpen = true;
    }

    private void WireSearchEngineEvents()
    {
        _searchEngine.CurrentPageMatchesReady += (gen, pageId, matches, isFinal) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (gen != _activeSearchGen || _currentPage?.Id != pageId) return;

                bool hadMatchesBefore = _canvas.PdfSearchMatchCount > 0;
                _currentPageSearchFinished = isFinal;
                _canvas.SetPdfSearchMatches(matches, 0, scrollToActive: matches.Count > 0 && !hadMatchesBefore);
                PdfSearchNavPanel.Visibility = Visibility.Visible;
                UpdatePdfSearchCounterUi();
            }, DispatcherPriority.Background);
        };

        _searchEngine.SearchUiBatchReady += batch =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (batch.Generation != _activeSearchGen) return;

                if (batch.ResetExistingSummaries)
                {
                    _searchPageSummaries.Clear();
                }

                for (int i = 0; i < batch.Summaries.Count; i++)
                {
                    var s = batch.Summaries[i];
                    _searchPageSummaries[s.PageId] = s;
                }

                _lastSearchStatus = batch.Status;
                if (batch.Status.IsComplete)
                {
                    _currentPageSearchFinished = true;
                    _searchResultsRefreshTimer.Stop();
                    if (_searchScope != SearchScope.Page)
                    {
                        RebuildPagesList();
                    }
                }
                else if (_searchScope != SearchScope.Page &&
                         (batch.ResetExistingSummaries || batch.Summaries.Count > 0 || !_searchResultsRefreshTimer.IsEnabled))
                {
                    if (batch.ResetExistingSummaries)
                    {
                        _searchResultsRefreshTimer.Stop();
                        RebuildPagesList();
                    }
                    else if (!_searchResultsRefreshTimer.IsEnabled)
                    {
                        _searchResultsRefreshTimer.Start();
                    }
                }
                UpdatePdfSearchCounterUi();
            }, DispatcherPriority.Background);
        };
    }

    private void ScheduleLiveInkIndex()
    {
        if (_currentPage == null || !_appSettings.EnableHandwritingSearch) return;
        _liveInkIndexTimer.Stop();
        _liveInkIndexTimer.Start();
    }

    private void QueueLiveInkIndexForCurrentPage()
    {
        var snap = CreateCurrentPageSnapshot();
        if (snap == null) return;
        _searchEngine.QueueLivePageIndex(snap, _appSettings.EnableHandwritingSearch);
    }

    private OpenPageSnapshot? CreateCurrentPageSnapshot()
    {
        if (_currentPage == null || _currentSection == null || _currentNotebook == null) return null;
        return NotebookSearchEngine.CreateOpenPageSnapshot(
            _canvas.Document,
            _currentSection.Id,
            _currentNotebook.Id,
            _currentPage.Title,
            _currentPage.UpdatedAtUtc.Ticks);
    }

    private void BtnSearchScopeOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var nextScope = tag switch
        {
            "Section" => SearchScope.Section,
            "Notebook" => SearchScope.Notebook,
            _ => SearchScope.Page
        };
        SetSearchScope(nextScope);
    }

    private void SetSearchScope(SearchScope scope)
    {
        if (_searchScope == scope) return;
        _searchScope = scope;

        var activeStyle = (Style)FindResource("ActiveRibbonToolButtonStyle");
        var normalStyle = (Style)FindResource("RibbonToolButtonStyle");
        var mutedBrush = (Brush)FindResource("TextMutedDark");
        var primaryBrush = (Brush)FindResource("TextPrimaryDark");

        BtnScopePage.Style = scope == SearchScope.Page ? activeStyle : normalStyle;
        BtnScopePage.Foreground = scope == SearchScope.Page ? primaryBrush : mutedBrush;

        BtnScopeSection.Style = scope == SearchScope.Section ? activeStyle : normalStyle;
        BtnScopeSection.Foreground = scope == SearchScope.Section ? primaryBrush : mutedBrush;

        BtnScopeNotebook.Style = scope == SearchScope.Notebook ? activeStyle : normalStyle;
        BtnScopeNotebook.Foreground = scope == SearchScope.Notebook ? primaryBrush : mutedBrush;

        TxtSearchPlaceholder.Text = scope switch
        {
            SearchScope.Section => AppLocalization.T("search.placeholder.section"),
            SearchScope.Notebook => AppLocalization.T("search.placeholder.notebook"),
            _ => AppLocalization.T("search.placeholder.page")
        };

        string query = TxtSearchPages.Text?.Trim() ?? string.Empty;
        _searchPageSummaries.Clear();
        _lastSearchStatus = null;

        if (string.IsNullOrEmpty(query))
        {
            RebuildPagesList();
            return;
        }

        _searchDebounceTimer.Stop();
        LaunchSearchFromUi(query);
    }

    private void TxtSearchPages_TextChanged(object sender, TextChangedEventArgs e)
    {
        string query = TxtSearchPages.Text?.Trim() ?? string.Empty;
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchPages.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        _searchDebounceTimer.Stop();
        _searchResultsRefreshTimer.Stop();
        CancelActiveSearch();
        _searchPageSummaries.Clear();
        _lastSearchStatus = null;

        if (string.IsNullOrEmpty(query))
        {
            PdfSearchNavPanel.Visibility = Visibility.Collapsed;
            TxtPdfSearchCount.Text = string.Empty;
            _canvas.ClearPdfSearchMatches();
            RebuildPagesList();
            return;
        }

        // Split debounce: 0 ms instant FTS5 search for >= 3 chars, 55 ms debounce for 1-2 chars
        if (query.Length >= 3)
        {
            LaunchSearchFromUi(query);
        }
        else
        {
            PdfSearchNavPanel.Visibility = Visibility.Visible;
            TxtPdfSearchCount.Text = "…";
            BtnPdfSearchPrev.IsEnabled = false;
            BtnPdfSearchNext.IsEnabled = false;
            if (_searchScope != SearchScope.Page) RebuildPagesList();
            _searchDebounceTimer.Start();
        }
    }

    private void TxtSearchPages_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (_searchDebounceTimer.IsEnabled)
            {
                _searchDebounceTimer.Stop();
                LaunchSearchFromUi(TxtSearchPages.Text?.Trim() ?? string.Empty);
            }
            else if (_canvas.PdfSearchMatchCount > 0)
            {
                int delta = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
                _canvas.SetActivePdfSearchMatch(_canvas.ActivePdfSearchMatchIndex + delta, scrollToMatch: true);
                UpdatePdfSearchCounterUi();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TxtSearchPages.Text = string.Empty;
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void BtnPdfSearchPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_canvas.PdfSearchMatchCount == 0) return;
        _canvas.SetActivePdfSearchMatch(_canvas.ActivePdfSearchMatchIndex - 1, scrollToMatch: true);
        UpdatePdfSearchCounterUi();
    }

    private void BtnPdfSearchNext_Click(object sender, RoutedEventArgs e)
    {
        if (_canvas.PdfSearchMatchCount == 0) return;
        _canvas.SetActivePdfSearchMatch(_canvas.ActivePdfSearchMatchIndex + 1, scrollToMatch: true);
        UpdatePdfSearchCounterUi();
    }

    private void BtnSearchClear_Click(object sender, RoutedEventArgs e)
    {
        TxtSearchPages.Text = string.Empty;
        Keyboard.ClearFocus();
    }

    private void CancelActiveSearch()
    {
        _activeSearchGen = _searchEngine.CancelSearch();
        _currentPageSearchFinished = true;
    }

    private void LaunchSearchFromUi(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            CancelActiveSearch();
            return;
        }

        _canvas.SyncActiveTextEdit();
        _searchPageSummaries.Clear();
        _lastSearchStatus = null;
        _currentPageSearchFinished = false;

        var currentSnap = CreateCurrentPageSnapshot();
        var targets = BuildSearchTargetsForScope(_searchScope);

        var request = new SearchRequest(
            query,
            _searchScope,
            _appSettings.EnableHandwritingSearch,
            currentSnap,
            targets);

        _activeSearchGen = _searchEngine.StartSearch(request);
        PdfSearchNavPanel.Visibility = Visibility.Visible;
        TxtPdfSearchCount.Text = "Searching…";
        BtnPdfSearchPrev.IsEnabled = false;
        BtnPdfSearchNext.IsEnabled = false;

        if (_searchScope != SearchScope.Page)
        {
            RebuildPagesList();
        }
    }

    private List<SearchPageTarget> BuildSearchTargetsForScope(SearchScope scope)
    {
        var list = new List<SearchPageTarget>();
        if (scope == SearchScope.Page)
        {
            if (_currentPage != null && _currentSection != null && _currentNotebook != null)
            {
                list.Add(new SearchPageTarget(
                    _currentPage.Id, _currentSection.Id, _currentNotebook.Id,
                    _currentPage.Title, _currentPage.UpdatedAtUtc.Ticks));
            }
            return list;
        }

        if (scope == SearchScope.Section && _currentSection != null && _currentNotebook != null)
        {
            foreach (var p in _currentSection.Pages)
            {
                list.Add(new SearchPageTarget(
                    p.Id, _currentSection.Id, _currentNotebook.Id,
                    p.Title, p.UpdatedAtUtc.Ticks));
            }
            return list;
        }

        if (scope == SearchScope.Notebook && _currentNotebook != null)
        {
            // Scan current section's pages first for fastest perceived responsiveness
            if (_currentSection != null)
            {
                foreach (var p in _currentSection.Pages)
                {
                    list.Add(new SearchPageTarget(
                        p.Id, _currentSection.Id, _currentNotebook.Id,
                        p.Title, p.UpdatedAtUtc.Ticks));
                }
            }

            foreach (var sec in _currentNotebook.Sections)
            {
                if (_currentSection != null && sec.Id == _currentSection.Id) continue;
                foreach (var p in sec.Pages)
                {
                    list.Add(new SearchPageTarget(
                        p.Id, sec.Id, _currentNotebook.Id,
                        p.Title, p.UpdatedAtUtc.Ticks));
                }
            }
        }

        return list;
    }

    private void RebuildSearchResultsSidebar(string query)
    {
        var status = _lastSearchStatus;
        bool isScanning = status == null || !status.IsComplete;
        string scopeLabel = _searchScope == SearchScope.Section ? "section" : "notebook";

        // Collect all matching pages in natural section/page order
        var matches = new List<(Notebook Nb, Section Sec, NotePage Page, PageSearchSummary Summary)>();
        var nb = _currentNotebook;
        if (nb != null)
        {
            IEnumerable<Section> sections = _searchScope == SearchScope.Section && _currentSection != null
                ? [_currentSection]
                : nb.Sections;

            foreach (var sec in sections)
            {
                foreach (var p in sec.Pages)
                {
                    if (_searchPageSummaries.TryGetValue(p.Id, out var sum) && sum.HasAnyMatch)
                    {
                        matches.Add((nb, sec, p, sum));
                    }
                    else if (p.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add((nb, sec, p, new PageSearchSummary(p.Id, sec.Id, nb.Id, TitleMatch: true, 0, 0, 0)));
                    }
                }
            }
        }

        // Rank matches by BM25 relevance (lower/more negative score = stronger match: exact PDF/typed > primary ink > alternates)
        if (matches.Count > 1)
        {
            matches.Sort((a, b) =>
            {
                int cmpRank = a.Summary.RankScore.CompareTo(b.Summary.RankScore);
                if (cmpRank != 0) return cmpRank;
                return b.Summary.TotalContentHits.CompareTo(a.Summary.TotalContentHits);
            });
        }

        // Live header banner showing scan progress and total matches
        int totalHits = matches.Sum(m => m.Summary.TotalContentHits);
        string headerText = isScanning
            ? (status != null && status.TotalPages > 0
                ? $"Searching {scopeLabel} ({status.ScannedPages}/{status.TotalPages})…"
                : $"Searching {scopeLabel}…")
            : (matches.Count == 0
                ? $"No matches in {scopeLabel}"
                : $"{matches.Count} {(matches.Count == 1 ? "page" : "pages")}" +
                  (totalHits > 0 ? $"  •  {totalHits} {(totalHits == 1 ? "match" : "matches")}" : string.Empty));

        var headerPanel = new StackPanel { Margin = new Thickness(10, 6, 10, 6) };
        headerPanel.Children.Add(new TextBlock
        {
            Text = headerText,
            Foreground = (Brush)FindResource(isScanning ? "OneNotePurple" : "TextMutedDark"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        });
        if (isScanning && status != null && status.TotalPages > 0)
        {
            headerPanel.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = status.TotalPages,
                Value = Math.Clamp(status.ScannedPages, 0, status.TotalPages),
                Height = 3,
                Margin = new Thickness(0, 4, 0, 0),
                BorderThickness = new Thickness(0),
                Background = (Brush)FindResource("BgInputDark"),
                Foreground = (Brush)FindResource("OneNotePurple")
            });
        }
        PagesListPanel.Children.Add(headerPanel);

        foreach (var (matchNb, sec, p, sum) in matches)
        {
            var parts = new List<string>(4);
            if (_searchScope == SearchScope.Notebook) parts.Add(sec.Name);
            if (sum.PdfHits > 0) parts.Add($"{sum.PdfHits} PDF");
            if (sum.TypedTextHits > 0) parts.Add($"{sum.TypedTextHits} text");
            if (sum.InkHits > 0) parts.Add($"{sum.InkHits} ink");
            if (parts.Count == 0 || (parts.Count == 1 && _searchScope == SearchScope.Notebook && sum.TotalContentHits == 0))
            {
                parts.Add("Title match");
            }

            string sub = string.Join("  •  ", parts);
            PagesListPanel.Children.Add(CreatePageRow(
                p, matchNb, sec, subtitle: sub,
                displayIndex: -1, hasChildren: false, allowDragReorder: false, displayPages: null));
        }
    }

    private void UpdatePdfSearchCounterUi()
    {
        int count = _canvas.PdfSearchMatchCount;
        var status = _lastSearchStatus;
        bool scanningScope = _searchScope != SearchScope.Page && status is { IsComplete: false };

        if (count > 0)
        {
            string baseText = $"{_canvas.ActivePdfSearchMatchIndex + 1} / {count}";
            if (!_currentPageSearchFinished)
            {
                baseText += " (+ink…)";
            }
            else if (scanningScope && status != null && status.TotalPages > 0)
            {
                baseText += $" · {status.ScannedPages}/{status.TotalPages}";
            }
            TxtPdfSearchCount.Text = baseText;
            BtnPdfSearchPrev.IsEnabled = true;
            BtnPdfSearchNext.IsEnabled = true;
        }
        else
        {
            if (!_currentPageSearchFinished)
            {
                TxtPdfSearchCount.Text = "Searching ink…";
            }
            else if (scanningScope && status != null && status.TotalPages > 0)
            {
                TxtPdfSearchCount.Text = $"0 here · {status.ScannedPages}/{status.TotalPages}";
            }
            else
            {
                TxtPdfSearchCount.Text = _searchScope == SearchScope.Page ? "0 matches" : "0 on page";
            }
            BtnPdfSearchPrev.IsEnabled = false;
            BtnPdfSearchNext.IsEnabled = false;
        }
    }

    private void TxtPageTitle_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingUi || _currentPage == null) return;
        string title = string.IsNullOrWhiteSpace(TxtPageTitle.Text) ? "Untitled page" : TxtPageTitle.Text.Trim();
        _currentPage.Title = title;
        TxtWindowTitle.Text = $"{title}  -  BetterNotes";
        _repository.RenamePage(_currentPage.Id, title);
        RebuildPagesList();
    }

    // ==================== WINDOW CAPTION & KEYBOARD SHORTCUTS ====================

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool typingInWpfTextBox = Keyboard.FocusedElement is TextBox ||
                                  Keyboard.FocusedElement is RichTextBox;
        bool typingInTextBox = typingInWpfTextBox || _canvas.IsEditingText;
        var mods = Keyboard.Modifiers;

        if (e.Key == Key.Escape && SettingsHost.Visibility == Visibility.Visible)
        {
            CloseSettingsView();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _canvas.CancelActiveModesOnEscape())
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isSnapshotArmed)
        {
            _isSnapshotArmed = false;
            SnapshotArmedBanner.Visibility = Visibility.Collapsed;
            _canvas.Cursor = Cursors.Arrow;
            ApplyActiveDeviceSelectionToCanvasAndRibbon();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _canvas.IsFormatPainterActive)
        {
            _canvas.CancelFormatPainter();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && PanePages.IsKeyboardFocusWithin && _selectedPageIds.Count > 1)
        {
            SetSingleSelectedPage(_currentPage);
            RebuildPagesList();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F11)
        {
            SetSidebarVisible(!_sidebarVisible);
            e.Handled = true;
            return;
        }

        bool pagesPaneFocused = PanePages.IsKeyboardFocusWithin && SettingsHost.Visibility != Visibility.Visible;

        if ((mods & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.A && !typingInTextBox && pagesPaneFocused)
            {
                SelectAllVisiblePages();
                e.Handled = true;
            }
            else if (e.Key == Key.Z && !typingInTextBox)
            {
                if ((mods & ModifierKeys.Shift) != 0) _canvas.Redo();
                else _canvas.Undo();
                e.Handled = true;
            }
            else if (e.Key == Key.Y && !typingInTextBox)
            {
                _canvas.Redo();
                e.Handled = true;
            }
            else if (e.Key == Key.OemPlus || e.Key == Key.Add)
            {
                _canvas.ZoomByFactor(1.2);
                e.Handled = true;
            }
            else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
            {
                _canvas.ZoomByFactor(1.0 / 1.2);
                e.Handled = true;
            }
            else if (e.Key == Key.D0 || e.Key == Key.NumPad0)
            {
                _canvas.ResetView();
                e.Handled = true;
            }
            else if (e.Key == Key.S)
            {
                SaveCurrentPageNow(commitTextEdit: false);
                e.Handled = true;
            }
            else if (e.Key == Key.C && !typingInTextBox)
            {
                if (_widgetsLayer.HasSelectedWidget && _widgetsLayer.CopySelectedWidgetToClipboard())
                {
                    e.Handled = true;
                }
                else if (pagesPaneFocused || (!_canvas.HasSelection && _selectedPageIds.Count > 1))
                {
                    CopySelectedPagesToClipboard(isCut: false);
                    e.Handled = true;
                }
                else if (_canvas.CopySelectionToClipboard())
                {
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.X && !typingInTextBox)
            {
                if (_widgetsLayer.HasSelectedWidget && _widgetsLayer.CutSelectedWidgetToClipboard())
                {
                    e.Handled = true;
                }
                else if (pagesPaneFocused || (!_canvas.HasSelection && _selectedPageIds.Count > 1))
                {
                    CopySelectedPagesToClipboard(isCut: true);
                    e.Handled = true;
                }
                else if (_canvas.CutSelectionToClipboard())
                {
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.D && !typingInTextBox)
            {
                if (_widgetsLayer.HasSelectedWidget && _widgetsLayer.DuplicateSelectedWidget())
                {
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.V && !typingInWpfTextBox)
            {
                if (pagesPaneFocused && _pageClipboard != null)
                {
                    _ = PastePagesAfterAsync(_currentPage);
                    e.Handled = true;
                }
                else if (_currentPage != null && _widgetsLayer.CanPasteWidgetFromClipboard())
                {
                    if (_canvas.IsEditingText) _canvas.CommitActiveTextEdit();
                    if (_widgetsLayer.PasteWidgetFromClipboard(_lastCanvasClickWorld))
                    {
                        e.Handled = true;
                    }
                }
                else if (!typingInTextBox && _currentPage != null && _canvas.PasteFromClipboard((bytes, name) => _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, name)))
                {
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.F)
            {
                TxtSearchPages.Focus();
                TxtSearchPages.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (!typingInTextBox && mods == ModifierKeys.None)
        {
            if ((e.Key == Key.Delete || e.Key == Key.Back) && _widgetsLayer.HasSelectedWidget)
            {
                _widgetsLayer.DeleteSelectedWidget();
                e.Handled = true;
                return;
            }

            if ((e.Key == Key.Delete || e.Key == Key.Back) && _canvas.HasSelection)
            {
                _canvas.DeleteSelection();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Delete &&
                SettingsHost.Visibility != Visibility.Visible &&
                _currentPage != null &&
                PanePages.IsKeyboardFocusWithin)
            {
                var selected = GetSelectedPagesInSectionOrder(_currentPage);
                _ = DeletePagesAsync(selected);
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.D1:
                    var pen = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Pen);
                    if (pen != null) SelectDrawingToolPreset(pen, openPopup: false);
                    e.Handled = true;
                    break;
                case Key.D2:
                    var marker = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Highlighter);
                    if (marker != null) SelectDrawingToolPreset(marker, openPopup: false);
                    e.Handled = true;
                    break;
                case Key.D3:
                    var eraser = _drawingTools.FirstOrDefault(t => t.Kind == DrawingToolKind.Eraser);
                    if (eraser != null) SelectDrawingToolPreset(eraser, openPopup: false);
                    e.Handled = true;
                    break;
                case Key.D4:
                    SetNonGalleryTool(CanvasTool.Select);
                    e.Handled = true;
                    break;
                case Key.D5:
                    SetNonGalleryTool(CanvasTool.Pan);
                    e.Handled = true;
                    break;
                case Key.D6:
                    SetNonGalleryTool(CanvasTool.Text);
                    e.Handled = true;
                    break;
                case Key.D7:
                    SetNonGalleryTool(CanvasTool.SelectText);
                    e.Handled = true;
                    break;
            }
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Hide the window immediately so closing feels instant while any dirty flush/cleanup finishes cleanly
        try { Hide(); } catch { }
        App.ExternalNotesFileReceived -= OnExternalNotesFileReceived;
        App.ActivateWindowRequested -= BringExistingWindowToFront;
        App.ExternalSyncRequested -= OnExternalMcpSyncRequested;
        _autoSaveTimer?.Stop();
        _searchDebounceTimer?.Stop();
        _searchResultsRefreshTimer?.Stop();
        _liveInkIndexTimer?.Stop();
        CancelActiveSearch();
        if (_canvas != null)
        {
            SaveCurrentPageNow();
        }
        _searchEngine?.Dispose();
        _searchIndexStore?.Dispose();
        _pdfService?.Dispose();
    }

    private void PanePages_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not TextBox)
        {
            PanePages.Focus();
        }
    }

    private static SolidColorBrush ParseBrush(string hex, string fallbackHex)
    {
        try
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(fallbackHex)!;
        }
    }

    private static Brush GetContrastingTabTextBrush(SolidColorBrush bg)
    {
        var c = bg.Color;
        double luminance = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return luminance > 0.68
            ? new SolidColorBrush(Color.FromRgb(24, 24, 27))
            : Brushes.White;
    }

    private string? PromptText(string title, string label, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize
        };
        win.SetResourceReference(BackgroundProperty, "BgCardDark");
        win.SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var panel = new StackPanel { Margin = new Thickness(16) };
        var lbl = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), FontSize = 13 };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        panel.Children.Add(lbl);

        var tb = new TextBox
        {
            Text = defaultValue,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 0, 6, 0)
        };
        tb.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        tb.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        tb.SetResourceReference(TextBox.BorderBrushProperty, "OneNotePurpleBorder");
        tb.SelectAll();
        panel.Children.Add(tb);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Width = 78,
            Height = 28,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)FindResource("RibbonToolButtonStyle")
        };
        var btnOk = new Button
        {
            Content = "OK",
            Width = 78,
            Height = 28,
            IsDefault = true,
            Style = (Style)FindResource("OneNotePurpleOutlineButtonStyle")
        };
        btnOk.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        buttons.Children.Add(btnCancel);
        buttons.Children.Add(btnOk);
        panel.Children.Add(buttons);

        win.Content = panel;
        win.Loaded += (_, _) => tb.Focus();
        return win.ShowDialog() == true ? tb.Text : null;
    }

    // ==================== V0.20 FEATURE HANDLERS (CLIPBOARD, INSERT, RULER, LAYOUT, TOP TABS) ====================

    private void InitRibbonActionIcons()
    {
        BtnHomePaste.Content = DrawingToolUiBuilder.CreatePasteIcon(18);
        BtnHomeCut.Content = DrawingToolUiBuilder.CreateCutIcon(17);
        BtnHomeCopy.Content = DrawingToolUiBuilder.CreateCopyIcon(17);
        BtnHomeFormatPainter.Content = DrawingToolUiBuilder.CreateFormatPainterIcon(18);
        BtnToolLaser.Content = DrawingToolUiBuilder.CreateLaserPointerIcon(18);
        BtnToggleRuler.Content = DrawingToolUiBuilder.CreateRulerIcon(17);
        BtnToolSnapshot.Content = DrawingToolUiBuilder.CreateSnapshotIcon(17);
    }

    private DispatcherTimer? _toastTimer;

    private void ShowTransientStatus(string message)
    {
        TxtSaveStatus.Text = message;
        TxtCanvasToast.Text = message;
        CanvasToastBanner.Visibility = Visibility.Visible;

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            CanvasToastBanner.Visibility = Visibility.Collapsed;
            if (TxtSaveStatus.Text == message)
            {
                TxtSaveStatus.Text = _hasUnsavedChanges ? "Saving..." : "Saved";
            }
        };
        _toastTimer.Start();
    }

    private async Task OpenExportDialogForScopeAsync(Notebook nb, Section? sec, NotePage? page, ExportScope scope)
    {
        // Flush ALL local in-memory state (active text edits, running stopwatches, unsaved strokes) into the local
        // cache DB so every export (.notes, PDF, OneNote) includes 100% of data — even edits not yet synced to OneDrive.
        if (_widgetsLayer?.FlushRunningStopwatchesToModels() == true)
        {
            _hasUnsavedChanges = true;
        }
        _canvas.CommitActiveTextEdit();
        SaveCurrentPageNow(commitTextEdit: true);

        ToolConfigPopup.IsOpen = false;
        AddToolPopup.IsOpen = false;

        var loadedNb = await EnsureNotebookLoadedAsync(nb);
        if (loadedNb == null) return;

        var resolvedSec = sec != null ? loadedNb.Sections.FirstOrDefault(s => s.Id == sec.Id) ?? sec : null;
        var resolvedPage = page != null && resolvedSec != null
            ? resolvedSec.Pages.FirstOrDefault(p => p.Id == page.Id) ?? page
            : page;

        var dlg = new ExportDialog(this, _repository, loadedNb, resolvedSec, resolvedPage, scope, ExportFormat.Pdf);
        dlg.ShowDialog();
    }

    private void BtnToggleRuler_Click(object sender, RoutedEventArgs e)
    {
        _canvas.ToggleRuler();
        UpdateNonGalleryToolHighlights();
    }

    private void OnCanvasSnapshotCompleted()
    {
        _isSnapshotArmed = false;
        SnapshotArmedBanner.Visibility = Visibility.Collapsed;
        _canvas.Cursor = Cursors.Arrow;
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void BtnCancelSnapshot_Click(object sender, RoutedEventArgs e)
    {
        _isSnapshotArmed = false;
        SnapshotArmedBanner.Visibility = Visibility.Collapsed;
        _canvas.Cursor = Cursors.Arrow;
        ApplyActiveDeviceSelectionToCanvasAndRibbon();
    }

    private void BtnInsertImage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Insert Image",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All Files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            byte[] bytes = File.ReadAllBytes(dlg.FileName);
            using var sk = SkiaSharp.SKImage.FromEncodedData(bytes);
            if (sk == null)
            {
                AppDialog.ShowWarning(this, "Insert Image", "Could not decode the selected image file.");
                return;
            }
            string fileName = Path.GetFileName(dlg.FileName);
            string? assetId = _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, fileName);
            if (string.IsNullOrWhiteSpace(assetId)) return;

            _canvas.InsertImage(assetId, fileName, sk.Width, sk.Height);
            SaveCurrentPageNow(commitTextEdit: false);
        }
        catch (Exception ex)
        {
            AppDialog.ShowError(this, "Insert Image", $"Could not insert image:\n{ex.Message}");
        }
    }

    private void BtnInsertEquation_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EquationEditorDialog(this);
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultLatex))
        {
            _canvas.InsertEquation(dlg.ResultLatex, dlg.ResultFontSize, dlg.ResultColorArgb);
        }
    }

    private void OpenEditEquationDialog(EquationNote eq)
    {
        var dlg = new EquationEditorDialog(
            this,
            eq.Latex,
            eq.FontSize,
            eq.ColorArgb,
            eq.FontFamily,
            eq.Bold,
            eq.Italic,
            eq.Underline,
            eq.Strikethrough,
            eq.HighlightArgb);
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultLatex))
        {
            _canvas.UpdateEquation(eq, dlg.ResultLatex, dlg.ResultFontSize, dlg.ResultColorArgb);
        }
    }

    private void BtnInsertLink_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InsertLinkDialog(this, _notebooks, _currentNotebook, _currentSection, _currentPage);
        if (dlg.ShowDialog() != true) return;

        if (dlg.PickPositionRequested && dlg.PickPositionTarget is { } target)
        {
            BeginLinkPositionPicking(target, existingLink: null);
            return;
        }
        if (dlg.ResultLink != null)
        {
            _canvas.InsertCanvasLink(dlg.ResultLink);
        }
    }

    private void OpenEditLinkDialog(CanvasLink existing)
    {
        var dlg = new InsertLinkDialog(this, _notebooks, _currentNotebook, _currentSection, _currentPage, existing);
        if (dlg.ShowDialog() != true) return;

        if (dlg.PickPositionRequested && dlg.PickPositionTarget is { } target)
        {
            BeginLinkPositionPicking(target, existingLink: existing);
            return;
        }
        if (dlg.ResultLink != null)
        {
            _canvas.UpdateCanvasLink(existing, dlg.ResultLink);
        }
    }

    private void BeginLinkPositionPicking(
        (string NotebookId, string SectionId, string PageId, string DisplayText) target,
        CanvasLink? existingLink)
    {
        if (_currentNotebook == null || _currentSection == null || _currentPage == null) return;

        SaveCurrentPageNow();
        _linkPickerSession = new LinkPositionPickerSession
        {
            OriginNotebookId = _currentNotebook.Id,
            OriginSectionId = _currentSection.Id,
            OriginPageId = _currentPage.Id,
            OriginPanX = _canvas.Camera.PanX,
            OriginPanY = _canvas.Camera.PanY,
            OriginZoom = _canvas.Camera.Zoom,
            TargetNotebookId = target.NotebookId,
            TargetSectionId = target.SectionId,
            TargetPageId = target.PageId,
            DisplayText = target.DisplayText,
            ExistingLink = existingLink
        };

        // Navigate directly to the chosen target page so the user can pan/scroll/tap the exact spot
        NavigateToPageById(target.PageId);
        _canvas.IsPickingLinkPosition = true;
        TxtLinkPickerPrompt.Text = "📍 Scroll to target spot (or tap canvas), then click OK";
        LinkPositionPickerBanner.Visibility = Visibility.Visible;
    }

    private async Task OpenBeautifyHandwritingAsync(IReadOnlyList<InkStroke> selectedPenStrokes)
    {
        if (!GitHubUpdateService.EnableBeautifyHandwritingFeature) return;
        var eligible = selectedPenStrokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToList();
        if (eligible.Count == 0) return;

        // Snapshot exact original points so live preview & cancel are 100% lossless
        var originalPointsByStroke = eligible.ToDictionary(s => s, s => new List<InkPoint>(s.Points));

        // 1. Windows InkAnalyzer gatekeeper: identify InkWord strokes & parent InkAnalysisLines,
        //    strictly ignoring InkDrawing nodes (circles, arrows, underlines, sketches).
        TxtSaveStatus.Text = "Analyzing handwriting...";
        List<AnalyzedInkLine> analyzedLines;
        try
        {
            analyzedLines = await _handwritingSearchService.AnalyzeInkForBeautificationAsync(eligible);
        }
        catch
        {
            analyzedLines = [];
        }

        if (analyzedLines.Count == 0)
        {
            TxtSaveStatus.Text = "No handwritten words found (drawings/shapes ignored)";
            return;
        }

        // 2. Run 4-Step Rectified Flow ONNX inference ONCE on a background thread and cache all 5 states
        //    (P_0.00, P_0.25, P_0.50, P_0.75, P_1.00) so dragging the 0%-100% slider is instant at 60 FPS!
        TxtSaveStatus.Text = "Computing 4-step flow...";
        bool preserveSlant = _appSettings.BeautifyPreserveUserSlant;
        var flowSession = await Task.Run(() => OnnxHandwritingDenoiser.PrepareFlowSession(analyzedLines, preserveSlant));
        TxtSaveStatus.Text = "Saved";

        if (!flowSession.HasChanges)
        {
            TxtSaveStatus.Text = "ONNX model not loaded — select a .onnx file in Settings";
            return;
        }

        string recognizedSummary = string.Join(" ", analyzedLines.SelectMany(l => l.Words).Select(w => w.RecognizedText).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (recognizedSummary.Length > 56) recognizedSummary = recognizedSummary[..53] + "...";
        string dialogStatus = string.IsNullOrWhiteSpace(recognizedSummary)
            ? OnnxHandwritingDenoiser.StatusSummary
            : $"{OnnxHandwritingDenoiser.StatusSummary}\nRecognized: \"{recognizedSummary}\"";

        HandwritingBeautifier.BeautifyResult? lastResult = null;

        void RestoreOriginalPreview()
        {
            var restoreInPlace = originalPointsByStroke
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
            _canvas.ApplyLiveBeautifyPreview([], [], restoreInPlace);
        }

        void ApplyPreview(double strength, string fontStyle, HandwritingBeautifier.BeautifyMode mode, int seed)
        {
            // Zero-latency piecewise-linear evaluation from the 5 cached Euler flow states!
            RestoreOriginalPreview();
            var changes = flowSession.EvaluateAtStrength(strength);
            lastResult = new HandwritingBeautifier.BeautifyResult([], [], changes);
            if (changes.Count > 0)
            {
                var inPlace = changes.Select(c => (c.Stroke, c.NewPoints)).ToList();
                _canvas.ApplyLiveBeautifyPreview([], [], inPlace);
            }
        }

        var dlg = new BeautifyHandwritingDialog(
            this,
            initialStrength: _appSettings.BeautifyDefaultStrength,
            initialFontStyle: _appSettings.BeautifyFontStyle,
            initialMode: HandwritingBeautifier.BeautifyMode.OnnxDenoiser,
            modelStatusText: dialogStatus,
            styleSummary: string.Empty,
            onPreviewChanged: ApplyPreview);

        bool accepted = dlg.ShowDialog() == true;

        // Always restore original state before cancelling or committing through UndoRedoManager
        RestoreOriginalPreview();

        if (!accepted || lastResult == null || !lastResult.HasAnyChange)
        {
            return;
        }

        _canvas.CommitBeautifyResult(lastResult);
    }

    private void OnFreehandPenStrokeCompleted(InkStroke stroke)
    {
        if (!GitHubUpdateService.EnableBeautifyHandwritingFeature ||
            !_appSettings.EnableAutoBeautifyWhileWriting ||
            _appSettings.BeautifyDefaultStrength <= 0.01 ||
            !OnnxHandwritingDenoiser.IsAvailable)
        {
            return;
        }
        if (_currentPage == null || stroke.Tool != InkToolKind.Pen || stroke.IsShape)
        {
            return;
        }

        if (!string.Equals(_pendingAutoBeautifyPageId, _currentPage.Id, StringComparison.Ordinal))
        {
            _pendingAutoBeautifyStrokeIds.Clear();
            _pendingAutoBeautifyPageId = _currentPage.Id;
        }

        // If this new stroke starts a NEW word or NEW line relative to the pending word,
        // beautify the previous completed word IMMEDIATELY while you keep writing!
        if (_pendingAutoBeautifyStrokeIds.Count > 0 && IsNewWordBoundary(stroke))
        {
            var finishedWordIds = new List<string>(_pendingAutoBeautifyStrokeIds);
            _pendingAutoBeautifyStrokeIds.Clear();
            _ = RunAutoBeautifyBatchAsync(finishedWordIds);
        }

        _pendingAutoBeautifyStrokeIds.Add(stroke.Id);
        _autoBeautifyTimer.Stop();
        _autoBeautifyTimer.Start();
    }

    private bool IsNewWordBoundary(InkStroke newStroke)
    {
        var idSet = new HashSet<string>(_pendingAutoBeautifyStrokeIds, StringComparer.Ordinal);
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        int count = 0;

        foreach (var s in _canvas.Document.Strokes)
        {
            if (!idSet.Contains(s.Id)) continue;
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Top < minY) minY = b.Top;
            if (b.Bottom > maxY) maxY = b.Bottom;
            count++;
        }
        if (count == 0) return false;

        var nb = newStroke.Bounds;
        double wordW = Math.Max(1.0, maxX - minX);
        double wordH = Math.Clamp(maxY - minY, 18.0, 80.0);
        double wordCy = (minY + maxY) * 0.5;

        // Keep an underline right below the current word grouped with that word
        bool looksLikeUnderline =
            nb.Width >= wordW * 0.55 &&
            nb.Height <= Math.Max(14.0, nb.Width * 0.22) &&
            nb.Top >= minY + (wordH * 0.55) &&
            nb.Top <= maxY + 28.0 &&
            nb.Right >= minX - 16.0 &&
            nb.Left <= maxX + 16.0;
        if (looksLikeUnderline) return false;

        double horizGap = Math.Max(nb.Left - maxX, minX - nb.Right);
        double vertJump = Math.Abs(nb.CenterY - wordCy);

        return horizGap >= Math.Max(18.0, wordH * 0.58) || vertJump >= Math.Max(26.0, wordH * 0.90);
    }

    private async Task RunAutoBeautifyBatchAsync(List<string>? explicitStrokeIds)
    {
        if (!GitHubUpdateService.EnableBeautifyHandwritingFeature)
        {
            _pendingAutoBeautifyStrokeIds.Clear();
            return;
        }
        if (explicitStrokeIds == null)
        {
            _autoBeautifyTimer.Stop();
        }
        if (_currentPage == null) return;
        if (explicitStrokeIds == null && (_isAutoBeautifying || _canvas.IsActivelyInteracting)) return;
        if (!_appSettings.EnableAutoBeautifyWhileWriting ||
            _appSettings.BeautifyDefaultStrength <= 0.01 ||
            !OnnxHandwritingDenoiser.IsAvailable)
        {
            _pendingAutoBeautifyStrokeIds.Clear();
            return;
        }

        List<string> idsToProcess;
        if (explicitStrokeIds != null)
        {
            idsToProcess = explicitStrokeIds;
        }
        else
        {
            if (!string.Equals(_pendingAutoBeautifyPageId, _currentPage.Id, StringComparison.Ordinal) ||
                _pendingAutoBeautifyStrokeIds.Count == 0)
            {
                _pendingAutoBeautifyStrokeIds.Clear();
                return;
            }
            idsToProcess = new List<string>(_pendingAutoBeautifyStrokeIds);
            _pendingAutoBeautifyStrokeIds.Clear();
        }

        var idSet = new HashSet<string>(idsToProcess, StringComparer.Ordinal);
        var batch = _canvas.Document.Strokes
            .Where(s => idSet.Contains(s.Id) && s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToList();
        if (batch.Count == 0) return;

        _isAutoBeautifying = true;
        string targetPageId = _currentPage.Id;
        try
        {
            // Strict Windows InkAnalyzer Gatekeeper: ONLY beautify InkWord strokes,
            // strictly ignoring InkDrawing nodes (circles, arrows, underlines, sketches).
            List<AnalyzedInkLine> analyzedLines;
            try
            {
                analyzedLines = await _handwritingSearchService.AnalyzeInkForBeautificationAsync(batch);
            }
            catch
            {
                analyzedLines = [];
            }

            if (_currentPage == null || _currentPage.Id != targetPageId || analyzedLines.Count == 0) return;

            var liveSet = new HashSet<InkStroke>(_canvas.Document.Strokes);
            var filteredLines = new List<AnalyzedInkLine>(analyzedLines.Count);
            foreach (var line in analyzedLines)
            {
                var liveWords = new List<AnalyzedInkWord>(line.Words.Count);
                foreach (var word in line.Words)
                {
                    var liveStrokes = word.Strokes.Where(s => liveSet.Contains(s)).ToList();
                    if (liveStrokes.Count > 0)
                    {
                        liveWords.Add(word with { Strokes = liveStrokes });
                    }
                }
                if (liveWords.Count > 0)
                {
                    filteredLines.Add(line with { Words = liveWords });
                }
            }
            if (filteredLines.Count == 0) return;

            double strength = _appSettings.BeautifyDefaultStrength;
            bool preserveSlant = _appSettings.BeautifyPreserveUserSlant;
            var changes = await Task.Run(() =>
            {
                var flow = OnnxHandwritingDenoiser.PrepareFlowSession(filteredLines, preserveSlant);
                return flow.EvaluateAtStrength(strength);
            });

            if (_currentPage == null || _currentPage.Id != targetPageId) return;
            if (changes.Count > 0)
            {
                var res = new HandwritingBeautifier.BeautifyResult([], [], changes);
                _canvas.ApplyAutoBeautifyResult(res);
            }
        }
        finally
        {
            _isAutoBeautifying = false;
        }
    }

    private void OnCanvasLinkPositionPicked(double wx, double wy)
    {
        if (_linkPickerSession == null) return;
        _linkPickerSession.PinnedWorldX = wx;
        _linkPickerSession.PinnedWorldY = wy;
        TxtLinkPickerPrompt.Text = $"📍 Position pinned ({wx:0}, {wy:0}) — click OK to save link";
    }

    private void BtnInsertTodoList_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        _widgetsLayer.AddTodoListAtViewportCenter();
    }

    private void BtnInsertStopwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        _widgetsLayer.AddStopwatchAtViewportCenter();
    }

    private void BtnInsertDateTime_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        var dlg = new DateTimeInsertDialog(this);
        dlg.ShowDialog();
        if (dlg.Confirmed)
        {
            _canvas.InsertDateTimeStampAtViewportCenter(dlg.SelectedFormat, dlg.AutoUpdateLive);
        }
    }

    private void BtnStamps_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        var anchor = sender as UIElement ?? BtnStampsDraw;
        OpenStampsPopup(anchor);
    }

    private void OpenStampsPopup(UIElement anchor)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = anchor;
        var selectedStrokes = _canvas.GetSelectedStrokes();
        ToolConfigPopup.Child = DrawingToolUiBuilder.BuildStampsPopup(
            _appSettings.SavedStamps,
            onInsertStamp: stamp =>
            {
                ToolConfigPopup.IsOpen = false;
                _canvas.BeginStampPlacement(stamp);
                ShowTransientStatus(AppLocalization.L("Click on the page to place stamp (Esc to cancel)"));
            },
            onDeleteStamp: stamp =>
            {
                _appSettings.SavedStamps.RemoveAll(s => s.Id == stamp.Id);
                _repository.SaveAppSettings(_appSettings);
                OpenStampsPopup(anchor);
            },
            canSaveSelection: selectedStrokes.Count > 0,
            onSaveSelectionAsStamp: () =>
            {
                ToolConfigPopup.IsOpen = false;
                OnSaveSelectedStrokesAsStampRequested(selectedStrokes);
            },
            onRenameStamp: stamp =>
            {
                ToolConfigPopup.IsOpen = false;
                string? newName = AppDialog.PromptText(this, "Rename Stamp", "Enter a new name for this stamp:", stamp.Name);
                if (!string.IsNullOrWhiteSpace(newName))
                {
                    stamp.Name = newName.Trim();
                    _repository.SaveAppSettings(_appSettings);
                    OpenStampsPopup(anchor);
                }
            });
        ToolConfigPopup.IsOpen = true;
    }

    private void OnCanvasEditDateTimeFormatRequested(TextNote note)
    {
        var dlg = new DateTimeInsertDialog(this, note.DateTimeFormat, note.AutoUpdateDateTime, isEditingExisting: true);
        dlg.ShowDialog();
        if (dlg.Confirmed)
        {
            _canvas.UpdateDateTimeNoteFormat(note, dlg.SelectedFormat, dlg.AutoUpdateLive);
        }
    }

    private void OnSaveSelectedStrokesAsStampRequested(IReadOnlyList<InkStroke> strokes)
    {
        if (strokes.Count == 0) return;
        string? name = AppDialog.PromptText(this, "Save Stamp", "Name this stamp (e.g. Signature, Checkmark, Formula):", "My Stamp");
        if (string.IsNullOrWhiteSpace(name)) return;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var s in strokes)
        {
            s.RecalculateBounds();
            if (s.Bounds.Left < minX) minX = s.Bounds.Left;
            if (s.Bounds.Top < minY) minY = s.Bounds.Top;
            if (s.Bounds.Right > maxX) maxX = s.Bounds.Right;
            if (s.Bounds.Bottom > maxY) maxY = s.Bounds.Bottom;
        }
        if (double.IsPositiveInfinity(minX)) return;

        var normalized = new List<InkStroke>(strokes.Count);
        foreach (var src in strokes)
        {
            var copy = new InkStroke
            {
                Id = Guid.NewGuid().ToString("N"),
                Tool = src.Tool,
                LineStyle = src.LineStyle,
                ShapeKind = src.ShapeKind,
                ColorArgb = src.ColorArgb,
                FillColorArgb = src.FillColorArgb,
                BaseWidth = src.BaseWidth,
                Points = src.Points.Select(p => new InkPoint(p.X - minX, p.Y - minY, p.Pressure)).ToList(),
                SubPaths = src.SubPaths?.Select(sp => sp.Select(p => new InkPoint(p.X - minX, p.Y - minY, p.Pressure)).ToList()).ToList()
            };
            copy.RecalculateBounds();
            normalized.Add(copy);
        }

        _appSettings.SavedStamps.Add(new SavedStamp
        {
            Name = name.Trim(),
            Width = Math.Max(10.0, maxX - minX),
            Height = Math.Max(10.0, maxY - minY),
            Strokes = normalized
        });
        _repository.SaveAppSettings(_appSettings);
        ShowTransientStatus($"Saved stamp \"{name.Trim()}\"");
    }

    private void OnCanvasGraphShapeInserted(CanvasShapeKind kind, InkStroke graphStroke)
    {
        var dlg = new GraphLabelsDialog(this, kind, graphStroke);
        dlg.ShowDialog();
        if (dlg.Applied)
        {
            _canvas.ReplaceGraphLabelsAndTicks(graphStroke, dlg.GeneratedNotes, dlg.GeneratedTicks);
        }
    }

    private void OnCanvasEditGraphLabelsRequested(InkStroke graphStroke)
    {
        var dlg = new GraphLabelsDialog(this, graphStroke.ShapeKind, graphStroke);
        dlg.ShowDialog();
        if (dlg.Applied)
        {
            _canvas.ReplaceGraphLabelsAndTicks(graphStroke, dlg.GeneratedNotes, dlg.GeneratedTicks);
        }
    }

    private void OpenCropImageDialog(ImagePlacement img)
    {
        if (string.IsNullOrWhiteSpace(img.EmbeddedAssetId)) return;
        var bytes = CanvasRenderer.EmbeddedImageBytesResolver?.Invoke(img.EmbeddedAssetId);
        if (bytes == null || bytes.Length == 0)
        {
            ShowTransientStatus("Image data unavailable for cropping");
            return;
        }

        var dlg = new BetterNotes.App.Dialogs.ImageCropDialog(
            this,
            bytes,
            img.CropLeft,
            img.CropTop,
            img.CropRight,
            img.CropBottom);
        if (dlg.ShowDialog() == true)
        {
            _canvas.ApplyImageCrop(img, dlg.ResultCropLeft, dlg.ResultCropTop, dlg.ResultCropRight, dlg.ResultCropBottom);
        }
    }

    private async Task OnCopyImageOcrTextRequestedAsync(ImagePlacement img)
    {
        if (string.IsNullOrWhiteSpace(img.EmbeddedAssetId)) return;
        ShowTransientStatus("Recognizing text in image...");
        var bytes = CanvasRenderer.EmbeddedImageBytesResolver?.Invoke(img.EmbeddedAssetId);
        string ocrKey = img.EmbeddedAssetId;
        if (bytes != null && bytes.Length > 0 && img.HasCrop)
        {
            try
            {
                using var skImg = SkiaSharp.SKImage.FromEncodedData(bytes);
                if (skImg != null)
                {
                    int x = Math.Clamp((int)Math.Round(img.CropLeft * skImg.Width), 0, Math.Max(0, skImg.Width - 1));
                    int y = Math.Clamp((int)Math.Round(img.CropTop * skImg.Height), 0, Math.Max(0, skImg.Height - 1));
                    int w = Math.Clamp((int)Math.Round((img.CropRight - img.CropLeft) * skImg.Width), 1, skImg.Width - x);
                    int h = Math.Clamp((int)Math.Round((img.CropBottom - img.CropTop) * skImg.Height), 1, skImg.Height - y);
                    using var sub = skImg.Subset(new SkiaSharp.SKRectI(x, y, x + w, y + h));
                    using var encoded = sub?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    if (encoded != null)
                    {
                        bytes = encoded.ToArray();
                        ocrKey = $"{img.EmbeddedAssetId}:crop:{x},{y},{w},{h}";
                    }
                }
            }
            catch { }
        }
        var result = await ImageOcrService.Shared.RecognizeAsync(ocrKey, bytes);
        if (string.IsNullOrWhiteSpace(result.FullText))
        {
            ShowTransientStatus("No text detected in image");
            return;
        }
        try
        {
            Clipboard.SetText(result.FullText);
            ShowTransientStatus("Copied text from image to clipboard");
        }
        catch { }
    }

    private void BtnInsertMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Insert Video or Audio File",
            Filter = "Media Files (*.mp4;*.wmv;*.mov;*.avi;*.mkv;*.webm;*.mp3;*.wav;*.m4a;*.wma;*.aac;*.ogg;*.flac)|*.mp4;*.wmv;*.mov;*.avi;*.mkv;*.webm;*.mp3;*.wav;*.m4a;*.wma;*.aac;*.ogg;*.flac|Video Files|*.mp4;*.wmv;*.mov;*.avi;*.mkv;*.webm|Audio Files|*.mp3;*.wav;*.m4a;*.wma;*.aac;*.ogg;*.flac|All Files|*.*"
        };
        if (dlg.ShowDialog(this) != true || !File.Exists(dlg.FileName)) return;

        var kind = DropFileClassifier.Classify(dlg.FileName) == DroppedFileKind.Audio
            ? MediaItemKind.Audio
            : MediaItemKind.Video;
        InsertLocalMediaFile(dlg.FileName, kind);
    }

    private void InsertLocalMediaFile(string filePath, MediaItemKind kind)
    {
        if (_currentPage == null || !File.Exists(filePath)) return;
        try
        {
            string? assetId = _repository.EmbedPdfForPage(_currentPage.Id, filePath);
            if (string.IsNullOrWhiteSpace(assetId))
            {
                AppDialog.ShowError(this, "Insert Media", "Could not embed media file into the notebook.");
                return;
            }
            string fileName = Path.GetFileName(filePath);
            var item = new CanvasMediaItem
            {
                Kind = kind,
                Title = Path.GetFileNameWithoutExtension(filePath),
                FileName = fileName,
                EmbeddedAssetId = assetId,
                Width = kind == MediaItemKind.Audio ? 320 : 420,
                Height = kind == MediaItemKind.Audio ? 116 : 265
            };
            _widgetsLayer.AddMediaItemAtViewportCenter(item);
            SaveCurrentPageNow(commitTextEdit: false);
        }
        catch (Exception ex)
        {
            AppDialog.ShowError(this, "Insert Media", $"Could not embed media file:\n{ex.Message}");
        }
    }

    private void BtnInsertYouTube_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        CloseSettingsView();
        string? url = AppDialog.PromptText(this, "Insert YouTube Video", "Paste a YouTube video link (youtube.com or youtu.be):", "https://www.youtube.com/watch?v=");
        if (string.IsNullOrWhiteSpace(url)) return;
        url = url.Trim();

        string title = YouTubeUrlHelper.TryExtractVideoId(url, out string vidId)
            ? $"YouTube ({vidId})"
            : "External Video";

        var item = new CanvasMediaItem
        {
            Kind = MediaItemKind.YouTube,
            Title = title,
            SourceUrl = url,
            Width = 440,
            Height = 290
        };
        _widgetsLayer.AddMediaItemAtViewportCenter(item);
        SaveCurrentPageNow(commitTextEdit: false);
    }

    private bool IsCanvasPointOverSiblingOverlay(Point canvasLocalPt, InputDeviceKind device, CanvasTool? toolOverride)
    {
        if (_widgetsLayer.HitTestPoint(_canvas, canvasLocalPt))
        {
            return true;
        }
        if (LinkPositionPickerBanner.Visibility == Visibility.Visible &&
            IsCanvasPointInsideElement(LinkPositionPickerBanner, canvasLocalPt, pad: 8.0))
        {
            return true;
        }
        if (SnapshotArmedBanner.Visibility == Visibility.Visible &&
            IsCanvasPointInsideElement(SnapshotArmedBanner, canvasLocalPt, pad: 8.0))
        {
            return true;
        }
        if (BtnCanvasExpand.Visibility == Visibility.Visible &&
            IsCanvasPointInsideElement(BtnCanvasExpand, canvasLocalPt, pad: 4.0))
        {
            return true;
        }
        if (BtnRestoreSidebar.Visibility == Visibility.Visible &&
            IsCanvasPointInsideElement(BtnRestoreSidebar, canvasLocalPt, pad: 4.0))
        {
            return true;
        }
        if (BtnRemovePdf.Visibility == Visibility.Visible &&
            IsCanvasPointInsideElement(BtnRemovePdf, canvasLocalPt, pad: 4.0))
        {
            return true;
        }
        // Allow tapping/selecting the Page Title with Pen or Touch when that device is in Select, Pan, or Text mode
        // (or while the title box is already focused for editing), while letting Pen/Marker draw freely when in ink mode.
        var effectiveTool = toolOverride ?? _deviceToolState.GetSelection(device).Tool;
        if (TxtPageTitle.Visibility == Visibility.Visible &&
            (effectiveTool is CanvasTool.Select or CanvasTool.Pan or CanvasTool.Text || TxtPageTitle.IsKeyboardFocused) &&
            IsCanvasPointInsideElement(TxtPageTitle, canvasLocalPt, pad: 6.0))
        {
            return true;
        }
        return false;
    }

    private bool IsCanvasPointInsideElement(FrameworkElement element, Point canvasLocalPt, double pad = 4.0)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }
        try
        {
            var pt = _canvas.TransformToVisual(element).Transform(canvasLocalPt);
            return pt.X >= -pad && pt.Y >= -pad && pt.X <= element.ActualWidth + pad && pt.Y <= element.ActualHeight + pad;
        }
        catch
        {
            return false;
        }
    }

    private void BtnConfirmLinkPosition_Click(object sender, RoutedEventArgs e)
    {
        var session = _linkPickerSession;
        if (session == null) return;

        // Capture the EXACT viewport top-left world position, zoom level, AND the page the user actually switched to!
        double targetZoom = Math.Max(0.15, _canvas.Camera.Zoom);
        double targetX = Math.Max(0.0, -_canvas.Camera.PanX / targetZoom);
        double targetY = Math.Max(0.0, -_canvas.Camera.PanY / targetZoom);

        string finalNotebookId = _currentNotebook?.Id ?? session.TargetNotebookId;
        string finalSectionId = _currentSection?.Id ?? session.TargetSectionId;
        string finalPageId = _currentPage?.Id ?? session.TargetPageId;
        string finalDisplayText = session.DisplayText;
        if (finalPageId != session.TargetPageId && _currentPage != null)
        {
            // If the user switched pages while picking and hadn't typed a custom label (or kept the old page's title),
            // update the display text to the newly chosen page's title!
            string? oldTargetTitle = _notebooks
                .SelectMany(n => n.Sections)
                .SelectMany(s => s.Pages)
                .FirstOrDefault(p => p.Id == session.TargetPageId)?.Title;
            if (string.IsNullOrWhiteSpace(finalDisplayText) ||
                string.Equals(finalDisplayText, oldTargetTitle, StringComparison.Ordinal))
            {
                finalDisplayText = _currentPage.Title;
            }
        }

        _linkPickerSession = null;
        _canvas.IsPickingLinkPosition = false;
        LinkPositionPickerBanner.Visibility = Visibility.Collapsed;

        // Return smoothly to the origin page & camera where the link belongs
        NavigateToPageById(session.OriginPageId);
        _canvas.Camera.PanX = session.OriginPanX;
        _canvas.Camera.PanY = session.OriginPanY;
        _canvas.Camera.SetZoomClamped(session.OriginZoom);
        _widgetsLayer.FlushRunningStopwatchesToModels();
        _canvas.SyncCameraToDocument();
        _canvas.InvalidateCanvas();

        var created = new CanvasLink
        {
            Id = session.ExistingLink?.Id ?? Guid.NewGuid().ToString("N"),
            Kind = CanvasLinkKind.InternalPage,
            DisplayText = finalDisplayText,
            TargetNotebookId = finalNotebookId,
            TargetSectionId = finalSectionId,
            TargetPageId = finalPageId,
            TargetWorldX = targetX,
            TargetWorldY = targetY,
            TargetZoom = targetZoom,
            TargetIsExactViewport = true,
            ColorArgb = session.ExistingLink?.ColorArgb ?? 0xFF7C3AED
        };

        if (session.ExistingLink != null)
        {
            var liveExisting = _canvas.Document.Links.FirstOrDefault(l => l.Id == session.ExistingLink.Id);
            if (liveExisting != null)
            {
                _canvas.UpdateCanvasLink(liveExisting, created);
            }
            else
            {
                _canvas.InsertCanvasLink(created);
            }
        }
        else
        {
            _canvas.InsertCanvasLink(created);
        }

        ShowTransientStatus("Page link added");
    }

    private void BtnCancelLinkPosition_Click(object sender, RoutedEventArgs e)
    {
        var session = _linkPickerSession;
        _linkPickerSession = null;
        _canvas.IsPickingLinkPosition = false;
        LinkPositionPickerBanner.Visibility = Visibility.Collapsed;

        if (session != null)
        {
            NavigateToPageById(session.OriginPageId);
            _canvas.Camera.PanX = session.OriginPanX;
            _canvas.Camera.PanY = session.OriginPanY;
            _canvas.Camera.SetZoomClamped(session.OriginZoom);
            _widgetsLayer.FlushRunningStopwatchesToModels();
        _canvas.SyncCameraToDocument();
            _canvas.InvalidateCanvas();
        }
    }

    private void NavigateToPageById(string pageId)
    {
        if (_currentPage?.Id == pageId) return;
        foreach (var nb in _notebooks)
        {
            foreach (var sec in nb.Sections)
            {
                var found = sec.Pages.FirstOrDefault(p => p.Id == pageId);
                if (found != null)
                {
                    CloseSettingsView();
                    SaveCurrentPageNow();
                    _currentNotebook = nb;
                    _currentSection = sec;
                    _currentPage = found;
                    RebuildNotebooksTree();
                    RebuildPagesList();
                    LoadSelectedPageDocument();
                    return;
                }
            }
        }
    }

    private void CopyLinkToCanvasPosition(double worldX, double worldY)
    {
        if (_currentNotebook == null || _currentSection == null || _currentPage == null) return;
        string uri = InfiniteCanvasControl.BuildInternalLinkUri(
            _currentNotebook.Id,
            _currentSection.Id,
            _currentPage.Id,
            _currentPage.Title,
            worldX,
            worldY);
        try
        {
            Clipboard.SetText(uri);
            ShowTransientStatus("Position link copied (Ctrl+V to paste)");
        }
        catch { }
    }

    private void NavigateToCanvasLink(CanvasLink link)
    {
        if (link.Kind == CanvasLinkKind.WebUrl)
        {
            if (string.IsNullOrWhiteSpace(link.Url)) return;
            try
            {
                if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
                {
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                AppDialog.ShowWarning(this, "Open Link", $"Could not open URL:\n{ex.Message}");
            }
            return;
        }

        // Internal Page / Position / PDF Page Link
        if (string.IsNullOrWhiteSpace(link.TargetPageId)) return;

        Notebook? targetNb = null;
        Section? targetSec = null;
        NotePage? targetPage = null;
        foreach (var nb in _notebooks)
        {
            foreach (var sec in nb.Sections)
            {
                var found = sec.Pages.FirstOrDefault(p => p.Id == link.TargetPageId);
                if (found != null)
                {
                    targetNb = nb;
                    targetSec = sec;
                    targetPage = found;
                    break;
                }
            }
            if (targetPage != null) break;
        }

        if (targetNb == null || targetSec == null || targetPage == null)
        {
            AppDialog.ShowInfo(this, "Page Link", "The linked page could not be found in any currently open notebook.");
            return;
        }

        CloseSettingsView();
        if (_currentPage?.Id != targetPage.Id)
        {
            SaveCurrentPageNow();
            _currentNotebook = targetNb;
            _currentSection = targetSec;
            _currentPage = targetPage;
            RebuildNotebooksTree();
            RebuildPagesList();
            LoadSelectedPageDocument();
        }

        Dispatcher.BeginInvoke(() =>
        {
            _canvas.JumpToWorldPosition(
                link.TargetWorldX,
                link.TargetWorldY,
                link.TargetPdfPageIndex,
                link.TargetZoom,
                link.TargetIsExactViewport);
        }, DispatcherPriority.Loaded);
    }

    private void BtnInsertEmoji_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = sender as UIElement ?? BtnInsertEmoji;
        ToolConfigPopup.Child = EmojiPickerPopup.Build(emoji =>
        {
            ToolConfigPopup.IsOpen = false;
            _canvas.InsertEmojiText(emoji);
        });
        ToolConfigPopup.IsOpen = true;
    }

    private void BtnHomePaste_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == null) return;
        if (_widgetsLayer.CanPasteWidgetFromClipboard() && _widgetsLayer.PasteWidgetFromClipboard(_lastCanvasClickWorld))
        {
            return;
        }
        _canvas.PasteFromClipboard((bytes, name) => _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, name), plainTextOnly: false);
    }

    private void BtnHomePasteDrop_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = BtnHomePaste;
        var card = new Border
        {
            Width = 176,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4)
        };
        var sp = new StackPanel();
        var style = (Style)FindResource("PopupOptionButtonStyle");

        var btnNormal = new Button { Content = "Paste  (Ctrl+V)", Style = style, Padding = new Thickness(10, 7, 10, 7) };
        btnNormal.Click += (_, _) =>
        {
            ToolConfigPopup.IsOpen = false;
            BtnHomePaste_Click(sender, e);
        };
        var btnPlain = new Button { Content = "Paste Plain Text", Style = style, Padding = new Thickness(10, 7, 10, 7) };
        btnPlain.Click += (_, _) =>
        {
            ToolConfigPopup.IsOpen = false;
            if (_currentPage != null)
            {
                _canvas.PasteFromClipboard((bytes, name) => _repository.EmbedImageBytesForPage(_currentPage.Id, bytes, name), plainTextOnly: true);
            }
        };
        sp.Children.Add(btnNormal);
        sp.Children.Add(btnPlain);
        card.Child = sp;
        AppLocalization.TranslateVisualTree(card);
        ToolConfigPopup.Child = card;
        ToolConfigPopup.IsOpen = true;
    }

    private void BtnHomeCut_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetsLayer.HasSelectedWidget && _widgetsLayer.CutSelectedWidgetToClipboard()) return;
        _canvas.CutSelectionToClipboard();
    }

    private void BtnHomeCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetsLayer.HasSelectedWidget && _widgetsLayer.CopySelectedWidgetToClipboard()) return;
        _canvas.CopySelectionToClipboard();
    }
    private void BtnFormatPainter_Click(object sender, RoutedEventArgs e) => _canvas.ToggleFormatPainter(lockContinuous: false);

    private void BtnLayoutSwitcher_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = BtnLayoutSwitcher;
        _appSettings.EnsureLayoutNormalized();

        var card = new Border
        {
            Width = 248,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 10)
        };
        var sp = new StackPanel();
        var activeStyle = (Style)FindResource("ActivePopupOptionButtonStyle");
        var normalStyle = (Style)FindResource("PopupOptionButtonStyle");

        void ApplyLayoutUpdate()
        {
            _appSettings.HasIndependentLayoutSettings = true;
            _appSettings.LayoutMode = (_appSettings.SectionsPosition, _appSettings.PagesPosition) switch
            {
                (SectionsPanePosition.Top, PagesPanePosition.Right) => NavigationLayoutMode.TopSectionsRightPages,
                (SectionsPanePosition.Top, PagesPanePosition.Left) => NavigationLayoutMode.TopSectionsLeftPages,
                (SectionsPanePosition.Right, PagesPanePosition.Right) => NavigationLayoutMode.RightVertical,
                _ => NavigationLayoutMode.LeftVertical
            };
            _repository.SaveAppSettings(_appSettings);
            ApplyNavigationLayout();
            _settingsView?.Rebuild();
            BtnLayoutSwitcher_Click(sender, e);
        }

        sp.Children.Add(new TextBlock
        {
            Text = "Notebooks & Sections",
            Foreground = new SolidColorBrush(Color.FromRgb(180, 180, 190)),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 0, 0, 5)
        });
        var secGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var (pos, lbl) in new (SectionsPanePosition, string)[]
        {
            (SectionsPanePosition.Left, "Left"),
            (SectionsPanePosition.Right, "Right"),
            (SectionsPanePosition.Top, "Top")
        })
        {
            var cap = pos;
            var btn = new Button
            {
                Content = lbl,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Style = _appSettings.SectionsPosition == pos ? activeStyle : normalStyle,
                Padding = new Thickness(6, 6, 6, 6),
                Margin = new Thickness(2)
            };
            btn.Click += (_, _) =>
            {
                _appSettings.SectionsPosition = cap;
                ApplyLayoutUpdate();
            };
            secGrid.Children.Add(btn);
        }
        sp.Children.Add(secGrid);

        sp.Children.Add(new TextBlock
        {
            Text = "Pages List",
            Foreground = new SolidColorBrush(Color.FromRgb(180, 180, 190)),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 0, 0, 5)
        });
        var pgGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (pos, lbl) in new (PagesPanePosition, string)[]
        {
            (PagesPanePosition.Left, "Left"),
            (PagesPanePosition.Right, "Right")
        })
        {
            var cap = pos;
            var btn = new Button
            {
                Content = lbl,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Style = _appSettings.PagesPosition == pos ? activeStyle : normalStyle,
                Padding = new Thickness(6, 6, 6, 6),
                Margin = new Thickness(2)
            };
            btn.Click += (_, _) =>
            {
                _appSettings.PagesPosition = cap;
                ApplyLayoutUpdate();
            };
            pgGrid.Children.Add(btn);
        }
        sp.Children.Add(pgGrid);

        card.Child = sp;
        AppLocalization.TranslateVisualTree(card);
        ToolConfigPopup.Child = card;
        ToolConfigPopup.IsOpen = true;
    }

    private void RebuildTopSectionTabs()
    {
        TopSectionTabsPanel.Children.Clear();
        if (_currentNotebook == null) return;

        // Update notebook switcher pill on the left (matching screenshot #2: [📘 Notebook Name ⌄])
        var nbPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nbPanel.Children.Add(new Border
        {
            Width = 14,
            Height = 16,
            CornerRadius = new CornerRadius(2),
            Background = ParseBrush(_currentNotebook.ColorHex, "#0EA5E9"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        var nbName = new TextBlock
        {
            Text = _currentNotebook.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        nbName.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        nbPanel.Children.Add(nbName);
        var chev = new TextBlock
        {
            Text = " ⌄",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        chev.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        nbPanel.Children.Add(chev);
        BtnTopNotebookPicker.Content = nbPanel;
        BtnTopNotebookPicker.ContextMenu = BuildNotebookContextMenu(_currentNotebook);

        // Build OneNote-style rounded-top coloured section tabs (supports drag-and-drop reordering & page drops!)
        _touchSectionDropTargets.RemoveAll(t => t.IsTopTab);
        var tabAccentBrush = (Brush)FindResource("OneNotePurple");
        foreach (var sec in _currentNotebook.Sections)
        {
            bool isActive = _currentSection?.Id == sec.Id;
            var tabBg = ParseBrush(sec.ColorHex, "#394978");

            var tabHost = new Grid { AllowDrop = true, VerticalAlignment = VerticalAlignment.Bottom };
            var leftDropLine = new Border
            {
                Width = 2.5,
                Background = tabAccentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            var rightDropLine = new Border
            {
                Width = 2.5,
                Background = tabAccentBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 1, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };

            var tab = new Border
            {
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Background = tabBg,
                Padding = new Thickness(14, isActive ? 7 : 5, 14, isActive ? 7 : 5),
                Margin = new Thickness(0, isActive ? 0 : 4, 2, 0),
                MinWidth = 76,
                Cursor = Cursors.Hand,
                Opacity = isActive ? 1.0 : 0.88,
                AllowDrop = true,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            Stylus.SetIsPressAndHoldEnabled(tab, false);

            tab.Child = new TextBlock
            {
                Text = sec.Name,
                Foreground = GetContrastingTabTextBrush(tabBg),
                FontSize = 12.5,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var capturedNb = _currentNotebook;
            var capturedSec = sec;
            _touchSectionDropTargets.Add(new TouchSectionDropTarget(tabHost, tab, Brushes.Transparent, capturedNb, capturedSec, IsTopTab: true));

            void CancelTabLongPress()
            {
                if (_sectionLongPressTimer != null)
                {
                    _sectionLongPressTimer.Stop();
                    _sectionLongPressTimer = null;
                }
                _sectionLongPressArmed = false;
            }

            tab.PreviewMouseLeftButtonDown += (_, e) =>
            {
                CancelTabLongPress();
                _sectionDragStartPoint = e.GetPosition(this);
                _sectionDragCandidate = (capturedNb.Id, capturedSec.Id);
                _sectionDragIsStylusOrTouch = e.StylusDevice != null;
                _suppressNextSectionClick = false;
                if (_sectionDragIsStylusOrTouch)
                {
                    _sectionLongPressArmed = false;
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        if (_sectionLongPressTimer != timer) return;
                        _sectionLongPressTimer = null;
                        if (_sectionDragCandidate == (capturedNb.Id, capturedSec.Id) && Mouse.LeftButton == MouseButtonState.Pressed)
                        {
                            _sectionLongPressArmed = true;
                            tab.Opacity = 0.65;
                        }
                    };
                    _sectionLongPressTimer = timer;
                    timer.Start();
                }
                else
                {
                    _sectionLongPressArmed = true;
                }
            };

            tab.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _sectionDragCandidate != (capturedNb.Id, capturedSec.Id)) return;
                var pos = e.GetPosition(this);
                double dx = pos.X - _sectionDragStartPoint.X;
                double dy = pos.Y - _sectionDragStartPoint.Y;
                if (_sectionDragIsStylusOrTouch && !_sectionLongPressArmed)
                {
                    if (Math.Abs(dx) > 12.0 || Math.Abs(dy) > 12.0)
                    {
                        CancelTabLongPress();
                        _sectionDragCandidate = null;
                    }
                    return;
                }
                if (Math.Abs(dx) < 8.0 && Math.Abs(dy) < 8.0) return;

                CancelTabLongPress();
                _suppressNextSectionClick = true;
                tab.Opacity = 0.45;
                try
                {
                    var data = new DataObject();
                    data.SetData("BetterNotesSectionDrag", $"{capturedNb.Id}|{capturedSec.Id}");
                    DragDrop.DoDragDrop(tab, data, DragDropEffects.Move);
                }
                finally
                {
                    tab.Opacity = _currentSection?.Id == capturedSec.Id ? 1.0 : 0.88;
                    _sectionDragCandidate = null;
                    _sectionDragIsStylusOrTouch = false;
                    _sectionLongPressArmed = false;
                }
            };

            tab.PreviewMouseLeftButtonUp += (_, _) =>
            {
                CancelTabLongPress();
                _sectionDragCandidate = null;
                _sectionDragIsStylusOrTouch = false;
            };

            tab.MouseEnter += (_, _) => { if (_currentSection?.Id != capturedSec.Id) tab.Opacity = 1.0; };
            tab.MouseLeave += (_, _) => { if (_currentSection?.Id != capturedSec.Id) tab.Opacity = 0.88; };
            tab.MouseLeftButtonUp += (_, _) =>
            {
                if (_suppressNextSectionClick)
                {
                    _suppressNextSectionClick = false;
                    return;
                }
                CloseSettingsView();
                if (_currentSection?.Id == capturedSec.Id) return;
                SaveCurrentPageNow();
                _currentNotebook = capturedNb;
                _currentSection = capturedSec;
                _currentPage = capturedSec.Pages.FirstOrDefault();
                SetSingleSelectedPage(_currentPage);
                RebuildNotebooksTree();
                RebuildPagesList();
                LoadSelectedPageDocument();
            };

            // Allow dragging tabs horizontally to reorder sections OR dropping pages onto top section tabs!
            tabHost.DragOver += (_, de) =>
            {
                if (de.Data.GetDataPresent("BetterNotesSectionDrag") &&
                    de.Data.GetData("BetterNotesSectionDrag") is string payload)
                {
                    var parts = payload.Split('|');
                    if (parts.Length == 2 && parts[0] == capturedNb.Id && parts[1] != capturedSec.Id)
                    {
                        bool insertBefore = de.GetPosition(tabHost).X < (tabHost.ActualWidth * 0.5);
                        leftDropLine.Visibility = insertBefore ? Visibility.Visible : Visibility.Collapsed;
                        rightDropLine.Visibility = insertBefore ? Visibility.Collapsed : Visibility.Visible;
                        de.Effects = DragDropEffects.Move;
                        de.Handled = true;
                        return;
                    }
                    leftDropLine.Visibility = Visibility.Collapsed;
                    rightDropLine.Visibility = Visibility.Collapsed;
                    de.Effects = DragDropEffects.None;
                    return;
                }

                leftDropLine.Visibility = Visibility.Collapsed;
                rightDropLine.Visibility = Visibility.Collapsed;
                if ((!de.Data.GetDataPresent("BetterNotesPageId") && !de.Data.GetDataPresent("BetterNotesPageIds")) ||
                    _currentSection?.Id == capturedSec.Id)
                {
                    de.Effects = DragDropEffects.None;
                    return;
                }
                tab.Opacity = 1.0;
                de.Effects = DragDropEffects.Move;
                de.Handled = true;
            };
            tabHost.DragLeave += (_, _) =>
            {
                leftDropLine.Visibility = Visibility.Collapsed;
                rightDropLine.Visibility = Visibility.Collapsed;
                if (_currentSection?.Id != capturedSec.Id) tab.Opacity = 0.88;
            };
            tabHost.Drop += (_, de) =>
            {
                leftDropLine.Visibility = Visibility.Collapsed;
                rightDropLine.Visibility = Visibility.Collapsed;
                if (de.Data.GetDataPresent("BetterNotesSectionDrag") &&
                    de.Data.GetData("BetterNotesSectionDrag") is string payload)
                {
                    var parts = payload.Split('|');
                    if (parts.Length == 2 && parts[0] == capturedNb.Id && parts[1] != capturedSec.Id)
                    {
                        bool insertBefore = de.GetPosition(tabHost).X < (tabHost.ActualWidth * 0.5);
                        ReorderSectionInNotebook(capturedNb, parts[1], capturedSec.Id, insertBefore);
                        de.Handled = true;
                    }
                    return;
                }

                if (_currentSection?.Id == capturedSec.Id) return;
                if (de.Data.GetDataPresent("BetterNotesPageIds") &&
                    de.Data.GetData("BetterNotesPageIds") is string[] pageIds &&
                    pageIds.Length > 0)
                {
                    _ = MovePageIdsToSectionAsync(pageIds, capturedNb, capturedSec);
                    de.Handled = true;
                }
                else if (de.Data.GetDataPresent("BetterNotesPageId") &&
                    de.Data.GetData("BetterNotesPageId") is string pageId)
                {
                    _ = MovePageIdsToSectionAsync([pageId], capturedNb, capturedSec);
                    de.Handled = true;
                }
            };

            var ctx = new ContextMenu();
            var miRename = new MenuItem { Header = AppLocalization.T("ctx.rename_section") };
            miRename.Click += (_, _) => RenameSection(capturedSec);
            var miColor = new MenuItem { Header = AppLocalization.T("ctx.change_color") };
            miColor.Click += (_, _) => ChangeSectionColor(capturedSec);
            var miExport = new MenuItem { Header = AppLocalization.T("ctx.export_section") };
            miExport.Click += (_, _) => _ = OpenExportDialogForScopeAsync(capturedNb, capturedSec, null, ExportScope.Section);
            var miDelete = new MenuItem
            {
                Header = AppLocalization.T("ctx.delete_section"),
                Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113))
            };
            miDelete.Click += (_, _) => DeleteSection(capturedNb, capturedSec);
            ctx.Items.Add(miRename);
            ctx.Items.Add(miColor);
            ctx.Items.Add(miExport);
            ctx.Items.Add(new Separator());
            ctx.Items.Add(miDelete);
            tab.ContextMenu = ctx;

            tabHost.Children.Add(tab);
            tabHost.Children.Add(leftDropLine);
            tabHost.Children.Add(rightDropLine);
            TopSectionTabsPanel.Children.Add(tabHost);
        }
    }

    private void BtnTopNotebookPicker_Click(object sender, RoutedEventArgs e)
    {
        AddToolPopup.IsOpen = false;
        ToolConfigPopup.PlacementTarget = BtnTopNotebookPicker;

        var card = new Border
        {
            Width = 230,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6)
        };
        var sp = new StackPanel();
        var activeStyle = (Style)FindResource("ActivePopupOptionButtonStyle");
        var normalStyle = (Style)FindResource("PopupOptionButtonStyle");

        foreach (var nb in _notebooks)
        {
            var capNb = nb;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new Border
            {
                Width = 12,
                Height = 14,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush(nb.ColorHex, "#0EA5E9"),
                Margin = new Thickness(0, 0, 8, 0)
            });
            row.Children.Add(new TextBlock { Text = nb.Name, Foreground = Brushes.White, FontSize = 12.5 });

            var btn = new Button
            {
                Content = row,
                Style = _currentNotebook?.Id == nb.Id ? activeStyle : normalStyle,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 1, 0, 1),
                ContextMenu = BuildNotebookContextMenu(capNb)
            };
            btn.Click += async (_, _) =>
            {
                ToolConfigPopup.IsOpen = false;
                CloseSettingsView();
                if (_currentNotebook?.Id == capNb.Id && _repository.IsNotebookMounted(capNb.Id)) return;
                SaveCurrentPageNow();
                var loaded = await EnsureNotebookLoadedAsync(capNb);
                if (loaded == null) return;
                _collapsedNotebookIds.Remove(loaded.Id);
                _currentNotebook = loaded;
                _currentSection = loaded.Sections.FirstOrDefault();
                _currentPage = _currentSection?.Pages.FirstOrDefault();
                SetSingleSelectedPage(_currentPage);
                RebuildNotebooksTree();
                RebuildPagesList();
                LoadSelectedPageDocument();
            };
            sp.Children.Add(btn);
        }

        sp.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(58, 58, 66)), Margin = new Thickness(4, 6, 4, 6) });

        var btnOpen = new Button { Content = "Open Notebook...", Style = normalStyle, Padding = new Thickness(8, 6, 8, 6) };
        btnOpen.Click += (_, _) => { ToolConfigPopup.IsOpen = false; BtnOpenNotebook_Click(sender, e); };
        var btnNew = new Button { Content = "+ New Notebook", Style = normalStyle, Padding = new Thickness(8, 6, 8, 6) };
        btnNew.Click += (_, _) => { ToolConfigPopup.IsOpen = false; BtnAddNotebook_Click(sender, e); };
        sp.Children.Add(btnOpen);
        sp.Children.Add(btnNew);

        card.Child = sp;
        AppLocalization.TranslateVisualTree(card);
        ToolConfigPopup.Child = card;
        ToolConfigPopup.IsOpen = true;
    }
}
