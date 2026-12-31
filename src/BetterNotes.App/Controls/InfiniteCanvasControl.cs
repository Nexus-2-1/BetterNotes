using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterNotes.App.Rendering;
using BetterNotes.App.Services;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using SkiaSharp;

namespace BetterNotes.App.Controls;

/// <summary>
/// Infinite 2D canvas (right & bottom) with strict device differentiation:
/// - Mouse Left Click/Drag: Select (marquee select, click select, move selection, double-click text)
/// - Mouse Middle Click/Drag (or Space+Drag): Pan canvas
/// - Touch (1 finger or 2 fingers): Always Pan & Pinch-to-Zoom (palm-safe)
/// - Pen / Stylus: Executes whichever tool is selected (Draw, Marker, Eraser, Select, Pan, Text),
///   plus native hardware button overrides (tail/erase button -> Eraser, barrel/select button -> Select).
/// </summary>
public sealed class InfiniteCanvasControl : Grid
{
    private enum PointerActiveMode
    {
        None,
        Draw,
        Erase,
        Select,
        Pan,
        SelectText,
        Shape,
        Laser,
        Snapshot,
        InsertSpace
    }

    private enum SelectionHandle
    {
        None,
        TopLeft,
        Top,
        TopRight,
        Left,
        Right,
        BottomLeft,
        Bottom,
        BottomRight,
        Rotate
    }

    private readonly FastSkiaCanvas _skCanvas;
    private readonly LiveInkOverlay _liveInkOverlay;
    private readonly Canvas _overlayCanvas;
    private readonly Border _floatingSelectionBar;
    private readonly Button _floatingColorButton;
    private readonly Button _floatingFillButton;
    private readonly Border _floatingFillDivider;
    private readonly Button _floatingTextBgButton;
    private readonly Border _floatingTextBgDivider;
    private readonly Button _floatingTextBorderButton;
    private readonly Button _floatingCropButton;
    private readonly Border _floatingActionDivider;
    private readonly Button _floatingCopyButton;
    private readonly Button _floatingDuplicateButton;
    private readonly Button _floatingBeautifyButton;
    private readonly Border _floatingDeleteDivider;
    private readonly Border _floatingPdfCopyBar;
    private readonly Button _floatingPdfCopyButton;
    private readonly CanvasRulerOverlay _rulerOverlay;
    private readonly ScrollBar _vScrollBar;
    private readonly ScrollBar _hScrollBar;
    private readonly StackPanel _bottomNavHost;
    private readonly Border _pdfPageNavBar;
    private readonly Button _btnPrevPdfPage;
    private readonly Button _btnNextPdfPage;
    private readonly TextBox _txtPdfPageNumber;
    private readonly TextBlock _txtPdfPageTotal;
    private readonly Border _zoomNavBar;
    private readonly Button _btnZoomResetValue;
    private readonly Button _btnZoomResetIcon;
    private readonly LayerPanelOverlay _layerPanel;
    private bool _isSyncingScrollBars;
    private bool _isDraggingScrollBar;
    private bool _isUpdatingPdfPageText;
    private bool _pdfPageInputDirty;
    private int _lastDisplayedPdfPageNum = -1;
    private int _lastDisplayedPdfPageTotal = -1;
    private int _lastDisplayedZoomPercent = -1;
    private readonly CanvasRenderer _renderer = new();
    private readonly PdfRenderService _pdfService;
    private readonly PdfTextService _pdfTextService;

    private PageDocument _document = new();
    private readonly ViewportCamera _camera = new();
    private readonly UndoRedoManager _history = new();
    private readonly PanInertiaController _panInertia = new();
    private readonly Stopwatch _motionClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _motionTimer;
    private readonly DispatcherTimer _shapeHoldTimer;
    private double _lastRenderFrameSec;
    private int _pdfRepaintPending;
    private Point _holdAnchorScreenPt;
    private RecognizedShape? _activeHoldShape;
    private List<InkPoint>? _activeHoldShapeWorldPoints;
    private List<List<InkPoint>>? _activeHoldShapeSubPaths;

    // Custom Polygon & Freeform Closed Loop shape state
    private readonly List<InkPoint> _polygonVerticesWorld = [];
    private bool _isBuildingPolygon;
    private Point _polygonHoverScreenPt;
    private readonly List<InkPoint> _freeformLoopPointsWorld = [];

    // Active drawing / erasing / panning state
    private InkStroke? _activeStroke;
    private PointerActiveMode _mouseMode = PointerActiveMode.None;
    private Point _lastMousePanPoint;
    private bool _isSpaceHeld;

    private (double WorldX, double WorldY)? _lastEraserWorld;
    private readonly List<InkStroke> _erasedInCurrentSwipe = [];
    private readonly List<InkStroke> _addedPiecesInCurrentSwipe = [];

    // Stylus / Pen tracking
    private PointerActiveMode _stylusMode = PointerActiveMode.None;
    private Point _lastStylusPanPoint;
    private uint? _activeNativePenPointerId;
    private bool _wpfStylusActive;
    private readonly NativePointerInput.POINTER_PEN_INFO[] _penHistoryBuffer = new NativePointerInput.POINTER_PEN_INFO[128];

    // Live geometric shape dragging state
    private bool _isDrawingShape;
    private (double X, double Y) _shapeStartWorld;
    private (double X, double Y) _shapeEndWorld;
    private InkToolKind _activeShapeToolKind = InkToolKind.Pen;
    private uint _activeShapeColorArgb = 0xFF000000;
    private double _activeShapeWidth = 2.4;

    // Insert Space tool state
    private double? _insertSpaceHoverWorldY;
    private bool _insertSpaceDragging;
    private double _insertSpaceAnchorWorldY;
    private double _insertSpaceCurrentDeltaY;
    private bool _insertSpaceAllowSplit;
    private bool _insertSpaceSnappedBetweenPdf;

    // Image OCR drag-selection state (using Select Text tool)
    private ImagePlacement? _imageOcrSelTarget;
    private ImageOcrResult? _imageOcrSelResult;
    private (double X, double Y) _imageOcrDragStartWorld;
    private bool _isDraggingImageOcrText;

    // Follow-mouse stamp placement state
    private SavedStamp? _placingStamp;
    private (double X, double Y)? _placingStampWorld;
    private readonly DispatcherTimer _liveDateTimeTimer;
    private StrokeLineStyle _activeShapeLineStyle = StrokeLineStyle.Solid;
    private DateTime _lastPenTapUtc = DateTime.MinValue;
    private Point _lastPenTapPoint;
    private bool _wasHoverEraseBtnDown;

    // Multi-touch tracking (2+ fingers always pinch-zoom/pan; 1 finger uses Touch's selected tool, default Pan)
    private readonly Dictionary<int, Point> _activeTouches = new();
    private readonly Dictionary<uint, Point> _activeNativeTouches = new();
    private PointerActiveMode _touchMode = PointerActiveMode.None;
    private uint? _touchToolPointerId;
    private int? _wpfTouchToolId;
    private bool _isMultiTouchNavigating;
    private Point _lastTouchMidpoint;
    private double _lastTouchDistance;
    private DateTime _lastTouchTapUtc = DateTime.MinValue;
    private Point _lastTouchTapPoint;

    // Unified Selection state (shared by Mouse Left & Pen Select / Pen Barrel button)
    private readonly HashSet<string> _selectedStrokeIds = [];
    private readonly HashSet<string> _selectedTextNoteIds = [];
    private readonly HashSet<string> _selectedImageIds = [];
    private readonly HashSet<string> _selectedEquationIds = [];
    private readonly HashSet<string> _selectedLinkIds = [];
    private bool _isMarqueeSelecting;
    private (double X, double Y) _marqueeAnchorWorld;
    private WorldRect? _marqueeWorld;
    private bool _isLassoSelecting;
    private readonly List<(double X, double Y)> _lassoPointsWorld = [];
    private bool _isMovingSelection;
    private (double X, double Y) _moveLastWorld;
    private double _moveAccumDeltaX;
    private double _moveAccumDeltaY;
    private SelectionHandle _activeScaleHandle = SelectionHandle.None;
    private WorldRect _scaleOrigBounds;
    private double _scaleHandlePadWorld;
    private double _rotateStartAngleRad;
    private string? _recentlyClearedTextNoteId;
    private DateTime _recentlyClearedTextNoteUtc = DateTime.MinValue;
    private string? _recentlyClearedEquationId;
    private DateTime _recentlyClearedEquationUtc = DateTime.MinValue;
    private string? _lastCommittedTapStrokeId;
    private DateTime _lastCommittedTapStrokeUtc = DateTime.MinValue;
    private List<StrokeGeometrySnapshot> _scaleBeforeStrokes = [];
    private List<TextNoteGeometrySnapshot> _scaleBeforeNotes = [];
    private List<ImageGeometrySnapshot> _scaleBeforeImages = [];
    private List<EquationGeometrySnapshot> _scaleBeforeEquations = [];
    private List<LinkGeometrySnapshot> _scaleBeforeLinks = [];

    // Single-axis pan lock & tap-to-select tracking (0 = unlocked, 1 = X only, 2 = Y only)
    private int _lockedPanAxis;
    private double _panAxisAccumX;
    private double _panAxisAccumY;
    private Point _panDownScreenPt;
    private double _panTotalTravelPx;
    private bool _panCanTapSelect;

    // Link long-press (450ms -> select + context menu) vs quick tap (open link)
    private readonly DispatcherTimer _linkLongPressTimer;
    private CanvasLink? _pendingLinkPress;
    private Point _pendingLinkPressScreen;
    private bool _linkLongPressFired;

    // Magnetic ruler edge lock (-1 = top, +1 = bottom, 0 = freehand)
    private int _activeStrokeRulerEdge;

    // Snapshot capture drag state
    private Point _snapshotStartScreen;
    private Rect _snapshotCurrentScreenRect;
    private byte[]? _lastSnapshotPngBytes;
    private uint _lastSnapshotClipboardSeq;
    private (double Width, double Height)? _lastSnapshotWorldSize;

    // Deferred single-click object selection (so click+drag over an unselected object starts marquee/lasso instead of dragging it)
    private enum PendingClickSelectKind { TextNote, Equation, Link, Stroke, Image }
    private (PendingClickSelectKind Kind, string Id, Point StartScreen)? _pendingClickSelect;

    // Format painter & internal canvas clipboard state
    private const string CanvasClipboardFormat = "BetterNotes.CanvasItems.v1";
    private RichTextFormatState? _formatPainterState;
    private bool _formatPainterLocked;
    private DateTime _lastFormatPainterToggleUtc = DateTime.MinValue;
    private string? _internalClipboardJson;
    private int _pasteCascadeOffset;

    // Rich text note editing overlay (transparent & auto-sized to content)
    private TextNote? _editingTextNote;
    private RichTextBox? _activeRichTextBox;
    private bool _isSyncingRichText;
    private string _defaultTextFontFamily = "Calibri";
    private double _defaultTextFontSize = 16.0;
    private uint _defaultTextColorArgb = 0xFF1E293B;
    private uint _lastTextHighlightArgb = 0xFFFFFF00;

    // PDF Text Selection state
    private PdfPlacement? _pdfTextSelPlacement;
    private int _pdfTextSelPageIndex = -1;
    private PdfPageTextLayout? _pdfTextSelLayout;
    private int _pdfTextSelAnchorChar = -1;
    private int _pdfTextSelActiveChar = -1;
    private bool _isDraggingPdfText;
    private List<WorldRect> _pdfTextSelectionRectsWorld = [];
    private string _selectedPdfText = string.Empty;

    // PDF Search Highlights state
    private List<PdfSearchMatch> _pdfSearchMatches = [];
    private int _activePdfSearchMatchIndex = -1;
    private List<WorldRect> _allPdfSearchHighlightRects = [];
    private List<WorldRect> _activePdfSearchHighlightRects = [];

    // Tool configuration (used by Pen/Stylus; SelectionMode is shared by Mouse Left & Pen Select)
    private CanvasTool _currentTool = CanvasTool.Pen;
    public CanvasTool CurrentTool
    {
        get => _currentTool;
        set
        {
            if (_currentTool == value) return;
            _currentTool = value;
            if (value != CanvasTool.LaserPointer)
            {
                _liveInkOverlay?.ClearLaser();
                if (_stylusMode == PointerActiveMode.Laser) _stylusMode = PointerActiveMode.None;
                if (_mouseMode == PointerActiveMode.Laser) _mouseMode = PointerActiveMode.None;
            }
        }
    }
    public CanvasSelectionMode SelectionMode { get; set; } = CanvasSelectionMode.Lasso;
    public StrokeLineStyle ActiveLineStyle { get; set; } = StrokeLineStyle.Solid;
    public CanvasShapeKind ActiveShapeKind { get; set; } = CanvasShapeKind.Rectangle;
    public InkToolKind ShapeInkToolKind { get; set; } = InkToolKind.Pen;
    public bool LockShapeDrawingMode { get; set; }
    public bool SnapShapeToGrid { get; set; }
    public uint PenColorArgb { get; set; } = 0xFF000000;
    public double PenWidth { get; set; } = 2.4;
    public uint HighlighterColorArgb { get; set; } = 0x80FACC15;
    public double HighlighterWidth { get; set; } = 22.0;
    public double EraserRadiusPx { get; set; } = 18.0;
    public EraserMode EraserMode { get; set; } = EraserMode.Stroke;
    public bool EnableScratchOutGesture { get; set; } = true;
    public bool EnableHoldToShape { get; set; } = true;
    public bool LockPanToSingleAxis { get; set; } = true;
    public uint LaserColorArgb { get; set; } = 0xFFEF4444u;
    public bool LaserHoldAfterLift { get; set; }
    public bool IsPickingLinkPosition { get; set; }

    public ViewportCamera Camera => _camera;
    public PageDocument Document => _document;
    public UndoRedoManager History => _history;
    public PdfRenderService PdfService => _pdfService;
    public PdfTextService PdfTextService => _pdfTextService;
    public bool HasSelection =>
        _selectedStrokeIds.Count > 0 ||
        _selectedTextNoteIds.Count > 0 ||
        _selectedImageIds.Count > 0 ||
        _selectedEquationIds.Count > 0 ||
        _selectedLinkIds.Count > 0;
    public bool HasSelectedStrokes => _selectedStrokeIds.Count > 0;
    public bool HasSelectedFreehandStrokes => _document.Strokes.Any(s => _selectedStrokeIds.Contains(s.Id) && s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 1);
    public bool HasSelectedTextNotes => _selectedTextNoteIds.Count > 0;
    public bool HasSelectedEquations => _selectedEquationIds.Count > 0;
    public bool HasSelectedTextOrEquation => _selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0;
    public bool HasSelectedClosedShape => _document.Strokes.Any(s => _selectedStrokeIds.Contains(s.Id) && s.IsClosedShape);
    public bool IsRulerVisible => _rulerOverlay.Visibility == Visibility.Visible;
    public bool IsFormatPainterActive => _formatPainterState != null;
    public bool IsFormatPainterLocked => _formatPainterLocked;
    public bool HasPdfTextSelection => !string.IsNullOrEmpty(_selectedPdfText);
    public bool IsEditingText => _activeRichTextBox != null && _editingTextNote != null;
    public bool IsActivelyInteracting =>
        _activeStroke != null ||
        _mouseMode != PointerActiveMode.None ||
        _stylusMode != PointerActiveMode.None ||
        _touchMode != PointerActiveMode.None ||
        _isMultiTouchNavigating ||
        _isDraggingScrollBar ||
        _panInertia.IsAnimating;
    private bool IsNavigatingNow =>
        _mouseMode == PointerActiveMode.Pan ||
        _stylusMode == PointerActiveMode.Pan ||
        _touchMode == PointerActiveMode.Pan ||
        _isMultiTouchNavigating ||
        _isDraggingScrollBar ||
        _isMovingSelection ||
        _activeScaleHandle != SelectionHandle.None ||
        _panInertia.IsAnimating;
    public string SelectedPdfText => _selectedPdfText;
    public int PdfSearchMatchCount => _pdfSearchMatches.Count;
    public int ActivePdfSearchMatchIndex => _activePdfSearchMatchIndex;

    public bool SelectAllLayers { get; set; }
    public bool EraseAllLayers { get; set; }

    public event Action? DocumentModified;
    public event Action? CameraChanged;
    public event Action? ViewportChanged;
    public event Action? HistoryChanged;
    public event Action? SelectionChanged;
    public event Action<string>? InputDeviceChanged;
    public event Action<InputDeviceKind, CanvasTool?>? ActiveInputDeviceActivated;
    public event Action<UIElement, uint>? RequestSelectionColorPicker;
    public event Action<UIElement, uint>? RequestShapeFillColorPicker;
    public event Action<UIElement, uint>? RequestTextNoteBoxBackgroundPicker;
    public event Action<UIElement, uint>? RequestTextNoteBoxBorderPicker;
    public event Action? ShapePlacementCompleted;
    public event Action<bool>? TextEditingStateChanged;
    public event Action<RichTextFormatState>? TextSelectionFormatChanged;
    public event Action<EquationNote>? EditEquationRequested;
    public event Action<CanvasLink>? EditLinkRequested;
    public event Action<CanvasLink>? LinkActivated;
    public event Action? SnapshotCopied;
    public event Action? SnapshotCompleted;
    public event Action<bool>? FormatPainterStateChanged;
    public event Action<double, double>? CopyLinkToPositionRequested;
    public event Action<double, double>? LinkPositionPicked;
    public event Action? PasteRequested;
    public event Action<CanvasShapeKind, InkStroke>? GraphShapeInserted;
    public event Action<InkStroke>? EditGraphLabelsRequested;
    public event Action<TextNote>? EditDateTimeFormatRequested;
    public event Action? InsertSpaceCancelled;
    public event Action<IReadOnlyList<InkStroke>>? SaveSelectedStrokesAsStampRequested;
    public event Action<ImagePlacement>? CopyImageOcrTextRequested;
    public event Action<ImagePlacement>? CropImageRequested;

    public InfiniteCanvasControl(PdfRenderService pdfService, PdfTextService pdfTextService)
    {
        _pdfService = pdfService;
        _pdfTextService = pdfTextService;
        _pdfService.PageRendered += OnPdfPageRendered;

        // Run inertial glide & smooth wheel easing at Background priority (4), strictly below
        // OS Input priority (5), so consecutive touch/mouse pans ALWAYS respond with 0ms delay.
        _motionTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(12)
        };
        _motionTimer.Tick += OnMotionTimerTick;

        _shapeHoldTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(620)
        };
        _shapeHoldTimer.Tick += OnShapeHoldTimerTick;

        _linkLongPressTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _linkLongPressTimer.Tick += OnLinkLongPressTimerTick;
        _history.StateChanged += () => HistoryChanged?.Invoke();

        Focusable = true;
        ClipToBounds = true;
        Background = Brushes.Transparent;

        _skCanvas = new FastSkiaCanvas();
        _skCanvas.PaintFullScene += OnPaintFullScene;
        _liveInkOverlay = new LiveInkOverlay();

        _overlayCanvas = new Canvas
        {
            Background = null,
            IsHitTestVisible = true
        };

        var colorBtnContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        colorBtnContent.Children.Add(new Border
        {
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = DrawingToolUiBuilder.CreatePaletteWheelBadge(13)
        });
        colorBtnContent.Children.Add(new TextBlock
        {
            Text = "Colour ⌄",
            VerticalAlignment = VerticalAlignment.Center
        });

        _floatingColorButton = new Button
        {
            Content = colorBtnContent,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Change colour, thickness, and line style of selected items"
        };
        _floatingColorButton.Click += (_, _) =>
        {
            if (HasSelection)
            {
                RequestSelectionColorPicker?.Invoke(_floatingColorButton, GetPrimarySelectedColorArgb());
            }
        };

        _floatingFillButton = new Button
        {
            Content = "Fill ⌄",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Change fill colour of selected shape (or right-click the shape)",
            Visibility = Visibility.Collapsed
        };
        _floatingFillButton.Click += (_, _) =>
        {
            if (HasSelectedClosedShape)
            {
                RequestShapeFillColorPicker?.Invoke(_floatingFillButton, GetPrimarySelectedShapeFillArgb());
            }
        };

        _floatingFillDivider = new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromRgb(68, 68, 76)),
            Margin = new Thickness(2, 0, 2, 0),
            Visibility = Visibility.Collapsed
        };

        _floatingTextBgButton = new Button
        {
            Content = "Bg ⌄",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Change text box background colour",
            Visibility = Visibility.Collapsed
        };
        _floatingTextBgButton.Click += (_, _) =>
        {
            if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
            {
                RequestTextNoteBoxBackgroundPicker?.Invoke(_floatingTextBgButton, GetPrimarySelectedTextNoteBoxBackgroundArgb());
            }
        };

        _floatingTextBgDivider = new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromRgb(68, 68, 76)),
            Margin = new Thickness(2, 0, 2, 0),
            Visibility = Visibility.Collapsed
        };

        _floatingTextBorderButton = new Button
        {
            Content = "Border ⌄",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Change text box border colour",
            Visibility = Visibility.Collapsed
        };
        _floatingTextBorderButton.Click += (_, _) =>
        {
            if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
            {
                RequestTextNoteBoxBorderPicker?.Invoke(_floatingTextBorderButton, GetPrimarySelectedTextNoteBoxBorderArgb());
            }
        };

        _floatingCropButton = new Button
        {
            Content = "✂ Crop",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Crop selected image",
            Visibility = Visibility.Collapsed
        };
        _floatingCropButton.Click += (_, _) =>
        {
            if (_selectedImageIds.Count == 1)
            {
                var imgTarget = _document.Images.FirstOrDefault(im => _selectedImageIds.Contains(im.Id));
                if (imgTarget != null) CropImageRequested?.Invoke(imgTarget);
            }
        };

        _floatingActionDivider = new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromRgb(68, 68, 76)),
            Margin = new Thickness(2, 0, 2, 0)
        };

        _floatingCopyButton = new Button
        {
            Content = CreateFloatingBarIcon(
                "M 5,2.5 L 11.5,2.5 L 11.5,10.5 L 5,10.5 Z M 2.5,5 L 5,5 M 2.5,5 L 2.5,12.5 L 9.5,12.5 L 9.5,10.5",
                Color.FromRgb(226, 232, 240)),
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(6, 4, 6, 4),
            ToolTip = "Copy (Ctrl+C)"
        };
        _floatingCopyButton.Click += (_, _) => CopySelectionToClipboard();

        _floatingDuplicateButton = new Button
        {
            Content = CreateFloatingBarIcon(
                "M 2,2.5 L 8.5,2.5 L 8.5,9.5 L 2,9.5 Z M 5.5,5.5 L 12,5.5 L 12,12.5 L 5.5,12.5 Z M 8.75,7.3 L 8.75,10.7 M 7.05,9 L 10.45,9",
                Color.FromRgb(226, 232, 240)),
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(6, 4, 6, 4),
            ToolTip = "Duplicate (Ctrl+D)"
        };
        _floatingDuplicateButton.Click += (_, _) => DuplicateSelection();

        _floatingBeautifyButton = new Button
        {
            Content = CreateFloatingBarIcon(
                "M 7,1.5 L 8.2,5.3 L 12,6.5 L 8.2,7.7 L 7,11.5 L 5.8,7.7 L 2,6.5 L 5.8,5.3 Z M 11.5,1.5 L 11.9,3 L 13.4,3.4 L 11.9,3.8 L 11.5,5.3 L 11.1,3.8 L 9.6,3.4 L 11.1,3 Z",
                Color.FromRgb(196, 181, 253),
                filled: true),
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(6, 4, 6, 4),
            ToolTip = "Beautify handwriting",
            Visibility = Visibility.Collapsed
        };
        _floatingBeautifyButton.Click += (_, _) => BeautifySelectedHandwriting();

        _floatingDeleteDivider = new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromRgb(68, 68, 76)),
            Margin = new Thickness(2, 0, 2, 0)
        };

        var floatingDeleteButton = new Button
        {
            Content = "🗑 Delete",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Delete selected items (Delete)"
        };
        floatingDeleteButton.Click += (_, _) => DeleteSelection();

        var barPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        barPanel.Children.Add(_floatingColorButton);
        barPanel.Children.Add(_floatingFillDivider);
        barPanel.Children.Add(_floatingFillButton);
        barPanel.Children.Add(_floatingTextBgButton);
        barPanel.Children.Add(_floatingTextBgDivider);
        barPanel.Children.Add(_floatingTextBorderButton);
        barPanel.Children.Add(_floatingCropButton);
        barPanel.Children.Add(_floatingActionDivider);
        barPanel.Children.Add(_floatingCopyButton);
        barPanel.Children.Add(_floatingDuplicateButton);
        barPanel.Children.Add(_floatingBeautifyButton);
        barPanel.Children.Add(_floatingDeleteDivider);
        barPanel.Children.Add(floatingDeleteButton);

        _floatingSelectionBar = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(82, 82, 92)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = barPanel
        };
        _overlayCanvas.Children.Add(_floatingSelectionBar);

        _floatingPdfCopyButton = new Button
        {
            Content = "📋 Copy Text",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Copy selected PDF text (Ctrl+C)"
        };
        _floatingPdfCopyButton.Click += (_, _) => CopySelectedPdfText();

        var floatingPdfClearBtn = new Button
        {
            Content = "✕",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(7, 4, 7, 4),
            FontSize = 11.5,
            ToolTip = "Clear text selection"
        };
        floatingPdfClearBtn.Click += (_, _) => ClearPdfTextSelection();

        var pdfCopyPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        pdfCopyPanel.Children.Add(_floatingPdfCopyButton);
        pdfCopyPanel.Children.Add(new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromRgb(68, 68, 76)),
            Margin = new Thickness(2, 0, 2, 0)
        });
        pdfCopyPanel.Children.Add(floatingPdfClearBtn);

        _floatingPdfCopyBar = new Border
        {
            Visibility = Visibility.Collapsed,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = pdfCopyPanel
        };
        _floatingPdfCopyBar.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        _floatingPdfCopyBar.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        _overlayCanvas.Children.Add(_floatingPdfCopyBar);

        _vScrollBar = CreateCanvasScrollBar(Orientation.Vertical);
        _vScrollBar.Scroll += OnVerticalScrollBarScroll;
        _hScrollBar = CreateCanvasScrollBar(Orientation.Horizontal);
        _hScrollBar.Scroll += OnHorizontalScrollBarScroll;

        (_pdfPageNavBar, _btnPrevPdfPage, _txtPdfPageNumber, _txtPdfPageTotal, _btnNextPdfPage) = BuildPdfPageNavigator();
        (_zoomNavBar, _btnZoomResetValue, _btnZoomResetIcon) = BuildZoomNavigator();

        _bottomNavHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 22, 22)
        };
        _bottomNavHost.Children.Add(_pdfPageNavBar);
        _bottomNavHost.Children.Add(_zoomNavBar);

        _layerPanel = new LayerPanelOverlay();
        _layerPanel.LayersVisualChanged += InvalidateCanvas;
        _layerPanel.LayersChanged += () =>
        {
            ClearSelection();
            DocumentModified?.Invoke();
            InvalidateCanvas();
        };
        _layerPanel.RenameLayerRequested += OnRenameLayerRequested;
        _layerPanel.DeleteLayerRequested += OnDeleteLayerRequested;

        _rulerOverlay = new CanvasRulerOverlay();

        Children.Add(_skCanvas);
        Children.Add(_liveInkOverlay);
        Children.Add(_overlayCanvas);
        Children.Add(_rulerOverlay);
        Children.Add(_vScrollBar);
        Children.Add(_hScrollBar);
        Children.Add(_layerPanel);
        Children.Add(_bottomNavHost);

        // Mouse events (strictly filtered so stylus/touch never leak here)
        MouseEnter += (_, _) => RestorePointerCursorIfHidden();
        MouseDown += OnCanvasMouseDown;
        MouseMove += OnCanvasMouseMove;
        MouseUp += OnCanvasMouseUp;
        MouseLeave += OnCanvasMouseLeave;
        MouseWheel += OnCanvasMouseWheel;

        // Stylus / Pen events (strictly filtered to TabletDeviceType.Stylus)
        StylusDown += OnCanvasStylusDown;
        StylusMove += OnCanvasStylusMove;
        StylusUp += OnCanvasStylusUp;
        StylusLeave += OnCanvasStylusLeave;
        StylusInAirMove += OnCanvasStylusInAirMove;
        StylusButtonDown += OnCanvasStylusButtonDown;

        // Touch events (strictly fingers: ALWAYS pan & pinch-zoom)
        TouchDown += OnCanvasTouchDown;
        TouchMove += OnCanvasTouchMove;
        TouchUp += OnCanvasTouchUp;
        TouchLeave += OnCanvasTouchUp;

        KeyDown += OnCanvasKeyDown;
        KeyUp += OnCanvasKeyUp;
        Unloaded += (_, _) =>
        {
            StopCameraMotion();
            ResetHoldToShapeState();
        };

        // Disable distracting OS stylus rings/flicks/tap feedback on the drawing canvas
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        SizeChanged += (_, _) =>
        {
            UpdateActiveTextBoxLayout();
            UpdateFloatingDeleteButton();
            UpdateNavigationChrome();
        };

        _liveDateTimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveDateTimeTimer.Tick += (_, _) => TickLiveDateTimeStamps();
        _liveDateTimeTimer.Start();
    }

    public void ApplyToolPreset(DrawingToolPreset preset)
    {
        switch (preset.Kind)
        {
            case DrawingToolKind.Pen:
                CurrentTool = CanvasTool.Pen;
                ShapeInkToolKind = InkToolKind.Pen;
                PenColorArgb = preset.ColorArgb;
                PenWidth = preset.Thickness;
                break;
            case DrawingToolKind.Highlighter:
                CurrentTool = CanvasTool.Highlighter;
                ShapeInkToolKind = InkToolKind.Highlighter;
                HighlighterColorArgb = preset.ColorArgb;
                HighlighterWidth = preset.Thickness;
                break;
            case DrawingToolKind.Eraser:
                CurrentTool = CanvasTool.Eraser;
                EraserRadiusPx = preset.Thickness;
                EraserMode = preset.EraserMode;
                break;
        }
        InvalidateCanvas();
    }

    public void ApplyShapeDrawingPreset(DrawingToolPreset preset)
    {
        if (preset.Kind == DrawingToolKind.Highlighter)
        {
            ShapeInkToolKind = InkToolKind.Highlighter;
            HighlighterColorArgb = preset.ColorArgb;
            HighlighterWidth = preset.Thickness;
        }
        else if (preset.Kind == DrawingToolKind.Pen)
        {
            ShapeInkToolKind = InkToolKind.Pen;
            PenColorArgb = preset.ColorArgb;
            PenWidth = preset.Thickness;
        }
    }

    public void LoadDocument(PageDocument doc)
    {
        StopCameraMotion();
        CancelShapeDrag();
        ResetHoldToShapeState();
        _activeStroke = null;
        _liveInkOverlay.Clear();
        HideEraserCursor();
        CommitActiveTextEdit();
        ClearSelection();
        ClearPdfTextSelection();
        ClearPdfSearchMatches();
        _document = doc;
        _document.EnsureDefaultLayer();
        _layerPanel.BindDocument(_document);
        _camera.PanX = Math.Min(0.0, doc.CameraPanX);
        _camera.PanY = Math.Min(0.0, doc.CameraPanY);
        _camera.SetZoomClamped(doc.CameraZoom <= 0 ? 1.0 : doc.CameraZoom);
        _history.Clear();
        _lastDisplayedPdfPageNum = -1;
        _lastDisplayedPdfPageTotal = -1;
        UpdateNavigationChrome();
        ViewportChanged?.Invoke();
        InvalidateCanvas();
        CameraChanged?.Invoke();
    }

    public void SyncCameraToDocument()
    {
        _document.CameraPanX = _camera.PanX;
        _document.CameraPanY = _camera.PanY;
        _document.CameraZoom = _camera.Zoom;
        UpdateNavigationChrome();
        ViewportChanged?.Invoke();
    }

    public void SetBackground(PaperBackground bg, double spacing)
    {
        _document.Background = bg;
        if (spacing > 0)
        {
            _document.BackgroundSpacing = spacing;
        }
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void SetBackgroundLineColor(uint argb)
    {
        _document.BackgroundLineColorArgb = argb;
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void SetPagePaperColor(uint argb)
    {
        _document.PagePaperColorArgb = argb;
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void AddPdfPlacement(PdfPlacement placement, Action? onExecuted = null, Action? onUndone = null)
    {
        StopCameraMotion();
        CommitActiveTextEdit();
        _history.Execute(new AddPdfPlacementAction(_document, placement, onExecuted, onUndone));
        _document.EnsureDefaultLayer();
        _layerPanel.Refresh();
        if (ActualWidth > 120 && ActualHeight > 120)
        {
            _camera.FramePdfWithRightSpace(placement, ActualWidth, ActualHeight, rightMarginRatio: 0.34);
            SyncCameraToDocument();
            CameraChanged?.Invoke();
        }
        DocumentModified?.Invoke();
        UpdateNavigationChrome();
        InvalidateCanvas();
    }

    public void RemovePdfPlacement(PdfPlacement placement)
    {
        int idx = _document.PdfPlacements.IndexOf(placement);
        if (idx < 0) return;

        StopCameraMotion();
        CommitActiveTextEdit();
        ClearPdfTextSelection();
        _history.Execute(new RemovePdfPlacementsAction(_document, [(placement, idx)]));
        _document.EnsureDefaultLayer();
        _layerPanel.Refresh();
        DocumentModified?.Invoke();
        UpdateNavigationChrome();
        InvalidateCanvas();
    }

    public void RemoveAllPdfPlacements()
    {
        if (_document.PdfPlacements.Count == 0) return;

        StopCameraMotion();
        CommitActiveTextEdit();
        ClearPdfTextSelection();
        var indexed = _document.PdfPlacements
            .Select((p, i) => (p, i))
            .ToList();
        _history.Execute(new RemovePdfPlacementsAction(_document, indexed));
        _document.EnsureDefaultLayer();
        _layerPanel.Refresh();
        DocumentModified?.Invoke();
        UpdateNavigationChrome();
        InvalidateCanvas();
    }

    private PdfPlacement? FindPdfPlacementAt(double wx, double wy)
    {
        for (int i = _document.PdfPlacements.Count - 1; i >= 0; i--)
        {
            var pdf = _document.PdfPlacements[i];
            if (pdf.GetTotalBounds().Contains(wx, wy))
            {
                return pdf;
            }
        }
        return null;
    }

    public void FrameFirstPdfWithRightSpace()
    {
        StopCameraMotion();
        if (_document.PdfPlacements.Count == 0 || ActualWidth <= 100 || ActualHeight <= 100)
        {
            ResetView();
            return;
        }

        _camera.FramePdfWithRightSpace(_document.PdfPlacements[0], ActualWidth, ActualHeight, rightMarginRatio: 0.34);
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    public void ZoomByFactor(double factor)
    {
        StopCameraMotion();
        double cx = ActualWidth > 0 ? ActualWidth * 0.5 : 400;
        double cy = ActualHeight > 0 ? ActualHeight * 0.5 : 300;
        _camera.ZoomAtScreenPoint(factor, cx, cy);
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    public void ResetZoom()
    {
        StopCameraMotion();
        if (Math.Abs(_camera.Zoom - 1.0) < 0.005)
        {
            UpdateZoomNavigator();
            return;
        }
        double cx = ActualWidth > 0 ? ActualWidth * 0.5 : 400;
        double cy = ActualHeight > 0 ? ActualHeight * 0.5 : 300;
        _camera.ZoomAtScreenPoint(1.0 / _camera.Zoom, cx, cy);
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    public void ResetView()
    {
        StopCameraMotion();
        _camera.ResetToTopLeft();
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    public void Undo()
    {
        CommitActiveTextEdit();
        if (_history.Undo())
        {
            PruneStaleSelectionIds();
            _layerPanel.Refresh();
            UpdateFloatingDeleteButton();
            UpdateNavigationChrome();
            DocumentModified?.Invoke();
            InvalidateCanvas();
        }
    }

    public void Redo()
    {
        CommitActiveTextEdit();
        if (_history.Redo())
        {
            PruneStaleSelectionIds();
            _layerPanel.Refresh();
            UpdateFloatingDeleteButton();
            UpdateNavigationChrome();
            DocumentModified?.Invoke();
            InvalidateCanvas();
        }
    }

    public void ClearSelection()
    {
        _liveInkOverlay.ClearLasso();
        _liveInkOverlay.ClearMarquee();
        if (!HasSelection && _marqueeWorld == null && _lassoPointsWorld.Count == 0)
        {
            return;
        }

        if (_selectedTextNoteIds.Count == 1)
        {
            _recentlyClearedTextNoteId = _selectedTextNoteIds.First();
            _recentlyClearedTextNoteUtc = DateTime.UtcNow;
        }
        if (_selectedEquationIds.Count == 1)
        {
            _recentlyClearedEquationId = _selectedEquationIds.First();
            _recentlyClearedEquationUtc = DateTime.UtcNow;
        }

        _selectedStrokeIds.Clear();
        _selectedTextNoteIds.Clear();
        _selectedImageIds.Clear();
        _selectedEquationIds.Clear();
        _selectedLinkIds.Clear();
        _marqueeWorld = null;
        _isMarqueeSelecting = false;
        _isLassoSelecting = false;
        _lassoPointsWorld.Clear();
        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        InvalidateCanvas();
    }

    public void DeleteSelection()
    {
        if (!HasSelection) return;

        var strokes = _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList();
        var notes = _document.TextNotes.Where(n => _selectedTextNoteIds.Contains(n.Id)).ToList();
        var images = _document.Images.Where(i => _selectedImageIds.Contains(i.Id)).ToList();
        var equations = _document.Equations.Where(e => _selectedEquationIds.Contains(e.Id)).ToList();
        var links = _document.Links.Where(l => _selectedLinkIds.Contains(l.Id)).ToList();

        if (strokes.Count == 0 && notes.Count == 0 && images.Count == 0 && equations.Count == 0 && links.Count == 0)
        {
            ClearSelection();
            return;
        }

        _history.Execute(new DeleteSelectionAction(_document, strokes, notes, images, equations, links));
        _selectedStrokeIds.Clear();
        _selectedTextNoteIds.Clear();
        _selectedImageIds.Clear();
        _selectedEquationIds.Clear();
        _selectedLinkIds.Clear();
        UpdateFloatingDeleteButton();
        UpdateNavigationChrome();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void RecolorSelection(uint argb, bool useExactAlpha)
    {
        if (!HasSelection) return;

        var strokeChanges = new List<(InkStroke Stroke, uint OldColor, uint NewColor)>();
        foreach (var s in _document.Strokes)
        {
            if (!_selectedStrokeIds.Contains(s.Id)) continue;
            uint targetColor;
            if (useExactAlpha)
            {
                targetColor = argb;
            }
            else if (s.Tool == InkToolKind.Highlighter)
            {
                byte currentAlpha = (byte)((s.ColorArgb >> 24) & 0xFF);
                byte hlAlpha = currentAlpha < 255 ? currentAlpha : (byte)0x80;
                targetColor = ((uint)hlAlpha << 24) | (argb & 0x00FFFFFFu);
            }
            else
            {
                targetColor = 0xFF000000u | (argb & 0x00FFFFFFu);
            }

            if (s.ColorArgb != targetColor)
            {
                strokeChanges.Add((s, s.ColorArgb, targetColor));
            }
        }

        var noteChanges = new List<(TextNote Note, uint OldColor, uint NewColor)>();
        foreach (var n in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(n.Id)) continue;
            uint targetColor = useExactAlpha ? argb : (0xFF000000u | (argb & 0x00FFFFFFu));
            if (n.ColorArgb != targetColor)
            {
                noteChanges.Add((n, n.ColorArgb, targetColor));
            }
        }

        var eqChanges = new List<(EquationNote Equation, uint OldColor, uint NewColor)>();
        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            uint targetColor = useExactAlpha ? argb : (0xFF000000u | (argb & 0x00FFFFFFu));
            if (eq.ColorArgb != targetColor)
            {
                eqChanges.Add((eq, eq.ColorArgb, targetColor));
            }
        }

        if (strokeChanges.Count == 0 && noteChanges.Count == 0 && eqChanges.Count == 0)
        {
            return;
        }

        _history.Execute(new RecolorSelectionAction(strokeChanges, noteChanges, eqChanges));
        if (noteChanges.Count > 0 || eqChanges.Count > 0)
        {
            NotifyTextSelectionFormat();
        }
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    private uint GetPrimarySelectedColorArgb()
    {
        var firstStroke = _document.Strokes.FirstOrDefault(s => _selectedStrokeIds.Contains(s.Id));
        if (firstStroke != null) return firstStroke.ColorArgb;
        var firstNote = _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
        if (firstNote != null) return firstNote.ColorArgb;
        var firstEq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
        if (firstEq != null) return firstEq.ColorArgb;
        return PenColorArgb;
    }

    public (bool HasStrokes, double Thickness, bool IsHighlighter, StrokeLineStyle LineStyle) GetPrimarySelectedStrokeStyle()
    {
        var firstStroke = _document.Strokes.FirstOrDefault(s => _selectedStrokeIds.Contains(s.Id));
        if (firstStroke == null)
        {
            return (false, PenWidth, false, ActiveLineStyle);
        }

        return (true, firstStroke.BaseWidth, firstStroke.Tool == InkToolKind.Highlighter, firstStroke.LineStyle);
    }

    public void RestyleSelectionThickness(double newThickness)
    {
        if (_selectedStrokeIds.Count == 0) return;
        double clamped = Math.Clamp(newThickness, 0.5, 48.0);
        var changes = new List<(InkStroke Stroke, double OldWidth, double NewWidth)>();
        foreach (var s in _document.Strokes)
        {
            if (!_selectedStrokeIds.Contains(s.Id)) continue;
            if (Math.Abs(s.BaseWidth - clamped) > 0.01)
            {
                changes.Add((s, s.BaseWidth, clamped));
            }
        }

        if (changes.Count == 0) return;
        _history.Execute(new RestyleSelectionThicknessAction(changes));
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void RestyleSelectionLineStyle(StrokeLineStyle newStyle)
    {
        if (_selectedStrokeIds.Count == 0) return;
        var changes = new List<(InkStroke Stroke, StrokeLineStyle OldStyle, StrokeLineStyle NewStyle)>();
        foreach (var s in _document.Strokes)
        {
            if (!_selectedStrokeIds.Contains(s.Id)) continue;
            if (s.LineStyle != newStyle)
            {
                changes.Add((s, s.LineStyle, newStyle));
            }
        }

        if (changes.Count == 0) return;
        _history.Execute(new RestyleSelectionLineStyleAction(changes));
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void RecolorSelectedTextNoteBox(uint? newBackgroundArgb, uint? newBorderArgb)
    {
        if (_selectedTextNoteIds.Count == 0 && _selectedEquationIds.Count == 0) return;
        var changes = new List<(TextNote Note, uint OldBg, uint NewBg, uint OldBorder, uint NewBorder)>();
        foreach (var n in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(n.Id)) continue;
            uint nextBg = newBackgroundArgb ?? n.BackgroundColorArgb;
            uint nextBorder = newBorderArgb ?? n.BorderColorArgb;
            if (n.BackgroundColorArgb != nextBg || n.BorderColorArgb != nextBorder)
            {
                changes.Add((n, n.BackgroundColorArgb, nextBg, n.BorderColorArgb, nextBorder));
            }
        }

        var eqChanges = new List<(EquationNote Equation, uint OldBg, uint NewBg, uint OldBorder, uint NewBorder)>();
        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            uint nextBg = newBackgroundArgb ?? eq.BackgroundColorArgb;
            uint nextBorder = newBorderArgb ?? eq.BorderColorArgb;
            if (eq.BackgroundColorArgb != nextBg || eq.BorderColorArgb != nextBorder)
            {
                eqChanges.Add((eq, eq.BackgroundColorArgb, nextBg, eq.BorderColorArgb, nextBorder));
            }
        }

        if (changes.Count == 0 && eqChanges.Count == 0) return;
        _history.Execute(new RecolorTextNoteBoxAction(changes, eqChanges));
        NotifyTextSelectionFormat();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public uint GetPrimarySelectedTextNoteBoxBackgroundArgb()
    {
        var note = _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
        if (note != null) return note.BackgroundColorArgb;
        var eq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
        return eq?.BackgroundColorArgb ?? 0;
    }

    public uint GetPrimarySelectedTextNoteBoxBorderArgb()
    {
        var note = _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
        if (note != null) return note.BorderColorArgb;
        var eq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
        return eq?.BorderColorArgb ?? 0;
    }

    public double GetPrimarySelectedTextNoteBorderThickness()
    {
        var note = _editingTextNote ?? _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
        if (note != null) return note.BorderThickness;
        var eq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
        return eq?.BorderThickness ?? 1.4;
    }

    public double GetPrimarySelectedTextNoteCornerRadius()
    {
        var note = _editingTextNote ?? _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
        if (note != null) return note.CornerRadius;
        var eq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
        return eq?.CornerRadius ?? 4.0;
    }

    public void RestyleSelectedTextNoteBoxChrome(double? borderThickness, double? cornerRadius)
    {
        if (_selectedTextNoteIds.Count == 0 && _selectedEquationIds.Count == 0) return;
        var changes = new List<(TextNote Note, double OldT, double NewT, double OldR, double NewR)>();
        var colorChanges = new List<(TextNote Note, uint OldBg, uint NewBg, uint OldBorder, uint NewBorder)>();
        var eqChanges = new List<(EquationNote Equation, double OldT, double NewT, double OldR, double NewR)>();
        var eqColorChanges = new List<(EquationNote Equation, uint OldBg, uint NewBg, uint OldBorder, uint NewBorder)>();

        foreach (var n in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(n.Id)) continue;
            double nextT = borderThickness.HasValue ? Math.Clamp(borderThickness.Value, 0.5, 12.0) : n.BorderThickness;
            double nextR = cornerRadius.HasValue ? Math.Clamp(cornerRadius.Value, 0.0, 40.0) : n.CornerRadius;
            if (Math.Abs(n.BorderThickness - nextT) > 0.01 || Math.Abs(n.CornerRadius - nextR) > 0.01)
            {
                changes.Add((n, n.BorderThickness, nextT, n.CornerRadius, nextR));
            }
            if (borderThickness.HasValue && (n.BorderColorArgb >> 24) == 0)
            {
                colorChanges.Add((n, n.BackgroundColorArgb, n.BackgroundColorArgb, n.BorderColorArgb, 0xFF64748Bu));
            }
        }

        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            double nextT = borderThickness.HasValue ? Math.Clamp(borderThickness.Value, 0.5, 12.0) : eq.BorderThickness;
            double nextR = cornerRadius.HasValue ? Math.Clamp(cornerRadius.Value, 0.0, 40.0) : eq.CornerRadius;
            if (Math.Abs(eq.BorderThickness - nextT) > 0.01 || Math.Abs(eq.CornerRadius - nextR) > 0.01)
            {
                eqChanges.Add((eq, eq.BorderThickness, nextT, eq.CornerRadius, nextR));
            }
            if (borderThickness.HasValue && (eq.BorderColorArgb >> 24) == 0)
            {
                eqColorChanges.Add((eq, eq.BackgroundColorArgb, eq.BackgroundColorArgb, eq.BorderColorArgb, 0xFF64748Bu));
            }
        }

        if (colorChanges.Count > 0 || eqColorChanges.Count > 0)
        {
            _history.Execute(new RecolorTextNoteBoxAction(colorChanges, eqColorChanges));
        }
        if (changes.Count > 0 || eqChanges.Count > 0)
        {
            _history.Execute(new RestyleTextNoteBoxChromeAction(changes, eqChanges));
        }
        if (changes.Count > 0 || colorChanges.Count > 0 || eqChanges.Count > 0 || eqColorChanges.Count > 0)
        {
            NotifyTextSelectionFormat();
            DocumentModified?.Invoke();
            InvalidateCanvas();
        }
    }

    public void InvalidateCanvas()
    {
        _skCanvas.InvalidateFullScene();
    }

    public void RestorePointerCursorIfHidden()
    {
        if (Cursor == Cursors.None)
        {
            SetCanvasCursor(Cursors.Arrow);
        }
    }

    private void SetCanvasCursor(Cursor cursor)
    {
        bool changed = Cursor != cursor || _skCanvas.Cursor != cursor;
        if (!changed) return;
        Cursor = cursor;
        _skCanvas.Cursor = cursor;
        Mouse.UpdateCursor();
    }

    private void BeginInteractivePan(Point startScreenPt, bool allowTapSelect = true)
    {
        _lockedPanAxis = 0;
        _panAxisAccumX = 0;
        _panAxisAccumY = 0;
        _panDownScreenPt = startScreenPt;
        _panTotalTravelPx = 0;
        _panCanTapSelect = allowTapSelect;
        _panInertia.BeginDrag(allowFlickBoost: true);
        StopMotionLoop();
    }

    private void ApplyInteractivePanDelta(double dx, double dy)
    {
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return;

        _panTotalTravelPx += Math.Sqrt((dx * dx) + (dy * dy));
        if (_panTotalTravelPx > 8.0)
        {
            CancelLinkPressTracking();
        }

        if (LockPanToSingleAxis)
        {
            if (_lockedPanAxis == 0)
            {
                _panAxisAccumX += dx;
                _panAxisAccumY += dy;
                double absX = Math.Abs(_panAxisAccumX);
                double absY = Math.Abs(_panAxisAccumY);
                if (Math.Max(absX, absY) >= 8.0)
                {
                    _lockedPanAxis = absX > absY * 1.15 ? 1 : 2;
                }
                else
                {
                    // Before threshold, follow dominant instant axis so there's zero diagonal wobble
                    if (Math.Abs(dx) > Math.Abs(dy)) dy = 0;
                    else dx = 0;
                }
            }

            if (_lockedPanAxis == 1) dy = 0;
            else if (_lockedPanAxis == 2) dx = 0;
        }

        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return;

        _camera.PanByScreenDelta(dx, dy);
        _panInertia.RecordDragSample(dx, dy, _motionClock.Elapsed.TotalSeconds);
        SyncCameraToDocument();
        if (_activeRichTextBox != null) UpdateActiveTextBoxLayout();
        if (HasSelection || HasPdfTextSelection) UpdateFloatingDeleteButton();
        ViewportChanged?.Invoke();
        InvalidateCanvas();
    }

    private void EndInteractivePan()
    {
        bool wasCleanTap = _panTotalTravelPx < 6.0;
        bool linkHandled = FinishLinkPressOnRelease(wasCleanTap);

        if (wasCleanTap && IsPickingLinkPosition)
        {
            var (wx, wy) = _camera.ScreenToWorld(_panDownScreenPt.X, _panDownScreenPt.Y);
            LinkPositionPicked?.Invoke(Math.Max(0, wx), Math.Max(0, wy));
            return;
        }

        if (!linkHandled && wasCleanTap && _panCanTapSelect)
        {
            if (TrySelectObjectAtScreenPoint(_panDownScreenPt))
            {
                return;
            }
        }

        if (_panInertia.EndDrag(_motionClock.Elapsed.TotalSeconds))
        {
            EnsureMotionLoopRunning();
        }
        else
        {
            InvalidateCanvas();
            CameraChanged?.Invoke();
        }
    }

    private bool TrySelectObjectAtScreenPoint(Point screenPt)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenPt.X, screenPt.Y);
        var hitNote = FindTextNoteAt(wx, wy);
        var hitEq = hitNote == null ? FindEquationAt(wx, wy) : null;
        var hitLink = (hitNote == null && hitEq == null) ? FindLinkAt(wx, wy) : null;
        var hitStroke = (hitNote == null && hitEq == null && hitLink == null) ? FindStrokeAt(wx, wy) : null;
        var hitImg = (hitNote == null && hitEq == null && hitLink == null && hitStroke == null) ? FindImageAt(wx, wy) : null;

        if (hitNote == null && hitEq == null && hitLink == null && hitStroke == null && hitImg == null)
        {
            if (HasSelection)
            {
                ClearSelection();
                return true;
            }
            return false;
        }

        _selectedStrokeIds.Clear();
        _selectedTextNoteIds.Clear();
        _selectedImageIds.Clear();
        _selectedEquationIds.Clear();
        _selectedLinkIds.Clear();

        if (hitNote != null) _selectedTextNoteIds.Add(hitNote.Id);
        else if (hitEq != null) _selectedEquationIds.Add(hitEq.Id);
        else if (hitLink != null) _selectedLinkIds.Add(hitLink.Id);
        else if (hitStroke != null) _selectedStrokeIds.Add(hitStroke.Id);
        else if (hitImg != null) _selectedImageIds.Add(hitImg.Id);

        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        InvalidateCanvas();
        return true;
    }

    private void BeginLinkPressTracking(CanvasLink link, Point screenPos)
    {
        _linkLongPressTimer.Stop();
        _pendingLinkPress = link;
        _pendingLinkPressScreen = screenPos;
        _linkLongPressFired = false;
        _linkLongPressTimer.Start();
    }

    private void CancelLinkPressTracking()
    {
        _linkLongPressTimer.Stop();
        _pendingLinkPress = null;
        _linkLongPressFired = false;
    }

    private bool FinishLinkPressOnRelease(bool wasTap)
    {
        var link = _pendingLinkPress;
        bool fired = _linkLongPressFired;
        _linkLongPressTimer.Stop();
        _pendingLinkPress = null;
        _linkLongPressFired = false;

        if (fired) return true;
        if (link != null && wasTap)
        {
            LinkActivated?.Invoke(link);
            return true;
        }
        return false;
    }

    private void OnLinkLongPressTimerTick(object? sender, EventArgs e)
    {
        _linkLongPressTimer.Stop();
        var link = _pendingLinkPress;
        if (link == null) return;

        _linkLongPressFired = true;
        _pendingLinkPress = null;

        // Cancel in-flight pan or select capture so the link becomes cleanly selected with context menu open
        if (_mouseMode == PointerActiveMode.Pan || _mouseMode == PointerActiveMode.Select)
        {
            _mouseMode = PointerActiveMode.None;
            ReleaseMouseCapture();
        }
        if (_stylusMode == PointerActiveMode.Pan || _stylusMode == PointerActiveMode.Select)
        {
            _stylusMode = PointerActiveMode.None;
            if (_wpfStylusActive) ReleaseStylusCapture();
        }
        if (_touchMode == PointerActiveMode.Pan || _touchMode == PointerActiveMode.Select)
        {
            _touchMode = PointerActiveMode.None;
        }
        _isMovingSelection = false;
        _isMarqueeSelecting = false;
        _isLassoSelecting = false;

        _selectedStrokeIds.Clear();
        _selectedTextNoteIds.Clear();
        _selectedImageIds.Clear();
        _selectedEquationIds.Clear();
        _selectedLinkIds.Clear();
        _selectedLinkIds.Add(link.Id);
        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        InvalidateCanvas();

        TryShowSelectionOrShapeContextMenu(_pendingLinkPressScreen);
    }

    private void StopCameraMotion()
    {
        _panInertia.StopAll();
        StopMotionLoop();
    }

    private void EnsureMotionLoopRunning()
    {
        if (_motionTimer.IsEnabled) return;
        _lastRenderFrameSec = _motionClock.Elapsed.TotalSeconds;
        _motionTimer.Start();
    }

    private void StopMotionLoop()
    {
        if (_motionTimer.IsEnabled)
        {
            _motionTimer.Stop();
        }
    }

    private void OnMotionTimerTick(object? sender, EventArgs e)
    {
        double nowSec = _motionClock.Elapsed.TotalSeconds;
        double dt = nowSec - _lastRenderFrameSec;
        _lastRenderFrameSec = nowSec;
        if (dt <= 0) return;

        bool laserActive = _liveInkOverlay.TickLaserFade(nowSec);

        bool wasPanAnimating = _panInertia.IsAnimating;
        var (dx, dy) = _panInertia.Step(dt);
        if (Math.Abs(dx) > 1e-5 || Math.Abs(dy) > 1e-5)
        {
            _camera.PanByScreenDelta(dx, dy);
            bool hitLeft = _camera.PanX >= -1e-6 && dx > 0;
            bool hitTop = _camera.PanY >= -1e-6 && dy > 0;
            _panInertia.ClampAgainstBounds(hitLeft, hitTop);
            SyncCameraToDocument();
            if (_activeRichTextBox != null) UpdateActiveTextBoxLayout();
            if (HasSelection || HasPdfTextSelection) UpdateFloatingDeleteButton();
            InvalidateCanvas();
        }

        if (wasPanAnimating && !_panInertia.IsAnimating)
        {
            InvalidateCanvas();
            CameraChanged?.Invoke();
        }

        if (!_panInertia.IsAnimating && !laserActive)
        {
            StopMotionLoop();
        }
    }

    private void OnPdfPageRendered()
    {
        if (Interlocked.Exchange(ref _pdfRepaintPending, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _pdfRepaintPending, 0);
            InvalidateCanvas();
        });
    }

    private void ShowEraserCursor(double screenX, double screenY)
    {
        _liveInkOverlay.SetEraserCursor(screenX, screenY, EraserRadiusPx);
    }

    private void HideEraserCursor()
    {
        _liveInkOverlay.HideEraserCursor();
    }

    private void RedrawDirtyWorldRegion(WorldRect? dirtyWorld)
    {
        if (dirtyWorld is not { IsEmpty: false } dw)
        {
            return;
        }

        if (!_skCanvas.HasValidBackBuffer)
        {
            InvalidateCanvas();
            return;
        }

        var (sx0, sy0) = _camera.WorldToScreen(dw.Left, dw.Top);
        var (sx1, sy1) = _camera.WorldToScreen(dw.Right, dw.Bottom);
        const double padDip = 10.0;
        var dirtyDip = new Rect(
            Math.Min(sx0, sx1) - padDip,
            Math.Min(sy0, sy1) - padDip,
            Math.Abs(sx1 - sx0) + (padDip * 2.0),
            Math.Abs(sy1 - sy0) + (padDip * 2.0));

        double padWorld = padDip / Math.Max(0.15, _camera.Zoom);
        var expandedWorld = dw.Expand(padWorld);

        bool stamped = _skCanvas.TryStampDirtyDipRect(dirtyDip, (canvas, dpiScale) =>
        {
            _renderer.Render(
                canvas,
                _skCanvas.PixelWidth,
                _skCanvas.PixelHeight,
                dpiScale,
                _document,
                _camera,
                _pdfService,
                _liveInkOverlay.IsActive ? null : _activeStroke,
                _editingTextNote?.Id,
                _selectedStrokeIds,
                _selectedTextNoteIds,
                ComputeSelectionBoundsWorld(),
                _liveInkOverlay.IsMarqueeActive ? null : _marqueeWorld,
                _liveInkOverlay.IsLassoActive ? null : (_isLassoSelecting ? _lassoPointsWorld : null),
                eraserCursor: null,
                _pdfTextSelectionRectsWorld,
                _allPdfSearchHighlightRects,
                _activePdfSearchHighlightRects,
                deferNewPdfRasters: _panInertia.CurrentSpeed > 1200.0,
                clipWorldOverride: expandedWorld,
                isNavigating: IsNavigatingNow,
                insertSpaceOverlay: BuildInsertSpaceOverlay(),
                stampGhost: BuildStampGhost());
        });

        if (!stamped)
        {
            InvalidateCanvas();
        }
    }

    private void OnPaintFullScene(SKCanvas canvas, int pixelWidth, int pixelHeight, float dpiScale)
    {
        _renderer.Render(
            canvas,
            pixelWidth,
            pixelHeight,
            dpiScale,
            _document,
            _camera,
            _pdfService,
            _liveInkOverlay.IsActive ? null : _activeStroke,
            _editingTextNote?.Id,
            _selectedStrokeIds,
            _selectedTextNoteIds,
            ComputeSelectionBoundsWorld(),
            _liveInkOverlay.IsMarqueeActive ? null : _marqueeWorld,
            _liveInkOverlay.IsLassoActive ? null : (_isLassoSelecting ? _lassoPointsWorld : null),
            eraserCursor: null,
            _pdfTextSelectionRectsWorld,
            _allPdfSearchHighlightRects,
            _activePdfSearchHighlightRects,
            deferNewPdfRasters: _panInertia.CurrentSpeed > 1200.0,
            isNavigating: IsNavigatingNow,
            insertSpaceOverlay: BuildInsertSpaceOverlay(),
            stampGhost: BuildStampGhost());
    }

    // ==================== NATIVE WIN32 WM_POINTER ROUTING (PEN & TOUCH) ====================

    /// <summary>
    /// Handles Windows 10/11 WM_POINTER messages directly from WndProc so Pen (PT_PEN) and
    /// Touch (PT_TOUCH) are separated from Mouse with 100% accuracy before WPF can promote them.
    /// Returns true if the message was consumed by the canvas.
    /// </summary>
    public bool TryHandleNativePointerMessage(int msg, nint wParam, bool hasOpenPopup)
    {
        if (msg != NativePointerInput.WM_POINTERDOWN &&
            msg != NativePointerInput.WM_POINTERUPDATE &&
            msg != NativePointerInput.WM_POINTERUP &&
            msg != NativePointerInput.WM_POINTERCAPTURECHANGED &&
            msg != NativePointerInput.WM_POINTERLEAVE)
        {
            return false;
        }

        if (!IsVisible || ActualWidth <= 1 || ActualHeight <= 1)
        {
            return false;
        }

        uint pointerId = NativePointerInput.ExtractPointerId(wParam);
        if (!NativePointerInput.GetPointerType(pointerId, out uint ptrType))
        {
            return false;
        }

        if (ptrType == NativePointerInput.PT_PEN)
        {
            return HandleNativePenMessage(msg, pointerId, hasOpenPopup);
        }

        if (ptrType == NativePointerInput.PT_TOUCH)
        {
            return HandleNativeTouchMessage(msg, pointerId, hasOpenPopup);
        }

        // PT_MOUSE and others fall through to WPF Mouse handlers
        return false;
    }

    private bool IsInsideCanvas(Point localPos)
    {
        return localPos.X >= 0 && localPos.Y >= 0 && localPos.X <= ActualWidth && localPos.Y <= ActualHeight;
    }

    private bool HandleNativePenMessage(int msg, uint pointerId, bool hasOpenPopup)
    {
        if (!NativePointerInput.GetPointerPenInfo(pointerId, out var penInfo))
        {
            return false;
        }

        Point localPos;
        try
        {
            localPos = PointFromScreen(new Point(
                penInfo.pointerInfo.ptPixelLocation.X,
                penInfo.pointerInfo.ptPixelLocation.Y));
        }
        catch
        {
            return false;
        }

        bool ownsPointer = _activeNativePenPointerId == pointerId;
        bool hardwareErase = (penInfo.penFlags & (NativePointerInput.PEN_FLAG_ERASER | NativePointerInput.PEN_FLAG_INVERTED)) != 0;
        bool hardwareBarrelSelect = !hardwareErase && (penInfo.penFlags & NativePointerInput.PEN_FLAG_BARREL) != 0;
        bool inContact = (penInfo.pointerInfo.pointerFlags & NativePointerInput.POINTER_FLAG_INCONTACT) != 0;
        bool insideCanvas = IsInsideCanvas(localPos) && !IsOverOverlayControl(localPos, InputDeviceKind.Pen, hardwareBarrelSelect ? CanvasTool.Select : (hardwareErase ? CanvasTool.Eraser : null)) && !hasOpenPopup;

        if (msg == NativePointerInput.WM_POINTERLEAVE)
        {
            _wasHoverEraseBtnDown = false;
            if (!ownsPointer)
            {
                if (_mouseMode != PointerActiveMode.Erase)
                {
                    HideEraserCursor();
                }
                if (Cursor == Cursors.None)
                {
                    SetCanvasCursor(Cursors.Arrow);
                }
            }
            return false;
        }

        if (msg == NativePointerInput.WM_POINTERDOWN)
        {
            if (!insideCanvas || _wpfStylusActive)
            {
                return false;
            }

            // Hide distracting OS/text cursor while using the pen on the canvas
            SetCanvasCursor(Cursors.None);

            // Detect double-tap with pen for Select/Text
            var now = DateTime.UtcNow;
            bool isDoubleTap = (now - _lastPenTapUtc).TotalMilliseconds < 450 &&
                               Math.Abs(localPos.X - _lastPenTapPoint.X) < 22 &&
                               Math.Abs(localPos.Y - _lastPenTapPoint.Y) < 22;
            _lastPenTapUtc = now;
            _lastPenTapPoint = localPos;

            if (!IsFocused) Focus();
            _activeNativePenPointerId = pointerId;

            CanvasTool? hwOverride = hardwareErase ? CanvasTool.Eraser : (hardwareBarrelSelect ? CanvasTool.Select : null);
            ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Pen, hwOverride);

            if (IsPickingLinkPosition)
            {
                CommitActiveTextEdit();
                BeginInteractivePan(localPos, allowTapSelect: false);
                _stylusMode = PointerActiveMode.Pan;
                _lastStylusPanPoint = localPos;
                return true;
            }

            // Double-tapping a selected text box edits it immediately (even in Pen/Highlighter/Paint mode!)
            if (isDoubleTap && !hardwareErase && !hardwareBarrelSelect &&
                CurrentTool != CanvasTool.Eraser && CurrentTool != CanvasTool.LaserPointer && CurrentTool != CanvasTool.Snapshot &&
                TryDoubleTapSelectedTextNote(localPos, invokedByTouchOrPen: true))
            {
                _stylusMode = PointerActiveMode.None;
                _activeNativePenPointerId = null;
                InputDeviceChanged?.Invoke("Pen • Edit Text");
                return true;
            }

            if (hardwareErase || (!hardwareBarrelSelect && CurrentTool == CanvasTool.Eraser))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                _stylusMode = PointerActiveMode.Erase;
                _erasedInCurrentSwipe.Clear();
                _addedPiecesInCurrentSwipe.Clear();
                var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
                _lastEraserWorld = (wx, wy);
                ShowEraserCursor(localPos.X, localPos.Y);
                WorldRect? dirtyWorld = null;
                EraseAtSegment(wx, wy, wx, wy, ref dirtyWorld);
                RedrawDirtyWorldRegion(dirtyWorld);
                InputDeviceChanged?.Invoke(hardwareErase ? "Pen • Erase (Btn)" : "Pen • Erase");
                return true;
            }

            if (hardwareBarrelSelect || CurrentTool == CanvasTool.Select)
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                _stylusMode = PointerActiveMode.Select;
                bool needsRepaint = BeginSelectInteraction(localPos.X, localPos.Y, isDoubleClick: !hardwareBarrelSelect && isDoubleTap, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, invokedByTouchOrPen: true);
                InputDeviceChanged?.Invoke(hardwareBarrelSelect ? "Pen • Select (Btn)" : "Pen • Select");
                if (needsRepaint)
                {
                    InvalidateCanvas();
                }
                return true;
            }

            if (CurrentTool == CanvasTool.Pan)
            {
                if (TryBeginActiveSelectionTransform(localPos.X, localPos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool penPanScaling))
                {
                    StopCameraMotion();
                    CommitActiveTextEdit();
                    _stylusMode = PointerActiveMode.Select;
                    InputDeviceChanged?.Invoke(penPanScaling ? "Pen • Transform" : "Pen • Move");
                    InvalidateCanvas();
                    return true;
                }
                CommitActiveTextEdit();
                var (pwx, pwy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
                var panLink = FindLinkAt(pwx, pwy);
                if (panLink != null && !_selectedLinkIds.Contains(panLink.Id))
                {
                    BeginLinkPressTracking(panLink, localPos);
                }
                BeginInteractivePan(localPos, allowTapSelect: true);
                _stylusMode = PointerActiveMode.Pan;
                _lastStylusPanPoint = localPos;
                InputDeviceChanged?.Invoke("Pen • Pan");
                return true;
            }

            if (CurrentTool == CanvasTool.InsertSpace)
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                _stylusMode = PointerActiveMode.InsertSpace;
                BeginInsertSpaceDrag(localPos.X, localPos.Y);
                InputDeviceChanged?.Invoke("Pen • Insert Space");
                InvalidateCanvas();
                return true;
            }

            if (CurrentTool == CanvasTool.SelectText)
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                _stylusMode = PointerActiveMode.SelectText;
                BeginPdfTextSelection(localPos.X, localPos.Y, isDoubleTap);
                InputDeviceChanged?.Invoke("Pen • Select Text");
                InvalidateCanvas();
                return true;
            }

            if (CurrentTool == CanvasTool.Text)
            {
                if (!isDoubleTap && TryBeginActiveSelectionTransform(localPos.X, localPos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool penTextScaling))
                {
                    StopCameraMotion();
                    CommitActiveTextEdit();
                    _stylusMode = PointerActiveMode.Select;
                    InputDeviceChanged?.Invoke(penTextScaling ? "Pen • Transform" : "Pen • Move");
                    InvalidateCanvas();
                    return true;
                }
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
                var hitEq = FindEquationAt(wx, wy);
                if (hitEq != null)
                {
                    if (isDoubleTap)
                    {
                        EditEquationRequested?.Invoke(hitEq);
                    }
                    else
                    {
                        _selectedEquationIds.Add(hitEq.Id);
                        UpdateFloatingDeleteButton();
                        SelectionChanged?.Invoke();
                    }
                }
                else
                {
                    var hitNote = FindTextNoteAt(wx, wy);
                    if (hitNote != null) BeginEditTextNote(hitNote, invokedByTouchOrPen: true);
                    else CreateAndEditTextNoteAt(wx, wy, invokedByTouchOrPen: true);
                }
                _stylusMode = PointerActiveMode.None;
                _activeNativePenPointerId = null;
                InputDeviceChanged?.Invoke("Pen • Text");
                InvalidateCanvas();
                return true;
            }

            if (CurrentTool == CanvasTool.LaserPointer)
            {
                StopCameraMotion();
                _stylusMode = PointerActiveMode.Laser;
                _liveInkOverlay.BeginLaserStroke(localPos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
                EnsureMotionLoopRunning();
                InputDeviceChanged?.Invoke("Pen • Laser Pointer");
                return true;
            }

            if (CurrentTool == CanvasTool.Snapshot)
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                _stylusMode = PointerActiveMode.Snapshot;
                StartSnapshotDrag(localPos);
                InputDeviceChanged?.Invoke("Pen • Snapshot");
                return true;
            }

            if (CurrentTool == CanvasTool.Shape)
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                _stylusMode = PointerActiveMode.Shape;
                StartShapeDrag(localPos.X, localPos.Y, isDoubleTap);
                InputDeviceChanged?.Invoke("Pen • Shape");
                return true;
            }

            // If handwriting or textboxes are currently selected, touching inside the selection box
            // (or on a resize handle) with the pen moves/resizes the selection instead of drawing over it.
            if (TryBeginActiveSelectionTransform(localPos.X, localPos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool penIsScaling))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                _stylusMode = PointerActiveMode.Select;
                InputDeviceChanged?.Invoke(penIsScaling ? "Pen • Resize" : "Pen • Move");
                InvalidateCanvas();
                return true;
            }

            // Pen or Marker/Highlighter drawing (rendered on GPU LiveInkOverlay with ~0.1ms latency!)
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            _stylusMode = PointerActiveMode.Draw;
            var inkKind = CurrentTool == CanvasTool.Highlighter ? InkToolKind.Highlighter : InkToolKind.Pen;
            StartStroke(inkKind);
            AppendNativePenPoint(localPos, ExtractPenPressure(penInfo));
            InputDeviceChanged?.Invoke(inkKind == InkToolKind.Highlighter ? "Pen • Marker" : "Pen • Draw");
            return true;
        }

        if (msg == NativePointerInput.WM_POINTERUPDATE)
        {
            if (!ownsPointer)
            {
                // Hovering pen over canvas: show live eraser cursor & allow hover erase-button delete on selection
                if (insideCanvas && !inContact)
                {
                    if (_isBuildingPolygon)
                    {
                        _polygonHoverScreenPt = localPos;
                        RenderPolygonPreview();
                    }

                    _wasHoverEraseBtnDown = hardwareErase;

                    if (hardwareErase || CurrentTool == CanvasTool.Eraser)
                    {
                        SetCanvasCursor(Cursors.None);
                        ShowEraserCursor(localPos.X, localPos.Y);
                    }
                    else
                    {
                        if (_mouseMode != PointerActiveMode.Erase)
                        {
                            HideEraserCursor();
                        }

                        if (!hardwareErase && HasSelection &&
                            (hardwareBarrelSelect || CurrentTool is CanvasTool.Select or CanvasTool.Pen or CanvasTool.Highlighter))
                        {
                            var selCursor = GetSelectionHoverCursor(localPos.X, localPos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0);
                            SetCanvasCursor(selCursor ?? Cursors.None);
                        }
                        else
                        {
                            // Keep pen hover completely clean (no distracting OS/text cursor at the pen tip)
                            SetCanvasCursor(Cursors.None);
                        }
                    }
                }
                else if (!inContact && _mouseMode != PointerActiveMode.Erase)
                {
                    HideEraserCursor();
                }
                return false;
            }

            // Actively handling pen contact on canvas
            switch (_stylusMode)
            {
                case PointerActiveMode.Draw:
                    if (_activeStroke != null)
                    {
                        AppendNativePenHistory(pointerId, penInfo, localPos);
                    }
                    break;

                case PointerActiveMode.Erase:
                    EraseNativePenHistory(pointerId, penInfo, localPos);
                    break;

                case PointerActiveMode.Select:
                    if (SelectNativePenHistory(pointerId, penInfo, localPos))
                    {
                        InvalidateCanvas();
                    }
                    break;

                case PointerActiveMode.SelectText:
                    UpdatePdfTextSelection(localPos.X, localPos.Y);
                    InvalidateCanvas();
                    break;

                case PointerActiveMode.Pan:
                    ApplyInteractivePanDelta(localPos.X - _lastStylusPanPoint.X, localPos.Y - _lastStylusPanPoint.Y);
                    _lastStylusPanPoint = localPos;
                    break;

                case PointerActiveMode.Shape:
                    UpdateShapeDrag(localPos.X, localPos.Y);
                    break;

                case PointerActiveMode.Laser:
                    _liveInkOverlay.AddLaserPoint(localPos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
                    EnsureMotionLoopRunning();
                    break;

                case PointerActiveMode.Snapshot:
                    UpdateSnapshotDrag(localPos);
                    break;

                case PointerActiveMode.InsertSpace:
                    UpdateInsertSpaceDrag(localPos.X, localPos.Y);
                    break;
            }
            return true;
        }

        if (msg == NativePointerInput.WM_POINTERUP || msg == NativePointerInput.WM_POINTERCAPTURECHANGED)
        {
            if (!ownsPointer)
            {
                return false;
            }

            var finishedMode = _stylusMode;
            _stylusMode = PointerActiveMode.None;
            _activeNativePenPointerId = null;

            switch (finishedMode)
            {
                case PointerActiveMode.Erase:
                    FinishEraseSwipe();
                    HideEraserCursor();
                    break;
                case PointerActiveMode.Draw:
                    FinishActiveStroke();
                    break;
                case PointerActiveMode.Select:
                    FinishSelectInteraction();
                    InvalidateCanvas();
                    break;
                case PointerActiveMode.SelectText:
                    FinishPdfTextSelection();
                    InvalidateCanvas();
                    break;
                case PointerActiveMode.Pan:
                    EndInteractivePan();
                    break;
                case PointerActiveMode.Shape:
                    FinishShapeDrag();
                    break;
                case PointerActiveMode.Laser:
                    _liveInkOverlay.EndLaserStroke(_motionClock.Elapsed.TotalSeconds);
                    EnsureMotionLoopRunning();
                    break;
                case PointerActiveMode.Snapshot:
                    FinishSnapshotDrag();
                    break;
                case PointerActiveMode.InsertSpace:
                    FinishInsertSpaceDrag();
                    break;
            }

            return true;
        }

        return false;
    }

    private static float ExtractPenPressure(NativePointerInput.POINTER_PEN_INFO penInfo)
    {
        if ((penInfo.penMask & NativePointerInput.PEN_MASK_PRESSURE) == 0)
        {
            return 0.5f;
        }
        return Math.Clamp(penInfo.pressure / 1024.0f, 0.05f, 1.0f);
    }

    private void AppendNativePenPoint(Point localPos, float pressure)
    {
        if (_activeStroke == null) return;
        if (_activeHoldShape != null)
        {
            UpdateActiveHoldShape(localPos);
            return;
        }

        if (_activeStroke.Points.Count == 0 && _rulerOverlay.Visibility == Visibility.Visible)
        {
            _activeStrokeRulerEdge = _rulerOverlay.DetectMagneticEdge(localPos);
        }
        if (_activeStrokeRulerEdge != 0)
        {
            double halfW = Math.Max(1.0, (_activeStroke.BaseWidth * _camera.Zoom) * 0.5);
            localPos = _rulerOverlay.ProjectOntoEdge(localPos, _activeStrokeRulerEdge, halfW);
        }

        double minWorldDistSq = Math.Pow(0.75 / Math.Max(0.2, _camera.Zoom), 2);
        var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);

        if (_activeStroke.Points.Count > 0)
        {
            var last = _activeStroke.Points[^1];
            double dx = wx - last.X;
            double dy = wy - last.Y;
            if ((dx * dx) + (dy * dy) < minWorldDistSq)
            {
                NotifyHoldToShapeProgress(localPos);
                return;
            }
        }
        _activeStroke.Points.Add(new InkPoint(wx, wy, pressure));
        _liveInkOverlay.AppendScreenPoint(localPos, pressure);
        NotifyHoldToShapeProgress(localPos);
    }

    private void AppendNativePenHistory(uint pointerId, NativePointerInput.POINTER_PEN_INFO fallbackInfo, Point fallbackLocalPos)
    {
        if (_activeHoldShape != null)
        {
            UpdateActiveHoldShape(fallbackLocalPos);
            return;
        }

        uint requested = Math.Min((uint)_penHistoryBuffer.Length, Math.Max(1u, fallbackInfo.pointerInfo.historyCount));
        uint count = requested;
        if (requested > 1 && NativePointerInput.GetPointerPenInfoHistory(pointerId, ref count, _penHistoryBuffer) && count > 0)
        {
            // Win32 GetPointerPenInfoHistory writes the TOTAL available history count into `count`,
            // which can exceed the buffer capacity -> always clamp to requested/buffer length!
            int validCount = (int)Math.Min(count, Math.Min(requested, (uint)_penHistoryBuffer.Length));

            // Compute linear screen-pixel -> local-DIP conversion once (avoids per-packet WPF PointFromScreen overhead)
            var dpi = VisualTreeHelper.GetDpi(this);
            double invDpiX = 1.0 / Math.Max(0.5, dpi.DpiScaleX);
            double invDpiY = 1.0 / Math.Max(0.5, dpi.DpiScaleY);
            double refScreenX = fallbackInfo.pointerInfo.ptPixelLocation.X;
            double refScreenY = fallbackInfo.pointerInfo.ptPixelLocation.Y;

            // Windows returns pointer history newest-first -> iterate backwards for chronological order
            for (int i = validCount - 1; i >= 0; i--)
            {
                var item = _penHistoryBuffer[i];
                double lx = fallbackLocalPos.X + ((item.pointerInfo.ptPixelLocation.X - refScreenX) * invDpiX);
                double ly = fallbackLocalPos.Y + ((item.pointerInfo.ptPixelLocation.Y - refScreenY) * invDpiY);
                AppendNativePenPoint(new Point(lx, ly), ExtractPenPressure(item));
            }
            return;
        }

        AppendNativePenPoint(fallbackLocalPos, ExtractPenPressure(fallbackInfo));
    }

    private bool SelectNativePenHistory(uint pointerId, NativePointerInput.POINTER_PEN_INFO fallbackInfo, Point fallbackLocalPos)
    {
        if (!_isLassoSelecting)
        {
            return UpdateSelectInteraction(fallbackLocalPos.X, fallbackLocalPos.Y);
        }

        uint requested = Math.Min((uint)_penHistoryBuffer.Length, Math.Max(1u, fallbackInfo.pointerInfo.historyCount));
        uint count = requested;
        if (requested > 1 && NativePointerInput.GetPointerPenInfoHistory(pointerId, ref count, _penHistoryBuffer) && count > 0)
        {
            int validCount = (int)Math.Min(count, Math.Min(requested, (uint)_penHistoryBuffer.Length));
            var dpi = VisualTreeHelper.GetDpi(this);
            double invDpiX = 1.0 / Math.Max(0.5, dpi.DpiScaleX);
            double invDpiY = 1.0 / Math.Max(0.5, dpi.DpiScaleY);
            double refScreenX = fallbackInfo.pointerInfo.ptPixelLocation.X;
            double refScreenY = fallbackInfo.pointerInfo.ptPixelLocation.Y;

            for (int i = validCount - 1; i >= 0; i--)
            {
                var item = _penHistoryBuffer[i];
                double lx = fallbackLocalPos.X + ((item.pointerInfo.ptPixelLocation.X - refScreenX) * invDpiX);
                double ly = fallbackLocalPos.Y + ((item.pointerInfo.ptPixelLocation.Y - refScreenY) * invDpiY);
                AppendLassoSample(lx, ly, renderImmediately: false);
            }
            _liveInkOverlay.FlushLassoVisual();
            return false;
        }

        AppendLassoSample(fallbackLocalPos.X, fallbackLocalPos.Y, renderImmediately: true);
        return false;
    }

    private void EraseNativePenHistory(uint pointerId, NativePointerInput.POINTER_PEN_INFO fallbackInfo, Point fallbackLocalPos)
    {
        WorldRect? dirtyWorld = null;
        double minStepWorldSq = Math.Pow(1.5 / Math.Max(0.2, _camera.Zoom), 2);

        uint requested = Math.Min((uint)_penHistoryBuffer.Length, Math.Max(1u, fallbackInfo.pointerInfo.historyCount));
        uint count = requested;
        if (requested > 1 && NativePointerInput.GetPointerPenInfoHistory(pointerId, ref count, _penHistoryBuffer) && count > 0)
        {
            int validCount = (int)Math.Min(count, Math.Min(requested, (uint)_penHistoryBuffer.Length));

            var dpi = VisualTreeHelper.GetDpi(this);
            double invDpiX = 1.0 / Math.Max(0.5, dpi.DpiScaleX);
            double invDpiY = 1.0 / Math.Max(0.5, dpi.DpiScaleY);
            double refScreenX = fallbackInfo.pointerInfo.ptPixelLocation.X;
            double refScreenY = fallbackInfo.pointerInfo.ptPixelLocation.Y;

            double lastLx = fallbackLocalPos.X;
            double lastLy = fallbackLocalPos.Y;

            for (int i = validCount - 1; i >= 0; i--)
            {
                var item = _penHistoryBuffer[i];
                double lx = fallbackLocalPos.X + ((item.pointerInfo.ptPixelLocation.X - refScreenX) * invDpiX);
                double ly = fallbackLocalPos.Y + ((item.pointerInfo.ptPixelLocation.Y - refScreenY) * invDpiY);
                lastLx = lx;
                lastLy = ly;

                var (wx, wy) = _camera.ScreenToWorld(lx, ly);
                var prev = _lastEraserWorld ?? (wx, wy);
                double dx = wx - prev.WorldX;
                double dy = wy - prev.WorldY;
                if (i > 0 && ((dx * dx) + (dy * dy)) < minStepWorldSq)
                {
                    continue;
                }

                EraseAtSegment(prev.WorldX, prev.WorldY, wx, wy, ref dirtyWorld);
                _lastEraserWorld = (wx, wy);
            }

            ShowEraserCursor(lastLx, lastLy);
            RedrawDirtyWorldRegion(dirtyWorld);
            return;
        }

        var (fwx, fwy) = _camera.ScreenToWorld(fallbackLocalPos.X, fallbackLocalPos.Y);
        var fprev = _lastEraserWorld ?? (fwx, fwy);
        EraseAtSegment(fprev.WorldX, fprev.WorldY, fwx, fwy, ref dirtyWorld);
        _lastEraserWorld = (fwx, fwy);
        ShowEraserCursor(fallbackLocalPos.X, fallbackLocalPos.Y);
        RedrawDirtyWorldRegion(dirtyWorld);
    }

    private bool HandleNativeTouchMessage(int msg, uint pointerId, bool hasOpenPopup)
    {
        if (!NativePointerInput.GetPointerInfo(pointerId, out var touchInfo))
        {
            return false;
        }

        Point localPos;
        try
        {
            localPos = PointFromScreen(new Point(
                touchInfo.ptPixelLocation.X,
                touchInfo.ptPixelLocation.Y));
        }
        catch
        {
            return false;
        }

        if (msg == NativePointerInput.WM_POINTERDOWN)
        {
            // Let the infinite ruler capture 1-finger drag and 2-finger pinch/rotate directly!
            if (!hasOpenPopup && _rulerOverlay.HandleNativeTouchDown(pointerId, localPos))
            {
                return true;
            }

            if (!IsInsideCanvas(localPos) || IsOverOverlayControl(localPos, InputDeviceKind.Touch) || hasOpenPopup)
            {
                return false;
            }

            // Palm rejection while pen is actively down
            if (_activeNativePenPointerId != null || _wpfStylusActive)
            {
                return true;
            }

            // If WPF TouchDown already claimed this exact touch synchronously before WndProc hook, avoid double-handling
            if (_activeTouches.Count > 0)
            {
                return false;
            }

            Focus();
            _activeNativeTouches[pointerId] = localPos;

            if (_activeNativeTouches.Count >= 2)
            {
                // 2+ fingers ALWAYS pinch-zoom & pan; cancel any accidental 1-finger stroke
                StopCameraMotion();
                CancelActiveTouchToolGesture();
                CommitActiveTextEdit();
                _isMultiTouchNavigating = true;
                (_lastTouchMidpoint, _lastTouchDistance) = ComputeNativeTouchPinchState();
                ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Touch, CanvasTool.Pan);
                InputDeviceChanged?.Invoke("Touch • Zoom & Pan");
                InvalidateCanvas();
                return true;
            }

            // 1-finger touch: switch active device to Touch and execute Touch's selected tool (default = Pan)
            _isMultiTouchNavigating = false;
            ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Touch, null);
            _touchToolPointerId = pointerId;

            var now = DateTime.UtcNow;
            bool isDoubleTap = (now - _lastTouchTapUtc).TotalMilliseconds < 450 &&
                               Math.Abs(localPos.X - _lastTouchTapPoint.X) < 24 &&
                               Math.Abs(localPos.Y - _lastTouchTapPoint.Y) < 24;
            _lastTouchTapUtc = now;
            _lastTouchTapPoint = localPos;

            StartTouchToolGesture(localPos, isDoubleTap);
            return true;
        }

        if (msg == NativePointerInput.WM_POINTERUPDATE)
        {
            if (_rulerOverlay.IsTouchOwned(pointerId))
            {
                _rulerOverlay.HandleNativeTouchMove(pointerId, localPos);
                return true;
            }

            if (!_activeNativeTouches.TryGetValue(pointerId, out var prevPos))
            {
                return false;
            }

            _activeNativeTouches[pointerId] = localPos;

            if (_activeNativeTouches.Count >= 2 && _isMultiTouchNavigating)
            {
                var (midpoint, dist) = ComputeNativeTouchPinchState();
                _camera.PanByScreenDelta(midpoint.X - _lastTouchMidpoint.X, midpoint.Y - _lastTouchMidpoint.Y);
                if (_lastTouchDistance > 10.0 && dist > 10.0)
                {
                    _camera.ZoomAtScreenPoint(dist / _lastTouchDistance, midpoint.X, midpoint.Y);
                }
                _lastTouchMidpoint = midpoint;
                _lastTouchDistance = dist;
                SyncCameraToDocument();
                UpdateActiveTextBoxLayout();
                UpdateFloatingDeleteButton();
                CameraChanged?.Invoke();
                InvalidateCanvas();
                return true;
            }

            if (_activeNativeTouches.Count == 1 && _touchToolPointerId == pointerId)
            {
                UpdateTouchToolGesture(prevPos, localPos);
                return true;
            }

            return true;
        }

        if (msg == NativePointerInput.WM_POINTERUP || msg == NativePointerInput.WM_POINTERCAPTURECHANGED)
        {
            if (_rulerOverlay.IsTouchOwned(pointerId))
            {
                _rulerOverlay.HandleNativeTouchUp(pointerId);
                return true;
            }

            if (!_activeNativeTouches.Remove(pointerId))
            {
                return false;
            }

            if (_touchToolPointerId == pointerId)
            {
                FinishTouchToolGesture();
                _touchToolPointerId = null;
            }

            if (_activeNativeTouches.Count < 2)
            {
                _isMultiTouchNavigating = false;
            }
            return true;
        }

        return false;
    }

    private void StartTouchToolGesture(Point localPos, bool isDoubleTap)
    {
        if (IsPickingLinkPosition)
        {
            CommitActiveTextEdit();
            BeginInteractivePan(localPos, allowTapSelect: false);
            _touchMode = PointerActiveMode.Pan;
            _lastTouchMidpoint = localPos;
            return;
        }

        if (isDoubleTap && CurrentTool != CanvasTool.Eraser && CurrentTool != CanvasTool.LaserPointer && CurrentTool != CanvasTool.Snapshot &&
            TryDoubleTapSelectedTextNote(localPos, invokedByTouchOrPen: true))
        {
            _touchMode = PointerActiveMode.None;
            InputDeviceChanged?.Invoke("Touch • Edit Text");
            return;
        }

        if (CurrentTool == CanvasTool.Pan)
        {
            if (TryBeginActiveSelectionTransform(localPos.X, localPos.Y, handleHitRadiusPx: 16.0, boxExpandPx: 10.0, out bool touchPanScaling))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                _touchMode = PointerActiveMode.Select;
                InputDeviceChanged?.Invoke(touchPanScaling ? "Touch • Transform" : "Touch • Move");
                InvalidateCanvas();
                return;
            }
            CommitActiveTextEdit();
            var (pwx, pwy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
            var panLink = FindLinkAt(pwx, pwy);
            if (panLink != null && !_selectedLinkIds.Contains(panLink.Id))
            {
                BeginLinkPressTracking(panLink, localPos);
            }
            BeginInteractivePan(localPos, allowTapSelect: true);
            _touchMode = PointerActiveMode.Pan;
            _lastTouchMidpoint = localPos;
            InputDeviceChanged?.Invoke("Touch • Pan");
            return;
        }

        StopCameraMotion();

        if (CurrentTool == CanvasTool.Select)
        {
            CommitActiveTextEdit();
            ClearPdfTextSelection();
            _touchMode = PointerActiveMode.Select;
            bool touchNeedsRepaint = BeginSelectInteraction(localPos.X, localPos.Y, isDoubleTap, handleHitRadiusPx: 16.0, boxExpandPx: 10.0, invokedByTouchOrPen: true);
            InputDeviceChanged?.Invoke("Touch • Select");
            if (touchNeedsRepaint)
            {
                InvalidateCanvas();
            }
            return;
        }

        if (CurrentTool == CanvasTool.SelectText)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _touchMode = PointerActiveMode.SelectText;
            BeginPdfTextSelection(localPos.X, localPos.Y, isDoubleTap);
            InputDeviceChanged?.Invoke("Touch • Select Text");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Text)
        {
            if (!isDoubleTap && TryBeginActiveSelectionTransform(localPos.X, localPos.Y, handleHitRadiusPx: 16.0, boxExpandPx: 10.0, out bool touchTextScaling))
            {
                CommitActiveTextEdit();
                _touchMode = PointerActiveMode.Select;
                InputDeviceChanged?.Invoke(touchTextScaling ? "Touch • Transform" : "Touch • Move");
                InvalidateCanvas();
                return;
            }
            CommitActiveTextEdit();
            ClearSelection();
            var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
            var hitEq = FindEquationAt(wx, wy);
            if (hitEq != null)
            {
                if (isDoubleTap)
                {
                    EditEquationRequested?.Invoke(hitEq);
                }
                else
                {
                    _selectedEquationIds.Add(hitEq.Id);
                    UpdateFloatingDeleteButton();
                    SelectionChanged?.Invoke();
                }
            }
            else
            {
                var hitNote = FindTextNoteAt(wx, wy);
                if (hitNote != null) BeginEditTextNote(hitNote, invokedByTouchOrPen: true);
                else CreateAndEditTextNoteAt(wx, wy, invokedByTouchOrPen: true);
            }
            _touchMode = PointerActiveMode.None;
            InputDeviceChanged?.Invoke("Touch • Text");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Eraser)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _touchMode = PointerActiveMode.Erase;
            _erasedInCurrentSwipe.Clear();
            _addedPiecesInCurrentSwipe.Clear();
            var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
            _lastEraserWorld = (wx, wy);
            ShowEraserCursor(localPos.X, localPos.Y);
            WorldRect? dirtyWorld = null;
            EraseAtSegment(wx, wy, wx, wy, ref dirtyWorld);
            RedrawDirtyWorldRegion(dirtyWorld);
            InputDeviceChanged?.Invoke("Touch • Erase");
            return;
        }

        if (CurrentTool == CanvasTool.LaserPointer)
        {
            _touchMode = PointerActiveMode.Laser;
            _liveInkOverlay.BeginLaserStroke(localPos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
            EnsureMotionLoopRunning();
            InputDeviceChanged?.Invoke("Touch • Laser Pointer");
            return;
        }

        if (CurrentTool == CanvasTool.Snapshot)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _touchMode = PointerActiveMode.Snapshot;
            StartSnapshotDrag(localPos);
            InputDeviceChanged?.Invoke("Touch • Snapshot");
            return;
        }

        if (CurrentTool == CanvasTool.Shape)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _touchMode = PointerActiveMode.Shape;
            StartShapeDrag(localPos.X, localPos.Y, isDoubleTap);
            InputDeviceChanged?.Invoke("Touch • Shape");
            return;
        }

        // Pen or Marker drawing with Touch
        CommitActiveTextEdit();
        ClearSelection();
        _touchMode = PointerActiveMode.Draw;
        var inkKind = CurrentTool == CanvasTool.Highlighter ? InkToolKind.Highlighter : InkToolKind.Pen;
        StartStroke(inkKind);
        AppendNativePenPoint(localPos, 0.5f);
        InputDeviceChanged?.Invoke(inkKind == InkToolKind.Highlighter ? "Touch • Marker" : "Touch • Draw");
    }

    private void UpdateTouchToolGesture(Point prevPos, Point localPos)
    {
        switch (_touchMode)
        {
            case PointerActiveMode.Pan:
                ApplyInteractivePanDelta(localPos.X - prevPos.X, localPos.Y - prevPos.Y);
                break;

            case PointerActiveMode.Draw:
                if (_activeStroke != null)
                {
                    AppendNativePenPoint(localPos, 0.5f);
                }
                break;

            case PointerActiveMode.Erase:
                var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);
                var prev = _lastEraserWorld ?? (wx, wy);
                WorldRect? dirtyWorld = null;
                EraseAtSegment(prev.WorldX, prev.WorldY, wx, wy, ref dirtyWorld);
                _lastEraserWorld = (wx, wy);
                ShowEraserCursor(localPos.X, localPos.Y);
                RedrawDirtyWorldRegion(dirtyWorld);
                break;

            case PointerActiveMode.Select:
                if (UpdateSelectInteraction(localPos.X, localPos.Y))
                {
                    InvalidateCanvas();
                }
                break;

            case PointerActiveMode.SelectText:
                UpdatePdfTextSelection(localPos.X, localPos.Y);
                InvalidateCanvas();
                break;

            case PointerActiveMode.Shape:
                UpdateShapeDrag(localPos.X, localPos.Y);
                break;

            case PointerActiveMode.Laser:
                _liveInkOverlay.AddLaserPoint(localPos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
                EnsureMotionLoopRunning();
                break;

            case PointerActiveMode.Snapshot:
                UpdateSnapshotDrag(localPos);
                break;
        }
    }

    private void FinishTouchToolGesture()
    {
        var finished = _touchMode;
        _touchMode = PointerActiveMode.None;
        switch (finished)
        {
            case PointerActiveMode.Draw:
                FinishActiveStroke();
                break;
            case PointerActiveMode.Erase:
                FinishEraseSwipe();
                HideEraserCursor();
                break;
            case PointerActiveMode.Select:
                FinishSelectInteraction();
                InvalidateCanvas();
                break;
            case PointerActiveMode.SelectText:
                FinishPdfTextSelection();
                InvalidateCanvas();
                break;
            case PointerActiveMode.Pan:
                EndInteractivePan();
                break;
            case PointerActiveMode.Shape:
                FinishShapeDrag();
                break;
            case PointerActiveMode.Laser:
                _liveInkOverlay.EndLaserStroke(_motionClock.Elapsed.TotalSeconds);
                EnsureMotionLoopRunning();
                break;
            case PointerActiveMode.Snapshot:
                FinishSnapshotDrag();
                break;
        }
    }

    private void CancelActiveTouchToolGesture()
    {
        if (_touchMode == PointerActiveMode.Draw)
        {
            ResetHoldToShapeState();
            _activeStroke = null;
            _liveInkOverlay.Clear();
        }
        else if (_touchMode == PointerActiveMode.Shape)
        {
            CancelShapeDrag();
        }
        else if (_touchMode == PointerActiveMode.Erase)
        {
            HideEraserCursor();
            FinishEraseSwipe();
        }
        else if (_touchMode == PointerActiveMode.Select)
        {
            _isMarqueeSelecting = false;
            _isLassoSelecting = false;
            _marqueeWorld = null;
            _lassoPointsWorld.Clear();
            _liveInkOverlay.ClearLasso();
            _liveInkOverlay.ClearMarquee();
            FinishSelectInteraction();
        }
        _touchMode = PointerActiveMode.None;
        _touchToolPointerId = null;
        _wpfTouchToolId = null;
    }

    private (Point Midpoint, double Distance) ComputeNativeTouchPinchState()
    {
        var pts = _activeNativeTouches.Values.Take(2).ToArray();
        var a = pts[0];
        var b = pts[1];
        var mid = new Point((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return (mid, Math.Sqrt((dx * dx) + (dy * dy)));
    }

    // ==================== STYLUS / PEN FALLBACK (NON-WM_POINTER DRIVERS) ====================

    private static bool IsTouchStylus(StylusEventArgs e)
    {
        var tablet = e.StylusDevice?.TabletDevice;
        if (tablet == null) return false;
        if (tablet.Type == TabletDeviceType.Touch) return true;
        if (tablet.Name != null &&
            tablet.Name.Contains("touch", StringComparison.OrdinalIgnoreCase) &&
            !tablet.Name.Contains("pen", StringComparison.OrdinalIgnoreCase) &&
            !tablet.Name.Contains("stylus", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsEraserHardwareButtonDown(StylusEventArgs e, StylusPointCollection? pts = null)
    {
        if (e.Inverted) return true;

        if (pts != null && pts.Count > 0)
        {
            var last = pts[^1];
            if (last.HasProperty(StylusPointProperties.SecondaryTipButton) &&
                last.GetPropertyValue(StylusPointProperties.SecondaryTipButton) != 0)
            {
                return true;
            }
        }

        if (e.StylusDevice == null) return false;

        foreach (StylusButton btn in e.StylusDevice.StylusButtons)
        {
            if (btn.StylusButtonState == StylusButtonState.Down)
            {
                if (btn.Guid == StylusPointProperties.SecondaryTipButton.Id ||
                    btn.Name.Contains("Eraser", StringComparison.OrdinalIgnoreCase) ||
                    btn.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase) ||
                    btn.Name.Contains("Invert", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsBarrelSelectButtonDown(StylusEventArgs e, StylusPointCollection? pts = null)
    {
        if (pts != null && pts.Count > 0)
        {
            var last = pts[^1];
            if (last.HasProperty(StylusPointProperties.BarrelButton) &&
                last.GetPropertyValue(StylusPointProperties.BarrelButton) != 0)
            {
                return true;
            }
        }

        if (e.StylusDevice == null) return false;
        foreach (StylusButton btn in e.StylusDevice.StylusButtons)
        {
            if (btn.StylusButtonState == StylusButtonState.Down &&
                btn.Guid == StylusPointProperties.BarrelButton.Id)
            {
                return true;
            }
        }
        return false;
    }

    private bool IsOverOverlayControl(Point screenPos, InputDeviceKind device = InputDeviceKind.Mouse, CanvasTool? toolOverride = null)
    {
        if (_activeRichTextBox != null && _activeRichTextBox.Visibility == Visibility.Visible)
        {
            double w = _activeRichTextBox.ActualWidth * _camera.Zoom;
            double h = _activeRichTextBox.ActualHeight * _camera.Zoom;
            var r = new Rect(Canvas.GetLeft(_activeRichTextBox), Canvas.GetTop(_activeRichTextBox), w, h);
            if (r.Contains(screenPos)) return true;
        }
        if (_floatingSelectionBar.Visibility == Visibility.Visible)
        {
            var r = new Rect(Canvas.GetLeft(_floatingSelectionBar), Canvas.GetTop(_floatingSelectionBar), _floatingSelectionBar.ActualWidth, _floatingSelectionBar.ActualHeight);
            if (r.Contains(screenPos)) return true;
        }
        if (_floatingPdfCopyBar.Visibility == Visibility.Visible)
        {
            var r = new Rect(Canvas.GetLeft(_floatingPdfCopyBar), Canvas.GetTop(_floatingPdfCopyBar), _floatingPdfCopyBar.ActualWidth, _floatingPdfCopyBar.ActualHeight);
            if (r.Contains(screenPos)) return true;
        }
        if (IsPointOverChildElement(_vScrollBar, screenPos)) return true;
        if (IsPointOverChildElement(_hScrollBar, screenPos)) return true;
        if (IsPointOverChildElement(_layerPanel, screenPos)) return true;
        if (IsPointOverChildElement(_bottomNavHost, screenPos)) return true;
        if (_rulerOverlay.IsScreenPointInsideRuler(screenPos, marginPx: -4.0)) return true;
        if (ExternalOverlayHitTest?.Invoke(screenPos, device, toolOverride) == true) return true;
        return false;
    }

    /// <summary>
    /// Optional hit-test callback provided by MainWindow so sibling floating UI banners and
    /// page title (in Select/Pan/Text mode) receive touch/pen clicks instead of being swallowed by WM_POINTER.
    /// </summary>
    public Func<Point, InputDeviceKind, CanvasTool?, bool>? ExternalOverlayHitTest { get; set; }

    private bool IsPointOverChildElement(FrameworkElement element, Point screenPos)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            var topLeft = element.TranslatePoint(new Point(0, 0), this);
            return new Rect(topLeft.X, topLeft.Y, element.ActualWidth, element.ActualHeight).Contains(screenPos);
        }
        catch
        {
            return false;
        }
    }

    private void OnCanvasStylusButtonDown(object sender, StylusButtonEventArgs e)
    {
        if (IsTouchStylus(e)) return;

        // Do not auto-delete an unrelated selection when the pen erase button is pressed while hovering;
        // erasing should only affect strokes the eraser physically touches.
    }

    private void OnCanvasStylusInAirMove(object sender, StylusEventArgs e)
    {
        if (IsTouchStylus(e)) return;

        if (_isBuildingPolygon)
        {
            _polygonHoverScreenPt = e.GetPosition(this);
            RenderPolygonPreview();
        }

        bool showEraser = IsEraserHardwareButtonDown(e) || CurrentTool == CanvasTool.Eraser;
        if (showEraser)
        {
            SetCanvasCursor(Cursors.None);
            var pos = e.GetPosition(this);
            ShowEraserCursor(pos.X, pos.Y);
        }
        else
        {
            if (_stylusMode != PointerActiveMode.Erase && _mouseMode != PointerActiveMode.Erase)
            {
                HideEraserCursor();
            }

            if (HasSelection && CurrentTool is CanvasTool.Select or CanvasTool.Pen or CanvasTool.Highlighter)
            {
                var pos = e.GetPosition(this);
                var selCursor = GetSelectionHoverCursor(pos.X, pos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0);
                SetCanvasCursor(selCursor ?? Cursors.None);
            }
            else
            {
                SetCanvasCursor(Cursors.None);
            }
        }
    }

    private void OnCanvasStylusDown(object sender, StylusDownEventArgs e)
    {
        if (IsTouchStylus(e) || _activeNativePenPointerId != null || _activeNativeTouches.Count > 0 || _activeTouches.Count > 0) return;

        var pos = e.GetPosition(this);
        // Allow tapping overlay controls (floating toolbar, active TextBox) cleanly with the Pen
        if (IsOverOverlayControl(pos))
        {
            return;
        }

        Focus();
        e.Handled = true;
        SetCanvasCursor(Cursors.None);

        var pts = e.GetStylusPoints(this);
        if (pts.Count == 0) return;

        _wpfStylusActive = true;

        // 1. Hardware pen button overrides take immediate priority
        bool hardwareErase = IsEraserHardwareButtonDown(e, pts);
        bool hardwareSelect = !hardwareErase && IsBarrelSelectButtonDown(e, pts);
        CanvasTool? hwOverride = hardwareErase ? CanvasTool.Eraser : (hardwareSelect ? CanvasTool.Select : null);
        ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Pen, hwOverride);

        if (e.TapCount >= 2 && !hardwareErase && !hardwareSelect && !IsPickingLinkPosition &&
            CurrentTool != CanvasTool.Eraser && CurrentTool != CanvasTool.LaserPointer && CurrentTool != CanvasTool.Snapshot &&
            TryDoubleTapSelectedTextNote(pos, invokedByTouchOrPen: true))
        {
            _stylusMode = PointerActiveMode.None;
            _wpfStylusActive = false;
            InputDeviceChanged?.Invoke("Pen • Edit Text");
            return;
        }

        if (hardwareErase || (!hardwareSelect && CurrentTool == CanvasTool.Eraser))
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Erase;
            _erasedInCurrentSwipe.Clear();
            _addedPiecesInCurrentSwipe.Clear();
            var p = pts[^1];
            var (wx, wy) = _camera.ScreenToWorld(p.X, p.Y);
            _lastEraserWorld = (wx, wy);
            ShowEraserCursor(p.X, p.Y);
            WorldRect? dirtyWorld = null;
            EraseAtSegment(wx, wy, wx, wy, ref dirtyWorld);
            RedrawDirtyWorldRegion(dirtyWorld);
            return;
        }

        if (hardwareSelect || CurrentTool == CanvasTool.Select)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Select;
            if (BeginSelectInteraction(pos.X, pos.Y, isDoubleClick: !hardwareSelect && e.TapCount >= 2, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, invokedByTouchOrPen: true))
            {
                InvalidateCanvas();
            }
            return;
        }

        if (CurrentTool == CanvasTool.InsertSpace)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.InsertSpace;
            BeginInsertSpaceDrag(pos.X, pos.Y);
            CaptureMouse();
            SetCanvasCursor(Cursors.SizeNS);
            InputDeviceChanged?.Invoke("Mouse • Insert Space");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Pan)
        {
            if (TryBeginActiveSelectionTransform(pos.X, pos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool stylusPanScaling))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                CaptureStylus();
                _stylusMode = PointerActiveMode.Select;
                InputDeviceChanged?.Invoke(stylusPanScaling ? "Pen • Transform" : "Pen • Move");
                InvalidateCanvas();
                return;
            }
            CommitActiveTextEdit();
            var (pwx, pwy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var panLink = FindLinkAt(pwx, pwy);
            if (panLink != null && !_selectedLinkIds.Contains(panLink.Id))
            {
                BeginLinkPressTracking(panLink, pos);
            }
            BeginInteractivePan(pos, allowTapSelect: true);
            CaptureStylus();
            _stylusMode = PointerActiveMode.Pan;
            _lastStylusPanPoint = pos;
            return;
        }

        if (CurrentTool == CanvasTool.InsertSpace)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            CaptureStylus();
            _stylusMode = PointerActiveMode.InsertSpace;
            BeginInsertSpaceDrag(pos.X, pos.Y);
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.SelectText)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            CaptureStylus();
            _stylusMode = PointerActiveMode.SelectText;
            BeginPdfTextSelection(pos.X, pos.Y, isDoubleClick: e.TapCount >= 2);
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Text)
        {
            if (e.TapCount < 2 && TryBeginActiveSelectionTransform(pos.X, pos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool stylusTextScaling))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                CaptureStylus();
                _stylusMode = PointerActiveMode.Select;
                InputDeviceChanged?.Invoke(stylusTextScaling ? "Pen • Transform" : "Pen • Move");
                InvalidateCanvas();
                return;
            }
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var hitEq = FindEquationAt(wx, wy);
            if (hitEq != null)
            {
                if (e.TapCount >= 2)
                {
                    EditEquationRequested?.Invoke(hitEq);
                }
                else
                {
                    _selectedEquationIds.Add(hitEq.Id);
                    UpdateFloatingDeleteButton();
                    SelectionChanged?.Invoke();
                }
            }
            else
            {
                var hitNote = FindTextNoteAt(wx, wy);
                if (hitNote != null)
                {
                    BeginEditTextNote(hitNote, invokedByTouchOrPen: true);
                }
                else
                {
                    CreateAndEditTextNoteAt(wx, wy, invokedByTouchOrPen: true);
                }
            }
            _wpfStylusActive = false;
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.LaserPointer)
        {
            StopCameraMotion();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Laser;
            _liveInkOverlay.BeginLaserStroke(pos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
            EnsureMotionLoopRunning();
            return;
        }

        if (CurrentTool == CanvasTool.Snapshot)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Snapshot;
            StartSnapshotDrag(pos);
            return;
        }

        if (CurrentTool == CanvasTool.Shape)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Shape;
            StartShapeDrag(pos.X, pos.Y, e.TapCount >= 2);
            return;
        }

        // If handwriting or textboxes are currently selected, touching inside the selection box
        // (or on a resize handle) with the pen moves/resizes the selection instead of drawing over it.
        if (TryBeginActiveSelectionTransform(pos.X, pos.Y, handleHitRadiusPx: 14.0, boxExpandPx: 8.0, out bool stylusIsScaling))
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            CaptureStylus();
            _stylusMode = PointerActiveMode.Select;
            InputDeviceChanged?.Invoke(stylusIsScaling ? "Pen • Resize" : "Pen • Move");
            InvalidateCanvas();
            return;
        }

        // Default: Pen or Highlighter drawing
        StopCameraMotion();
        CommitActiveTextEdit();
        ClearSelection();
        CaptureStylus();
        _stylusMode = PointerActiveMode.Draw;
        var inkKind = CurrentTool == CanvasTool.Highlighter ? InkToolKind.Highlighter : InkToolKind.Pen;
        StartStroke(inkKind);
        AppendStylusPoints(pts);
    }

    private void OnCanvasStylusMove(object sender, StylusEventArgs e)
    {
        if (IsTouchStylus(e) || _activeNativePenPointerId != null || !_wpfStylusActive) return;
        if (_stylusMode == PointerActiveMode.None) return;

        e.Handled = true;
        var pts = e.GetStylusPoints(this);
        if (pts.Count == 0) return;

        switch (_stylusMode)
        {
            case PointerActiveMode.Erase:
                WorldRect? eraseDirty = null;
                double minStepSq = Math.Pow(1.5 / Math.Max(0.2, _camera.Zoom), 2);
                for (int i = 0; i < pts.Count; i++)
                {
                    var p = pts[i];
                    var (wx, wy) = _camera.ScreenToWorld(p.X, p.Y);
                    var prev = _lastEraserWorld ?? (wx, wy);
                    double dx = wx - prev.WorldX;
                    double dy = wy - prev.WorldY;
                    if (i < pts.Count - 1 && ((dx * dx) + (dy * dy)) < minStepSq)
                    {
                        continue;
                    }
                    EraseAtSegment(prev.WorldX, prev.WorldY, wx, wy, ref eraseDirty);
                    _lastEraserWorld = (wx, wy);
                    ShowEraserCursor(p.X, p.Y);
                }
                RedrawDirtyWorldRegion(eraseDirty);
                break;

            case PointerActiveMode.Draw:
                if (_activeStroke != null)
                {
                    AppendStylusPoints(pts);
                }
                break;

            case PointerActiveMode.Select:
                if (_isLassoSelecting)
                {
                    for (int i = 0; i < pts.Count; i++)
                    {
                        AppendLassoSample(pts[i].X, pts[i].Y, renderImmediately: false);
                    }
                    _liveInkOverlay.FlushLassoVisual();
                }
                else
                {
                    var selPos = e.GetPosition(this);
                    if (UpdateSelectInteraction(selPos.X, selPos.Y))
                    {
                        InvalidateCanvas();
                    }
                }
                break;

            case PointerActiveMode.SelectText:
                var txtPos = e.GetPosition(this);
                UpdatePdfTextSelection(txtPos.X, txtPos.Y);
                InvalidateCanvas();
                break;

            case PointerActiveMode.Pan:
                var panPos = e.GetPosition(this);
                ApplyInteractivePanDelta(panPos.X - _lastStylusPanPoint.X, panPos.Y - _lastStylusPanPoint.Y);
                _lastStylusPanPoint = panPos;
                break;

            case PointerActiveMode.Shape:
                var shapePos = e.GetPosition(this);
                UpdateShapeDrag(shapePos.X, shapePos.Y);
                break;

            case PointerActiveMode.Laser:
                var laserPos = e.GetPosition(this);
                _liveInkOverlay.AddLaserPoint(laserPos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
                EnsureMotionLoopRunning();
                break;

            case PointerActiveMode.Snapshot:
                var snapPos = e.GetPosition(this);
                UpdateSnapshotDrag(snapPos);
                break;

            case PointerActiveMode.InsertSpace:
                var insPos = e.GetPosition(this);
                UpdateInsertSpaceDrag(insPos.X, insPos.Y);
                break;
        }
    }

    private void OnCanvasStylusUp(object sender, StylusEventArgs e)
    {
        if (IsTouchStylus(e) || _activeNativePenPointerId != null) return;
        _wpfStylusActive = false;
        if (_stylusMode == PointerActiveMode.None) return;

        e.Handled = true;
        ReleaseStylusCapture();

        var finishedMode = _stylusMode;
        _stylusMode = PointerActiveMode.None;

        switch (finishedMode)
        {
            case PointerActiveMode.Erase:
                FinishEraseSwipe();
                HideEraserCursor();
                break;

            case PointerActiveMode.Draw:
                FinishActiveStroke();
                break;

            case PointerActiveMode.Select:
                FinishSelectInteraction();
                InvalidateCanvas();
                break;
            case PointerActiveMode.SelectText:
                FinishPdfTextSelection();
                InvalidateCanvas();
                break;
            case PointerActiveMode.Pan:
                EndInteractivePan();
                break;
            case PointerActiveMode.Shape:
                FinishShapeDrag();
                break;
            case PointerActiveMode.Laser:
                _liveInkOverlay.EndLaserStroke(_motionClock.Elapsed.TotalSeconds);
                EnsureMotionLoopRunning();
                break;
            case PointerActiveMode.Snapshot:
                FinishSnapshotDrag();
                break;
            case PointerActiveMode.InsertSpace:
                FinishInsertSpaceDrag();
                break;
        }
    }

    private void OnCanvasStylusLeave(object sender, StylusEventArgs e)
    {
        if (IsTouchStylus(e)) return;
        if (_stylusMode == PointerActiveMode.None)
        {
            if (_mouseMode != PointerActiveMode.Erase)
            {
                HideEraserCursor();
            }
            if (Cursor == Cursors.None)
            {
                SetCanvasCursor(Cursors.Arrow);
            }
        }
    }

    private void AppendStylusPoints(StylusPointCollection pts)
    {
        if (_activeStroke == null || pts.Count == 0) return;
        if (_activeHoldShape != null)
        {
            var lastSp = pts[^1];
            UpdateActiveHoldShape(new Point(lastSp.X, lastSp.Y));
            return;
        }

        double minWorldDistSq = Math.Pow(0.75 / Math.Max(0.2, _camera.Zoom), 2);

        foreach (var sp in pts)
        {
            var ptScreen = new Point(sp.X, sp.Y);
            if (_activeStroke.Points.Count == 0 && _rulerOverlay.Visibility == Visibility.Visible)
            {
                _activeStrokeRulerEdge = _rulerOverlay.DetectMagneticEdge(ptScreen);
            }
            if (_activeStrokeRulerEdge != 0)
            {
                double halfW = Math.Max(1.0, (_activeStroke.BaseWidth * _camera.Zoom) * 0.5);
                ptScreen = _rulerOverlay.ProjectOntoEdge(ptScreen, _activeStrokeRulerEdge, halfW);
            }

            var (wx, wy) = _camera.ScreenToWorld(ptScreen.X, ptScreen.Y);
            float pressure = Math.Clamp(sp.PressureFactor, 0.05f, 1.0f);

            if (_activeStroke.Points.Count > 0)
            {
                var last = _activeStroke.Points[^1];
                double dx = wx - last.X;
                double dy = wy - last.Y;
                if ((dx * dx) + (dy * dy) < minWorldDistSq)
                {
                    continue;
                }
            }

            _activeStroke.Points.Add(new InkPoint(wx, wy, pressure));
            _liveInkOverlay.AppendScreenPoint(ptScreen, pressure);
        }

        var latest = pts[^1];
        NotifyHoldToShapeProgress(new Point(latest.X, latest.Y));
    }

    // ==================== TOUCH FALLBACK (NON-WM_POINTER DRIVERS) ====================

    private void OnCanvasTouchDown(object? sender, TouchEventArgs e)
    {
        if (_activeNativeTouches.Count > 0 || _activeNativePenPointerId != null || _wpfStylusActive) return;
        var pos = e.GetTouchPoint(this).Position;
        if (IsOverOverlayControl(pos))
        {
            return;
        }

        Focus();
        e.Handled = true;

        _activeTouches[e.TouchDevice.Id] = pos;
        CaptureTouch(e.TouchDevice);

        if (_activeTouches.Count >= 2)
        {
            StopCameraMotion();
            CancelActiveTouchToolGesture();
            CommitActiveTextEdit();
            _isMultiTouchNavigating = true;
            (_lastTouchMidpoint, _lastTouchDistance) = ComputeTouchPinchState();
            ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Touch, CanvasTool.Pan);
            InputDeviceChanged?.Invoke("Touch • Zoom & Pan");
            return;
        }

        _isMultiTouchNavigating = false;
        ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Touch, null);
        _wpfTouchToolId = e.TouchDevice.Id;
        var touchNow = DateTime.UtcNow;
        bool isTouchDoubleTap = (touchNow - _lastTouchTapUtc).TotalMilliseconds < 450 &&
                                Math.Abs(pos.X - _lastTouchTapPoint.X) < 24 &&
                                Math.Abs(pos.Y - _lastTouchTapPoint.Y) < 24;
        _lastTouchTapUtc = touchNow;
        _lastTouchTapPoint = pos;
        StartTouchToolGesture(pos, isDoubleTap: isTouchDoubleTap);
    }

    private void OnCanvasTouchMove(object? sender, TouchEventArgs e)
    {
        if (!_activeTouches.ContainsKey(e.TouchDevice.Id))
        {
            return;
        }

        e.Handled = true;
        var pos = e.GetTouchPoint(this).Position;
        var prevSinglePos = _activeTouches[e.TouchDevice.Id];
        _activeTouches[e.TouchDevice.Id] = pos;

        if (_activeTouches.Count >= 2 && _isMultiTouchNavigating)
        {
            var (midpoint, dist) = ComputeTouchPinchState();
            _camera.PanByScreenDelta(midpoint.X - _lastTouchMidpoint.X, midpoint.Y - _lastTouchMidpoint.Y);
            if (_lastTouchDistance > 10.0 && dist > 10.0)
            {
                double zoomFactor = dist / _lastTouchDistance;
                _camera.ZoomAtScreenPoint(zoomFactor, midpoint.X, midpoint.Y);
            }

            _lastTouchMidpoint = midpoint;
            _lastTouchDistance = dist;
            SyncCameraToDocument();
            UpdateActiveTextBoxLayout();
            UpdateFloatingDeleteButton();
            CameraChanged?.Invoke();
            InvalidateCanvas();
            return;
        }

        if (_activeTouches.Count == 1 && _wpfTouchToolId == e.TouchDevice.Id)
        {
            UpdateTouchToolGesture(prevSinglePos, pos);
        }
    }

    private void OnCanvasTouchUp(object? sender, TouchEventArgs e)
    {
        if (!_activeTouches.Remove(e.TouchDevice.Id))
        {
            return;
        }

        e.Handled = true;
        ReleaseTouchCapture(e.TouchDevice);

        if (_wpfTouchToolId == e.TouchDevice.Id)
        {
            FinishTouchToolGesture();
            _wpfTouchToolId = null;
        }

        if (_activeTouches.Count < 2)
        {
            _isMultiTouchNavigating = false;
        }
    }

    private (Point Midpoint, double Distance) ComputeTouchPinchState()
    {
        var pts = _activeTouches.Values.Take(2).ToArray();
        var a = pts[0];
        var b = pts[1];
        var mid = new Point((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return (mid, Math.Sqrt((dx * dx) + (dy * dy)));
    }

    // ==================== MOUSE INPUT (MIDDLE DRAG = PAN; LEFT = MOUSE'S SELECTED TOOL, DEFAULT SELECT) ====================

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Strictly ignore mouse events promoted/synthesized from stylus or touch
        if (e.StylusDevice != null ||
            _activeNativePenPointerId != null ||
            _activeNativeTouches.Count > 0 ||
            NativePointerInput.IsCurrentMouseEventSynthesizedFromPenOrTouch())
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (IsOverOverlayControl(pos))
        {
            return;
        }

        Focus();

        // Middle wheel click & drag (or Space + Left drag) -> ALWAYS Pan, and show Pan in top bar for Mouse
        if (e.ChangedButton == MouseButton.Middle ||
            (e.ChangedButton == MouseButton.Left && _isSpaceHeld))
        {
            CommitActiveTextEdit();
            ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Mouse, CanvasTool.Pan);
            BeginInteractivePan(pos, allowTapSelect: false);
            _mouseMode = PointerActiveMode.Pan;
            _lastMousePanPoint = pos;
            SetCanvasCursor(Cursors.Hand);
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Pan");
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            if (TryShowSelectionOrShapeContextMenu(pos))
            {
                e.Handled = true;
                return;
            }
            if (HasPdfTextSelection)
            {
                var ctx = new ContextMenu();
                var miCopy = new MenuItem { Header = "Copy Text  (Ctrl+C)" };
                miCopy.Click += (_, _) => CopySelectedPdfText();
                var miClear = new MenuItem { Header = "Clear Selection" };
                miClear.Click += (_, _) => ClearPdfTextSelection();
                ctx.Items.Add(miCopy);
                ctx.Items.Add(miClear);
                AppLocalization.TranslateVisualTree(ctx);
                ctx.IsOpen = true;
                e.Handled = true;
                return;
            }
            return;
        }

        if (e.ChangedButton == MouseButton.Right && _placingStamp != null)
        {
            CancelStampPlacement();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (_placingStamp != null)
        {
            var (swx, swy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var stampToPlace = _placingStamp;
            CancelStampPlacement();
            InsertSavedStampAt(stampToPlace, swx, swy);
            e.Handled = true;
            return;
        }

        // Switch active device to Mouse and apply Mouse's remembered tool (default = Select)
        ActiveInputDeviceActivated?.Invoke(InputDeviceKind.Mouse, null);
        e.Handled = true;

        if (IsPickingLinkPosition)
        {
            CommitActiveTextEdit();
            BeginInteractivePan(pos, allowTapSelect: false);
            _mouseMode = PointerActiveMode.Pan;
            _lastMousePanPoint = pos;
            SetCanvasCursor(Cursors.Cross);
            CaptureMouse();
            return;
        }

        if (e.ClickCount >= 2 && CurrentTool != CanvasTool.Eraser && CurrentTool != CanvasTool.LaserPointer && CurrentTool != CanvasTool.Snapshot &&
            TryDoubleTapSelectedTextNote(pos, invokedByTouchOrPen: false))
        {
            _mouseMode = PointerActiveMode.None;
            InputDeviceChanged?.Invoke("Mouse • Edit Text");
            return;
        }

        if (CurrentTool == CanvasTool.InsertSpace)
        {
            StopCameraMotion();
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.InsertSpace;
            BeginInsertSpaceDrag(pos.X, pos.Y);
            CaptureMouse();
            SetCanvasCursor(Cursors.SizeNS);
            InputDeviceChanged?.Invoke("Mouse • Insert Space");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Pan)
        {
            if (TryBeginActiveSelectionTransform(pos.X, pos.Y, handleHitRadiusPx: 10.0, boxExpandPx: 6.0, out bool mousePanScaling))
            {
                StopCameraMotion();
                CommitActiveTextEdit();
                _mouseMode = PointerActiveMode.Select;
                CaptureMouse();
                InputDeviceChanged?.Invoke(mousePanScaling ? "Mouse • Transform" : "Mouse • Move");
                InvalidateCanvas();
                return;
            }
            CommitActiveTextEdit();
            var (pwx, pwy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var panLink = FindLinkAt(pwx, pwy);
            if (panLink != null && !_selectedLinkIds.Contains(panLink.Id))
            {
                BeginLinkPressTracking(panLink, pos);
            }
            BeginInteractivePan(pos, allowTapSelect: true);
            _mouseMode = PointerActiveMode.Pan;
            _lastMousePanPoint = pos;
            SetCanvasCursor(Cursors.Hand);
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Pan");
            return;
        }

        StopCameraMotion();

        if (CurrentTool == CanvasTool.Select)
        {
            CommitActiveTextEdit();
            ClearPdfTextSelection();
            _mouseMode = PointerActiveMode.Select;
            bool mouseNeedsRepaint = BeginSelectInteraction(pos.X, pos.Y, isDoubleClick: e.ClickCount >= 2);
            if (_editingTextNote == null)
            {
                CaptureMouse();
            }
            InputDeviceChanged?.Invoke("Mouse • Select");
            if (mouseNeedsRepaint)
            {
                InvalidateCanvas();
            }
            return;
        }

        if (CurrentTool == CanvasTool.SelectText)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.SelectText;
            BeginPdfTextSelection(pos.X, pos.Y, isDoubleClick: e.ClickCount >= 2);
            CaptureMouse();
            SetCanvasCursor(Cursors.IBeam);
            InputDeviceChanged?.Invoke("Mouse • Select Text");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Text)
        {
            if (e.ClickCount < 2 && TryBeginActiveSelectionTransform(pos.X, pos.Y, handleHitRadiusPx: 10.0, boxExpandPx: 6.0, out bool mouseTextScaling))
            {
                CommitActiveTextEdit();
                _mouseMode = PointerActiveMode.Select;
                CaptureMouse();
                InputDeviceChanged?.Invoke(mouseTextScaling ? "Mouse • Transform" : "Mouse • Move");
                InvalidateCanvas();
                return;
            }
            CommitActiveTextEdit();
            ClearSelection();
            var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var hitEq = FindEquationAt(wx, wy);
            if (hitEq != null)
            {
                if (e.ClickCount >= 2)
                {
                    EditEquationRequested?.Invoke(hitEq);
                }
                else
                {
                    _selectedEquationIds.Add(hitEq.Id);
                    UpdateFloatingDeleteButton();
                    SelectionChanged?.Invoke();
                }
            }
            else
            {
                var hitNote = FindTextNoteAt(wx, wy);
                if (hitNote != null) BeginEditTextNote(hitNote, invokedByTouchOrPen: false);
                else CreateAndEditTextNoteAt(wx, wy, invokedByTouchOrPen: false);
            }
            _mouseMode = PointerActiveMode.None;
            InputDeviceChanged?.Invoke("Mouse • Text");
            InvalidateCanvas();
            return;
        }

        if (CurrentTool == CanvasTool.Eraser)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.Erase;
            _erasedInCurrentSwipe.Clear();
            _addedPiecesInCurrentSwipe.Clear();
            var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
            _lastEraserWorld = (wx, wy);
            ShowEraserCursor(pos.X, pos.Y);
            WorldRect? dirtyWorld = null;
            EraseAtSegment(wx, wy, wx, wy, ref dirtyWorld);
            RedrawDirtyWorldRegion(dirtyWorld);
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Erase");
            return;
        }

        if (CurrentTool == CanvasTool.LaserPointer)
        {
            StopCameraMotion();
            _mouseMode = PointerActiveMode.Laser;
            _liveInkOverlay.BeginLaserStroke(pos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
            EnsureMotionLoopRunning();
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Laser Pointer");
            return;
        }

        if (CurrentTool == CanvasTool.Snapshot)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.Snapshot;
            StartSnapshotDrag(pos);
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Snapshot");
            return;
        }

        if (CurrentTool == CanvasTool.Shape)
        {
            CommitActiveTextEdit();
            ClearSelection();
            _mouseMode = PointerActiveMode.Shape;
            StartShapeDrag(pos.X, pos.Y, e.ClickCount >= 2);
            CaptureMouse();
            InputDeviceChanged?.Invoke("Mouse • Shape");
            return;
        }

        // Pen or Marker/Highlighter drawing with Mouse Left button
        CommitActiveTextEdit();
        ClearSelection();
        _mouseMode = PointerActiveMode.Draw;
        var inkKind = CurrentTool == CanvasTool.Highlighter ? InkToolKind.Highlighter : InkToolKind.Pen;
        StartStroke(inkKind);
        AppendNativePenPoint(pos, 0.5f);
        CaptureMouse();
        InputDeviceChanged?.Invoke(inkKind == InkToolKind.Highlighter ? "Mouse • Marker" : "Mouse • Draw");
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null ||
            _activeNativePenPointerId != null ||
            _activeNativeTouches.Count > 0 ||
            NativePointerInput.IsCurrentMouseEventSynthesizedFromPenOrTouch())
        {
            return;
        }

        var pos = e.GetPosition(this);

        if (_mouseMode == PointerActiveMode.Pan)
        {
            ApplyInteractivePanDelta(pos.X - _lastMousePanPoint.X, pos.Y - _lastMousePanPoint.Y);
            _lastMousePanPoint = pos;
            return;
        }

        if (_mouseMode == PointerActiveMode.Draw && e.LeftButton == MouseButtonState.Pressed)
        {
            if (_activeStroke != null)
            {
                AppendNativePenPoint(pos, 0.5f);
            }
            return;
        }

        if (_mouseMode == PointerActiveMode.Erase && e.LeftButton == MouseButtonState.Pressed)
        {
            var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var prev = _lastEraserWorld ?? (wx, wy);
            WorldRect? dirtyWorld = null;
            EraseAtSegment(prev.WorldX, prev.WorldY, wx, wy, ref dirtyWorld);
            _lastEraserWorld = (wx, wy);
            ShowEraserCursor(pos.X, pos.Y);
            RedrawDirtyWorldRegion(dirtyWorld);
            return;
        }

        if (_mouseMode == PointerActiveMode.Select && e.LeftButton == MouseButtonState.Pressed)
        {
            if (UpdateSelectInteraction(pos.X, pos.Y))
            {
                InvalidateCanvas();
            }
            return;
        }

        if (_mouseMode == PointerActiveMode.SelectText && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdatePdfTextSelection(pos.X, pos.Y);
            InvalidateCanvas();
            return;
        }

        if (_mouseMode == PointerActiveMode.Shape && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateShapeDrag(pos.X, pos.Y);
            return;
        }

        if (_mouseMode == PointerActiveMode.Laser && e.LeftButton == MouseButtonState.Pressed)
        {
            _liveInkOverlay.AddLaserPoint(pos, _motionClock.Elapsed.TotalSeconds, LaserColorArgb, LaserHoldAfterLift);
            EnsureMotionLoopRunning();
            return;
        }

        if (_mouseMode == PointerActiveMode.Snapshot && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateSnapshotDrag(pos);
            return;
        }

        if (_mouseMode == PointerActiveMode.InsertSpace && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateInsertSpaceDrag(pos.X, pos.Y);
            return;
        }

        if (_placingStamp != null)
        {
            var (swx, swy) = _camera.ScreenToWorld(pos.X, pos.Y);
            _placingStampWorld = (swx, swy);
            SetCanvasCursor(Cursors.Cross);
            InvalidateCanvas();
            return;
        }

        // Hover visuals for Insert Space
        if (CurrentTool == CanvasTool.InsertSpace)
        {
            UpdateInsertSpaceHover(pos.X, pos.Y);
            SetCanvasCursor(Cursors.SizeNS);
        }
        else if (_insertSpaceHoverWorldY.HasValue)
        {
            _insertSpaceHoverWorldY = null;
            InvalidateCanvas();
        }

        // Hover visuals for Mouse
        if (_isBuildingPolygon)
        {
            _polygonHoverScreenPt = pos;
            RenderPolygonPreview();
        }

        if (IsOverOverlayControl(pos))
        {
            if (_stylusMode != PointerActiveMode.Erase)
            {
                HideEraserCursor();
            }
            return;
        }

        if (CurrentTool == CanvasTool.Eraser)
        {
            ShowEraserCursor(pos.X, pos.Y);
        }
        else
        {
            if (_stylusMode != PointerActiveMode.Erase)
            {
                HideEraserCursor();
            }
            if (CurrentTool == CanvasTool.Snapshot)
            {
                SetCanvasCursor(Cursors.Cross);
            }
        }

        if (!_isSpaceHeld && !IsPickingLinkPosition &&
            CurrentTool is CanvasTool.Select or CanvasTool.Text or CanvasTool.Pan &&
            ComputeSelectionBoundsWorld() is { IsEmpty: false } selBounds)
        {
            var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
            var handle = HitTestSelectionHandle(wx, wy, selBounds);
            if (handle != SelectionHandle.None)
            {
                var desired = handle switch
                {
                    SelectionHandle.TopLeft or SelectionHandle.BottomRight => Cursors.SizeNWSE,
                    SelectionHandle.TopRight or SelectionHandle.BottomLeft => Cursors.SizeNESW,
                    SelectionHandle.Top or SelectionHandle.Bottom => Cursors.SizeNS,
                    SelectionHandle.Left or SelectionHandle.Right => Cursors.SizeWE,
                    SelectionHandle.Rotate => Cursors.Hand,
                    _ => Cursors.SizeAll
                };
                SetCanvasCursor(desired);
            }
            else if (selBounds.Contains(wx, wy))
            {
                SetCanvasCursor(Cursors.SizeAll);
            }
            else
            {
                SetCanvasCursor(CurrentTool == CanvasTool.Pan ? Cursors.Hand : Cursors.Arrow);
            }
        }
        else if (!_isSpaceHeld)
        {
            if (IsPickingLinkPosition)
            {
                SetCanvasCursor(Cursors.Cross);
            }
            else if (CurrentTool == CanvasTool.SelectText)
            {
                var (wx, wy) = _camera.ScreenToWorld(pos.X, pos.Y);
                SetCanvasCursor(TryHitTestPdfPage(wx, wy, out _, out _, out _, out _) ? Cursors.IBeam : Cursors.Arrow);
            }
            else
            {
                var (wxH, wyH) = _camera.ScreenToWorld(pos.X, pos.Y);
                if (CurrentTool == CanvasTool.Snapshot)
                {
                    SetCanvasCursor(Cursors.Cross);
                }
                else if (FindLinkAt(wxH, wyH) != null)
                {
                    SetCanvasCursor(Cursors.Hand);
                }
                else
                {
                    SetCanvasCursor(CurrentTool == CanvasTool.Pan ? Cursors.Hand : Cursors.Arrow);
                }
            }
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null)
        {
            return;
        }

        if (_mouseMode == PointerActiveMode.None)
        {
            return;
        }

        if (_mouseMode == PointerActiveMode.Pan && (e.ChangedButton == MouseButton.Middle || e.ChangedButton == MouseButton.Left))
        {
            _mouseMode = PointerActiveMode.None;
            SetCanvasCursor(_isSpaceHeld ? Cursors.Hand : Cursors.Arrow);
            ReleaseMouseCapture();
            EndInteractivePan();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            if (TryShowSelectionOrShapeContextMenu(e.GetPosition(this)))
            {
                e.Handled = true;
                return;
            }
            if (HasPdfTextSelection)
            {
                var ctx = new ContextMenu();
                var miCopy = new MenuItem { Header = "Copy Text  (Ctrl+C)" };
                miCopy.Click += (_, _) => CopySelectedPdfText();
                var miClear = new MenuItem { Header = "Clear Selection" };
                miClear.Click += (_, _) => ClearPdfTextSelection();
                ctx.Items.Add(miCopy);
                ctx.Items.Add(miClear);
                AppLocalization.TranslateVisualTree(ctx);
                ctx.IsOpen = true;
                e.Handled = true;
                return;
            }
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        var finished = _mouseMode;
        _mouseMode = PointerActiveMode.None;
        ReleaseMouseCapture();

        switch (finished)
        {
            case PointerActiveMode.Draw:
                FinishActiveStroke();
                break;
            case PointerActiveMode.Erase:
                FinishEraseSwipe();
                break;
            case PointerActiveMode.Select:
                FinishSelectInteraction();
                InvalidateCanvas();
                break;
            case PointerActiveMode.SelectText:
                FinishPdfTextSelection();
                InvalidateCanvas();
                break;
            case PointerActiveMode.Shape:
                FinishShapeDrag();
                break;
            case PointerActiveMode.Laser:
                _liveInkOverlay.EndLaserStroke(_motionClock.Elapsed.TotalSeconds);
                EnsureMotionLoopRunning();
                break;
            case PointerActiveMode.Snapshot:
                FinishSnapshotDrag();
                break;
            case PointerActiveMode.InsertSpace:
                FinishInsertSpaceDrag();
                break;
        }

        e.Handled = true;
    }

    private void OnCanvasMouseLeave(object sender, MouseEventArgs e)
    {
        if (_insertSpaceHoverWorldY.HasValue && !_insertSpaceDragging)
        {
            _insertSpaceHoverWorldY = null;
            InvalidateCanvas();
        }
        if (_stylusMode == PointerActiveMode.None && _mouseMode != PointerActiveMode.Erase)
        {
            HideEraserCursor();
        }
    }

    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        var modifiers = Keyboard.Modifiers;

        if ((modifiers & ModifierKeys.Control) != 0)
        {
            StopCameraMotion();
            double factor = e.Delta > 0 ? 1.14 : (1.0 / 1.14);
            _camera.ZoomAtScreenPoint(factor, pos.X, pos.Y);
            SyncCameraToDocument();
            if (_activeRichTextBox != null) UpdateActiveTextBoxLayout();
            if (HasSelection || HasPdfTextSelection) UpdateFloatingDeleteButton();
            CameraChanged?.Invoke();
            InvalidateCanvas();
            e.Handled = true;
            return;
        }

        // Smooth VSync easing for mouse wheel (crisp ~120ms settle, NO inertial roll-out)
        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            _panInertia.AddWheelScroll(e.Delta * 0.8, 0);
        }
        else
        {
            _panInertia.AddWheelScroll(0, e.Delta * 0.8);
        }

        EnsureMotionLoopRunning();
        e.Handled = true;
    }

    /// <summary>
    /// Handles Windows WM_MOUSEHWHEEL (tilt wheel, thumb wheel, and precision touchpad horizontal scroll).
    /// Positive <paramref name="wheelDelta"/> scrolls right (viewport moves right / content shifts left).
    /// </summary>
    public void HandleHorizontalMouseWheel(int wheelDelta)
    {
        if (wheelDelta == 0) return;

        double dx = ViewportCamera.ComputeHorizontalWheelPanDelta(wheelDelta, sensitivity: 0.8);
        _panInertia.AddWheelScroll(dx, 0);
        EnsureMotionLoopRunning();
    }

    private void OnCanvasKeyDown(object sender, KeyEventArgs e)
    {
        if (_activeRichTextBox != null && _activeRichTextBox.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Escape)
            {
                CommitActiveTextEdit();
                e.Handled = true;
            }
            return;
        }

        if (_isBuildingPolygon)
        {
            if (e.Key == Key.Enter)
            {
                CompleteCustomPolygon();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                CancelShapeDrag();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Back && _polygonVerticesWorld.Count > 1)
            {
                _polygonVerticesWorld.RemoveAt(_polygonVerticesWorld.Count - 1);
                RenderPolygonPreview();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            if (_placingStamp != null)
            {
                CancelStampPlacement();
                e.Handled = true;
                return;
            }
            if (_insertSpaceDragging || CurrentTool == CanvasTool.InsertSpace)
            {
                _insertSpaceDragging = false;
                _insertSpaceCurrentDeltaY = 0;
                _insertSpaceHoverWorldY = null;
                if (_mouseMode == PointerActiveMode.InsertSpace)
                {
                    _mouseMode = PointerActiveMode.None;
                    ReleaseMouseCapture();
                }
                if (_stylusMode == PointerActiveMode.InsertSpace)
                {
                    _stylusMode = PointerActiveMode.None;
                    ReleaseStylusCapture();
                }
                InsertSpaceCancelled?.Invoke();
                InvalidateCanvas();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Space && !_isSpaceHeld)
        {
            _isSpaceHeld = true;
            SetCanvasCursor(Cursors.Hand);
        }
        else if (e.Key == Key.Escape && HasSelection)
        {
            ClearSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.D && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && HasSelection)
        {
            DuplicateSelection();
            e.Handled = true;
        }
        else if ((e.Key == Key.Delete || e.Key == Key.Back) && HasSelection)
        {
            DeleteSelection();
            e.Handled = true;
        }
    }

    private void OnCanvasKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _isSpaceHeld = false;
            if (_mouseMode != PointerActiveMode.Pan)
            {
                SetCanvasCursor(Cursors.Arrow);
            }
        }
    }

    // ==================== UNIFIED SELECTION LOGIC ====================

    private bool TryBeginActiveSelectionTransform(
        double screenX,
        double screenY,
        double handleHitRadiusPx,
        double boxExpandPx,
        out bool isScaling)
    {
        isScaling = false;
        var currentBounds = ComputeSelectionBoundsWorld();
        if (currentBounds is not { IsEmpty: false } selBox)
        {
            return false;
        }

        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        var hitHandle = HitTestSelectionHandle(wx, wy, selBox, handleHitRadiusPx);
        if (hitHandle != SelectionHandle.None)
        {
            StartScalingSelection(hitHandle, selBox, wx, wy);
            isScaling = true;
            return true;
        }

        double expandWorld = boxExpandPx / Math.Max(0.25, _camera.Zoom);
        if (selBox.Expand(expandWorld).Contains(wx, wy))
        {
            StartMovingSelection(wx, wy);
            return true;
        }

        return false;
    }

    private Cursor? GetSelectionHoverCursor(
        double screenX,
        double screenY,
        double handleHitRadiusPx,
        double boxExpandPx)
    {
        var currentBounds = ComputeSelectionBoundsWorld();
        if (currentBounds is not { IsEmpty: false } selBounds)
        {
            return null;
        }

        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        var handle = HitTestSelectionHandle(wx, wy, selBounds, handleHitRadiusPx);
        if (handle != SelectionHandle.None)
        {
            return handle switch
            {
                SelectionHandle.TopLeft or SelectionHandle.BottomRight => Cursors.SizeNWSE,
                SelectionHandle.TopRight or SelectionHandle.BottomLeft => Cursors.SizeNESW,
                SelectionHandle.Top or SelectionHandle.Bottom => Cursors.SizeNS,
                SelectionHandle.Left or SelectionHandle.Right => Cursors.SizeWE,
                SelectionHandle.Rotate => Cursors.Hand,
                _ => Cursors.SizeAll
            };
        }

        double expandWorld = boxExpandPx / Math.Max(0.25, _camera.Zoom);
        return selBounds.Expand(expandWorld).Contains(wx, wy) ? Cursors.SizeAll : null;
    }

    private bool BeginSelectInteraction(
        double screenX,
        double screenY,
        bool isDoubleClick,
        double handleHitRadiusPx = 10.0,
        double boxExpandPx = 6.0,
        bool invokedByTouchOrPen = false)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);

        if (isDoubleClick)
        {
            var hitEq = FindEquationAt(wx, wy);
            if (hitEq != null)
            {
                ClearSelection();
                EditEquationRequested?.Invoke(hitEq);
                return true;
            }

            var hitLink = FindLinkAt(wx, wy);
            if (hitLink != null)
            {
                ClearSelection();
                EditLinkRequested?.Invoke(hitLink);
                return true;
            }

            var hitNote = FindTextNoteAt(wx, wy);
            if (hitNote != null)
            {
                ClearSelection();
                BeginEditTextNote(hitNote, invokedByTouchOrPen);
                return true;
            }

            // Double-click empty canvas creates a text note right there (just like OneNote)
            ClearSelection();
            CreateAndEditTextNoteAt(wx, wy, invokedByTouchOrPen);
            return true;
        }

        // 0. If Format Painter is armed, clicking a TextNote or EquationNote applies the captured text style immediately!
        if (_formatPainterState != null)
        {
            var fpNote = FindTextNoteAt(wx, wy);
            if (fpNote != null)
            {
                ApplyFormatPainterToTextNote(fpNote);
                return true;
            }
            var fpEq = FindEquationAt(wx, wy);
            if (fpEq != null)
            {
                ApplyFormatPainterToEquation(fpEq);
                return true;
            }
        }

        // 0b. Pressing a CanvasLink: quick click opens it, long-press (~450ms) opens its context menu & selects it,
        // dragging moves it! (Shift+click selects immediately without activating.)
        var clickedLink = FindLinkAt(wx, wy);
        if (clickedLink != null && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && !_selectedLinkIds.Contains(clickedLink.Id))
        {
            BeginLinkPressTracking(clickedLink, new Point(screenX, screenY));
            return false;
        }

        // 1. Grabbing any of the 8 handles or anywhere inside the current selection box scales/moves it
        if (TryBeginActiveSelectionTransform(screenX, screenY, handleHitRadiusPx, boxExpandPx, out _))
        {
            return true;
        }

        // 2. Clicking an UNSELECTED object records it for single-click selection on release, while still allowing
        // click+drag to draw a marquee/lasso selection instead of accidentally dragging the object underneath!
        void ClearAllSelectionSets()
        {
            _selectedStrokeIds.Clear();
            _selectedTextNoteIds.Clear();
            _selectedImageIds.Clear();
            _selectedEquationIds.Clear();
            _selectedLinkIds.Clear();
        }

        _pendingClickSelect = null;
        var note = FindTextNoteAt(wx, wy);
        if (note != null)
        {
            _pendingClickSelect = (PendingClickSelectKind.TextNote, note.Id, new Point(screenX, screenY));
        }
        else
        {
            var eq = FindEquationAt(wx, wy);
            if (eq != null)
            {
                _pendingClickSelect = (PendingClickSelectKind.Equation, eq.Id, new Point(screenX, screenY));
            }
            else if (clickedLink != null)
            {
                _pendingClickSelect = (PendingClickSelectKind.Link, clickedLink.Id, new Point(screenX, screenY));
            }
            else
            {
                var stroke = FindStrokeAt(wx, wy);
                if (stroke != null)
                {
                    _pendingClickSelect = (PendingClickSelectKind.Stroke, stroke.Id, new Point(screenX, screenY));
                }
                else
                {
                    var hitImg = FindImageAt(wx, wy);
                    if (hitImg != null)
                    {
                        _pendingClickSelect = (PendingClickSelectKind.Image, hitImg.Id, new Point(screenX, screenY));
                    }
                }
            }
        }

        // 4. Start GPU Lasso loop or GPU Rectangle marquee selection
        bool hadPriorSelection = HasSelection;
        ClearAllSelectionSets();
        _lassoPointsWorld.Clear();
        if (SelectionMode == CanvasSelectionMode.Lasso)
        {
            _isLassoSelecting = true;
            _isMarqueeSelecting = false;
            _marqueeWorld = null;
            _lassoPointsWorld.Add((wx, wy));
            _liveInkOverlay.ClearMarquee();
            _liveInkOverlay.BeginLasso(new Point(screenX, screenY));
        }
        else
        {
            _isLassoSelecting = false;
            _isMarqueeSelecting = true;
            _marqueeAnchorWorld = (wx, wy);
            _marqueeWorld = new WorldRect(wx, wy, wx, wy);
            _liveInkOverlay.ClearLasso();
            _liveInkOverlay.UpdateMarquee(new Rect(screenX, screenY, 0, 0));
        }
        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        return hadPriorSelection;
    }

    private void StartMovingSelection(double wx, double wy)
    {
        _isMovingSelection = true;
        _activeScaleHandle = SelectionHandle.None;
        _isMarqueeSelecting = false;
        _isLassoSelecting = false;
        _marqueeWorld = null;
        _lassoPointsWorld.Clear();
        _liveInkOverlay.ClearLasso();
        _liveInkOverlay.ClearMarquee();
        _moveLastWorld = (wx, wy);
        _moveAccumDeltaX = 0;
        _moveAccumDeltaY = 0;
    }

    private void StartScalingSelection(SelectionHandle handle, WorldRect currentBounds, double startWx, double startWy)
    {
        _activeScaleHandle = handle;
        _isMovingSelection = false;
        _isMarqueeSelecting = false;
        _isLassoSelecting = false;
        _marqueeWorld = null;
        _lassoPointsWorld.Clear();
        _liveInkOverlay.ClearLasso();
        _liveInkOverlay.ClearMarquee();
        var rawBounds = ComputeRawSelectionBoundsWorld() ?? currentBounds;
        _scaleOrigBounds = rawBounds;
        _scaleHandlePadWorld = 6.0 / Math.Max(0.25, _camera.Zoom);
        _rotateStartAngleRad = Math.Atan2(startWy - rawBounds.CenterY, startWx - rawBounds.CenterX);

        _scaleBeforeStrokes = _document.Strokes
            .Where(s => _selectedStrokeIds.Contains(s.Id))
            .Select(s => new StrokeGeometrySnapshot(
                s,
                [.. s.Points],
                s.BaseWidth,
                s.SubPaths?.Select(sp => new List<InkPoint>(sp)).ToList()))
            .ToList();

        _scaleBeforeNotes = _document.TextNotes
            .Where(n => _selectedTextNoteIds.Contains(n.Id))
            .Select(n => new TextNoteGeometrySnapshot(n, n.X, n.Y, n.Width, n.Height, n.FontSize, n.RotationDegrees))
            .ToList();

        _scaleBeforeImages = _document.Images
            .Where(i => _selectedImageIds.Contains(i.Id))
            .Select(i => new ImageGeometrySnapshot(i, i.X, i.Y, i.Width, i.Height, i.RotationDegrees))
            .ToList();

        _scaleBeforeEquations = _document.Equations
            .Where(e => _selectedEquationIds.Contains(e.Id))
            .Select(e => new EquationGeometrySnapshot(e, e.X, e.Y, e.Width, e.Height, e.FontSize, e.RotationDegrees))
            .ToList();

        _scaleBeforeLinks = _document.Links
            .Where(l => _selectedLinkIds.Contains(l.Id))
            .Select(l => new LinkGeometrySnapshot(l, l.X, l.Y, l.Width, l.Height, l.RotationDegrees))
            .ToList();
    }

    private SelectionHandle HitTestSelectionHandle(double wx, double wy, WorldRect b, double hitRadiusPx = 10.0)
    {
        double zoom = Math.Max(0.25, _camera.Zoom);
        double hitRadius = hitRadiusPx / zoom;
        double hitRadiusSq = hitRadius * hitRadius;
        double midX = b.CenterX;
        double midY = b.CenterY;

        // Check circular group-rotation handle above top-center first
        double rotOffsetWorld = 22.0 / zoom;
        double rotX = midX;
        double rotY = b.Top - rotOffsetWorld;
        double rotHitRadius = Math.Max(hitRadius, 12.0 / zoom);
        if (((wx - rotX) * (wx - rotX)) + ((wy - rotY) * (wy - rotY)) <= rotHitRadius * rotHitRadius)
        {
            return SelectionHandle.Rotate;
        }

        (SelectionHandle Handle, double X, double Y)[] handles =
        [
            (SelectionHandle.TopLeft, b.Left, b.Top),
            (SelectionHandle.TopRight, b.Right, b.Top),
            (SelectionHandle.BottomLeft, b.Left, b.Bottom),
            (SelectionHandle.BottomRight, b.Right, b.Bottom),
            (SelectionHandle.Top, midX, b.Top),
            (SelectionHandle.Bottom, midX, b.Bottom),
            (SelectionHandle.Left, b.Left, midY),
            (SelectionHandle.Right, b.Right, midY)
        ];

        foreach (var (h, hx, hy) in handles)
        {
            double dx = wx - hx;
            double dy = wy - hy;
            if ((dx * dx) + (dy * dy) <= hitRadiusSq)
            {
                return h;
            }
        }
        return SelectionHandle.None;
    }

    private void ApplySelectionScale(double wx, double wy)
    {
        if (_activeScaleHandle == SelectionHandle.Rotate)
        {
            ApplySelectionRotation(wx, wy);
            return;
        }

        const double minDim = 16.0;
        double origL = _scaleOrigBounds.Left;
        double origT = _scaleOrigBounds.Top;
        double origR = _scaleOrigBounds.Right;
        double origB = _scaleOrigBounds.Bottom;
        double origW = Math.Max(1.0, origR - origL);
        double origH = Math.Max(1.0, origB - origT);

        // Compensate for the visual selection box padding on the dragged handle edge so
        // dragging starts smoothly at 1.0x and the opposite edge stays mathematically fixed!
        double effWx = _activeScaleHandle switch
        {
            SelectionHandle.Left or SelectionHandle.TopLeft or SelectionHandle.BottomLeft => wx + _scaleHandlePadWorld,
            SelectionHandle.Right or SelectionHandle.TopRight or SelectionHandle.BottomRight => wx - _scaleHandlePadWorld,
            _ => wx
        };
        double effWy = _activeScaleHandle switch
        {
            SelectionHandle.Top or SelectionHandle.TopLeft or SelectionHandle.TopRight => wy + _scaleHandlePadWorld,
            SelectionHandle.Bottom or SelectionHandle.BottomLeft or SelectionHandle.BottomRight => wy - _scaleHandlePadWorld,
            _ => wy
        };

        double anchorX = _activeScaleHandle switch
        {
            SelectionHandle.Left or SelectionHandle.TopLeft or SelectionHandle.BottomLeft => origR,
            _ => origL
        };
        double anchorY = _activeScaleHandle switch
        {
            SelectionHandle.Top or SelectionHandle.TopLeft or SelectionHandle.TopRight => origB,
            _ => origT
        };

        double newL = origL, newT = origT, newR = origR, newB = origB;

        switch (_activeScaleHandle)
        {
            case SelectionHandle.Left:
                newL = Math.Clamp(effWx, 0.0, origR - minDim);
                break;
            case SelectionHandle.Right:
                newR = Math.Max(effWx, origL + minDim);
                break;
            case SelectionHandle.Top:
                newT = Math.Clamp(effWy, 0.0, origB - minDim);
                break;
            case SelectionHandle.Bottom:
                newB = Math.Max(effWy, origT + minDim);
                break;
            case SelectionHandle.TopLeft:
                newL = Math.Clamp(effWx, 0.0, origR - minDim);
                newT = Math.Clamp(effWy, 0.0, origB - minDim);
                break;
            case SelectionHandle.TopRight:
                newR = Math.Max(effWx, origL + minDim);
                newT = Math.Clamp(effWy, 0.0, origB - minDim);
                break;
            case SelectionHandle.BottomLeft:
                newL = Math.Clamp(effWx, 0.0, origR - minDim);
                newB = Math.Max(effWy, origT + minDim);
                break;
            case SelectionHandle.BottomRight:
                newR = Math.Max(effWx, origL + minDim);
                newB = Math.Max(effWy, origT + minDim);
                break;
        }

        double scaleX = (newR - newL) / origW;
        double scaleY = (newB - newT) / origH;

        bool isCorner = _activeScaleHandle is SelectionHandle.TopLeft or SelectionHandle.TopRight
                        or SelectionHandle.BottomLeft or SelectionHandle.BottomRight;

        // Corner handles keep aspect ratio smoothly using exact projection along the box diagonal
        // (eliminates any sudden size jump when dragging off-diagonal!). Hold Shift for free stretch.
        if (isCorner && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            double origCornerX = _activeScaleHandle is SelectionHandle.TopLeft or SelectionHandle.BottomLeft ? origL : origR;
            double origCornerY = _activeScaleHandle is SelectionHandle.TopLeft or SelectionHandle.TopRight ? origT : origB;
            double diagX = origCornerX - anchorX;
            double diagY = origCornerY - anchorY;
            double diagLenSq = (diagX * diagX) + (diagY * diagY);

            double uniform = diagLenSq > 1e-6
                ? (((effWx - anchorX) * diagX) + ((effWy - anchorY) * diagY)) / diagLenSq
                : Math.Max(scaleX, scaleY);

            double minUniform = Math.Max(minDim / origW, minDim / origH);
            uniform = Math.Max(uniform, minUniform);

            // Keep left >= 0 and top >= 0 when anchored on right/bottom
            if (_activeScaleHandle is SelectionHandle.TopLeft or SelectionHandle.BottomLeft)
            {
                uniform = Math.Min(uniform, origR / origW);
            }
            if (_activeScaleHandle is SelectionHandle.TopLeft or SelectionHandle.TopRight)
            {
                uniform = Math.Min(uniform, origB / origH);
            }
            uniform = Math.Max(uniform, minUniform);

            scaleX = uniform;
            scaleY = uniform;
        }

        double widthScale = Math.Sqrt(Math.Max(0.01, scaleX * scaleY));

        foreach (var snap in _scaleBeforeStrokes)
        {
            var pts = new List<InkPoint>(snap.Points.Count);
            for (int i = 0; i < snap.Points.Count; i++)
            {
                var p = snap.Points[i];
                double nx = Math.Max(0.0, anchorX + ((p.X - anchorX) * scaleX));
                double ny = Math.Max(0.0, anchorY + ((p.Y - anchorY) * scaleY));
                pts.Add(new InkPoint(nx, ny, p.Pressure));
            }
            snap.Stroke.Points = pts;
            if (snap.SubPaths != null)
            {
                var scaledSubs = new List<List<InkPoint>>(snap.SubPaths.Count);
                for (int k = 0; k < snap.SubPaths.Count; k++)
                {
                    var origSub = snap.SubPaths[k];
                    var sub = new List<InkPoint>(origSub.Count);
                    for (int i = 0; i < origSub.Count; i++)
                    {
                        var p = origSub[i];
                        double nx = Math.Max(0.0, anchorX + ((p.X - anchorX) * scaleX));
                        double ny = Math.Max(0.0, anchorY + ((p.Y - anchorY) * scaleY));
                        sub.Add(new InkPoint(nx, ny, p.Pressure));
                    }
                    scaledSubs.Add(sub);
                }
                snap.Stroke.SubPaths = scaledSubs;
            }
            snap.Stroke.BaseWidth = Math.Clamp(snap.BaseWidth * widthScale, 0.5, 80.0);
            snap.Stroke.RecalculateBounds();
        }

        foreach (var snap in _scaleBeforeNotes)
        {
            if (!string.IsNullOrWhiteSpace(snap.Note.GraphGroupId))
            {
                // Graph axis labels & tick numbers scale strictly proportionally with the graph without inflating/drifting
                double nx = Math.Max(0.0, anchorX + ((snap.X - anchorX) * scaleX));
                double ny = Math.Max(0.0, anchorY + ((snap.Y - anchorY) * scaleY));
                snap.Note.X = nx;
                snap.Note.Y = ny;
                snap.Note.Width = Math.Max(12.0, snap.Width * scaleX);
                snap.Note.Height = Math.Max(10.0, snap.Height * scaleY);
                snap.Note.FontSize = Math.Clamp(snap.FontSize * widthScale, 5.5, 96.0);
                continue;
            }

            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double ncx = anchorX + ((icx - anchorX) * scaleX);
            double ncy = anchorY + ((icy - anchorY) * scaleY);
            double nw = Math.Max(40.0, snap.Width * scaleX);
            double nh = Math.Max(28.0, snap.Height * scaleY);
            snap.Note.Width = nw;
            snap.Note.Height = nh;
            snap.Note.X = Math.Max(0.0, ncx - (nw * 0.5));
            snap.Note.Y = Math.Max(0.0, ncy - (nh * 0.5));
            if (isCorner)
            {
                snap.Note.FontSize = Math.Clamp(snap.FontSize * widthScale, 8.0, 96.0);
            }
        }

        foreach (var snap in _scaleBeforeImages)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double ncx = anchorX + ((icx - anchorX) * scaleX);
            double ncy = anchorY + ((icy - anchorY) * scaleY);
            double nw = Math.Max(24.0, snap.Width * scaleX);
            double nh = Math.Max(24.0, snap.Height * scaleY);
            snap.Image.Width = nw;
            snap.Image.Height = nh;
            snap.Image.X = Math.Max(0.0, ncx - (nw * 0.5));
            snap.Image.Y = Math.Max(0.0, ncy - (nh * 0.5));
        }

        foreach (var snap in _scaleBeforeEquations)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double ncx = anchorX + ((icx - anchorX) * scaleX);
            double ncy = anchorY + ((icy - anchorY) * scaleY);
            double nw = Math.Max(40.0, snap.Width * scaleX);
            double nh = Math.Max(24.0, snap.Height * scaleY);
            snap.Equation.Width = nw;
            snap.Equation.Height = nh;
            snap.Equation.X = Math.Max(0.0, ncx - (nw * 0.5));
            snap.Equation.Y = Math.Max(0.0, ncy - (nh * 0.5));
            if (isCorner)
            {
                snap.Equation.FontSize = Math.Clamp(snap.FontSize * widthScale, 8.0, 144.0);
                NotifyTextSelectionFormat();
            }
        }

        foreach (var snap in _scaleBeforeLinks)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double ncx = anchorX + ((icx - anchorX) * scaleX);
            double ncy = anchorY + ((icy - anchorY) * scaleY);
            double nw = Math.Max(72.0, snap.Width * scaleX);
            double nh = Math.Max(26.0, snap.Height * scaleY);
            snap.Link.Width = nw;
            snap.Link.Height = nh;
            snap.Link.X = Math.Max(0.0, ncx - (nw * 0.5));
            snap.Link.Y = Math.Max(0.0, ncy - (nh * 0.5));
        }

        UpdateFloatingDeleteButton();
    }

    private void ApplySelectionRotation(double wx, double wy)
    {
        double cx = _scaleOrigBounds.CenterX;
        double cy = _scaleOrigBounds.CenterY;

        double curAngle = Math.Atan2(wy - cy, wx - cx);
        double deltaRad = curAngle - _rotateStartAngleRad;
        double deltaDeg = deltaRad * (180.0 / Math.PI);

        // Hold Shift to snap to clean 15-degree steps
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            deltaDeg = Math.Round(deltaDeg / 15.0) * 15.0;
            deltaRad = deltaDeg * (Math.PI / 180.0);
        }

        double cos = Math.Cos(deltaRad);
        double sin = Math.Sin(deltaRad);

        foreach (var snap in _scaleBeforeStrokes)
        {
            var pts = new List<InkPoint>(snap.Points.Count);
            for (int i = 0; i < snap.Points.Count; i++)
            {
                var p = snap.Points[i];
                double dx = p.X - cx;
                double dy = p.Y - cy;
                double nx = Math.Max(0.0, cx + (dx * cos) - (dy * sin));
                double ny = Math.Max(0.0, cy + (dx * sin) + (dy * cos));
                pts.Add(new InkPoint(nx, ny, p.Pressure));
            }
            snap.Stroke.Points = pts;

            if (snap.SubPaths != null)
            {
                var rotSubs = new List<List<InkPoint>>(snap.SubPaths.Count);
                for (int k = 0; k < snap.SubPaths.Count; k++)
                {
                    var origSub = snap.SubPaths[k];
                    var sub = new List<InkPoint>(origSub.Count);
                    for (int i = 0; i < origSub.Count; i++)
                    {
                        var p = origSub[i];
                        double dx = p.X - cx;
                        double dy = p.Y - cy;
                        double nx = Math.Max(0.0, cx + (dx * cos) - (dy * sin));
                        double ny = Math.Max(0.0, cy + (dx * sin) + (dy * cos));
                        sub.Add(new InkPoint(nx, ny, p.Pressure));
                    }
                    rotSubs.Add(sub);
                }
                snap.Stroke.SubPaths = rotSubs;
            }
            snap.Stroke.RecalculateBounds();
        }

        foreach (var snap in _scaleBeforeNotes)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double dx = icx - cx;
            double dy = icy - cy;
            double ncx = cx + (dx * cos) - (dy * sin);
            double ncy = cy + (dx * sin) + (dy * cos);
            snap.Note.X = Math.Max(0.0, ncx - (snap.Width * 0.5));
            snap.Note.Y = Math.Max(0.0, ncy - (snap.Height * 0.5));
            snap.Note.RotationDegrees = snap.RotationDegrees + deltaDeg;
        }

        foreach (var snap in _scaleBeforeImages)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double dx = icx - cx;
            double dy = icy - cy;
            double ncx = cx + (dx * cos) - (dy * sin);
            double ncy = cy + (dx * sin) + (dy * cos);
            snap.Image.X = Math.Max(0.0, ncx - (snap.Width * 0.5));
            snap.Image.Y = Math.Max(0.0, ncy - (snap.Height * 0.5));
            snap.Image.RotationDegrees = snap.RotationDegrees + deltaDeg;
        }

        foreach (var snap in _scaleBeforeEquations)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double dx = icx - cx;
            double dy = icy - cy;
            double ncx = cx + (dx * cos) - (dy * sin);
            double ncy = cy + (dx * sin) + (dy * cos);
            snap.Equation.X = Math.Max(0.0, ncx - (snap.Width * 0.5));
            snap.Equation.Y = Math.Max(0.0, ncy - (snap.Height * 0.5));
            snap.Equation.RotationDegrees = snap.RotationDegrees + deltaDeg;
        }

        foreach (var snap in _scaleBeforeLinks)
        {
            double icx = snap.X + (snap.Width * 0.5);
            double icy = snap.Y + (snap.Height * 0.5);
            double dx = icx - cx;
            double dy = icy - cy;
            double ncx = cx + (dx * cos) - (dy * sin);
            double ncy = cy + (dx * sin) + (dy * cos);
            snap.Link.X = Math.Max(0.0, ncx - (snap.Width * 0.5));
            snap.Link.Y = Math.Max(0.0, ncy - (snap.Height * 0.5));
            snap.Link.RotationDegrees = snap.RotationDegrees + deltaDeg;
        }

        UpdateFloatingDeleteButton();
    }

    private void AppendLassoSample(double screenX, double screenY, bool renderImmediately)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        double minDistSq = Math.Pow(2.0 / Math.Max(0.2, _camera.Zoom), 2);
        if (_lassoPointsWorld.Count == 0)
        {
            _lassoPointsWorld.Add((wx, wy));
            _liveInkOverlay.AppendLassoScreenPoint(new Point(screenX, screenY), renderImmediately);
            return;
        }

        var last = _lassoPointsWorld[^1];
        double dx = wx - last.X;
        double dy = wy - last.Y;
        if ((dx * dx) + (dy * dy) >= minDistSq)
        {
            _lassoPointsWorld.Add((wx, wy));
            _liveInkOverlay.AppendLassoScreenPoint(new Point(screenX, screenY), renderImmediately);
        }
    }

    private bool UpdateSelectInteraction(double screenX, double screenY)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);

        if (_pendingLinkPress != null)
        {
            double moveDist = double.Hypot(screenX - _pendingLinkPressScreen.X, screenY - _pendingLinkPressScreen.Y);
            if (moveDist > 8.0)
            {
                var draggedLink = _pendingLinkPress;
                CancelLinkPressTracking();
                _selectedStrokeIds.Clear();
                _selectedTextNoteIds.Clear();
                _selectedImageIds.Clear();
                _selectedEquationIds.Clear();
                _selectedLinkIds.Clear();
                _selectedLinkIds.Add(draggedLink.Id);
                var (startWx, startWy) = _camera.ScreenToWorld(_pendingLinkPressScreen.X, _pendingLinkPressScreen.Y);
                StartMovingSelection(startWx, startWy);
                UpdateFloatingDeleteButton();
                SelectionChanged?.Invoke();
            }
            else
            {
                return false;
            }
        }

        if (_activeScaleHandle != SelectionHandle.None)
        {
            ApplySelectionScale(wx, wy);
            return true;
        }

        if (_isMovingSelection)
        {
            double dx = wx - _moveLastWorld.X;
            double dy = wy - _moveLastWorld.Y;

            // Clamp so selection never slides off past top-left (0, 0)
            var bounds = ComputeSelectionBoundsWorld();
            if (bounds is { IsEmpty: false } b)
            {
                if (b.Left + dx < 0) dx = -b.Left;
                if (b.Top + dy < 0) dy = -b.Top;
            }

            if (Math.Abs(dx) > 1e-6 || Math.Abs(dy) > 1e-6)
            {
                ShiftSelectedItems(dx, dy);
                _moveAccumDeltaX += dx;
                _moveAccumDeltaY += dy;
                UpdateFloatingDeleteButton();
            }

            _moveLastWorld = (wx, wy);
            return true;
        }

        if (_pendingClickSelect is { } pendingClick &&
            double.Hypot(screenX - pendingClick.StartScreen.X, screenY - pendingClick.StartScreen.Y) > 5.0)
        {
            _pendingClickSelect = null;
        }

        if (_isLassoSelecting)
        {
            AppendLassoSample(screenX, screenY, renderImmediately: true);
            return false; // GPU LiveInkOverlay renders the lasso directly — zero Skia PDF redraw!
        }

        if (_isMarqueeSelecting)
        {
            double left = Math.Min(_marqueeAnchorWorld.X, wx);
            double top = Math.Min(_marqueeAnchorWorld.Y, wy);
            double right = Math.Max(_marqueeAnchorWorld.X, wx);
            double bottom = Math.Max(_marqueeAnchorWorld.Y, wy);
            _marqueeWorld = new WorldRect(left, top, right, bottom);

            var (sx0, sy0) = _camera.WorldToScreen(left, top);
            var (sx1, sy1) = _camera.WorldToScreen(right, bottom);
            _liveInkOverlay.UpdateMarquee(new Rect(
                Math.Min(sx0, sx1),
                Math.Min(sy0, sy1),
                Math.Abs(sx1 - sx0),
                Math.Abs(sy1 - sy0)));
            return false; // GPU LiveInkOverlay renders the marquee directly — zero Skia PDF redraw!
        }

        return false;
    }

    private void FinishSelectInteraction()
    {
        _liveInkOverlay.ClearLasso();
        _liveInkOverlay.ClearMarquee();

        if (_pendingLinkPress != null || _linkLongPressFired)
        {
            if (FinishLinkPressOnRelease(wasTap: true))
            {
                return;
            }
        }

        if (_activeScaleHandle != SelectionHandle.None)
        {
            _activeScaleHandle = SelectionHandle.None;
            var afterStrokes = _scaleBeforeStrokes
                .Select(s => new StrokeGeometrySnapshot(
                    s.Stroke,
                    [.. s.Stroke.Points],
                    s.Stroke.BaseWidth,
                    s.Stroke.SubPaths?.Select(sp => new List<InkPoint>(sp)).ToList()))
                .ToList();
            var afterNotes = _scaleBeforeNotes
                .Select(n => new TextNoteGeometrySnapshot(n.Note, n.Note.X, n.Note.Y, n.Note.Width, n.Note.Height, n.Note.FontSize, n.Note.RotationDegrees))
                .ToList();
            var afterImages = _scaleBeforeImages
                .Select(i => new ImageGeometrySnapshot(i.Image, i.Image.X, i.Image.Y, i.Image.Width, i.Image.Height, i.Image.RotationDegrees))
                .ToList();
            var afterEquations = _scaleBeforeEquations
                .Select(e => new EquationGeometrySnapshot(e.Equation, e.Equation.X, e.Equation.Y, e.Equation.Width, e.Equation.Height, e.Equation.FontSize, e.Equation.RotationDegrees))
                .ToList();
            var afterLinks = _scaleBeforeLinks
                .Select(l => new LinkGeometrySnapshot(l.Link, l.Link.X, l.Link.Y, l.Link.Width, l.Link.Height, l.Link.RotationDegrees))
                .ToList();

            if (afterStrokes.Count > 0 || afterNotes.Count > 0 || afterImages.Count > 0 || afterEquations.Count > 0 || afterLinks.Count > 0)
            {
                _history.RecordAlreadyExecuted(new TransformSelectionAction(
                    _scaleBeforeStrokes, afterStrokes,
                    _scaleBeforeNotes, afterNotes,
                    _scaleBeforeImages, afterImages,
                    _scaleBeforeEquations, afterEquations,
                    _scaleBeforeLinks, afterLinks));
                DocumentModified?.Invoke();
            }

            _scaleBeforeStrokes = [];
            _scaleBeforeNotes = [];
            _scaleBeforeImages = [];
            _scaleBeforeEquations = [];
            _scaleBeforeLinks = [];
        }

        if (_isMovingSelection)
        {
            _isMovingSelection = false;
            if (Math.Abs(_moveAccumDeltaX) > 0.25 || Math.Abs(_moveAccumDeltaY) > 0.25)
            {
                var strokes = _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList();
                var notes = _document.TextNotes.Where(n => _selectedTextNoteIds.Contains(n.Id)).ToList();
                var images = _document.Images.Where(i => _selectedImageIds.Contains(i.Id)).ToList();
                var equations = _document.Equations.Where(e => _selectedEquationIds.Contains(e.Id)).ToList();
                var links = _document.Links.Where(l => _selectedLinkIds.Contains(l.Id)).ToList();
                _history.RecordAlreadyExecuted(new MoveSelectionAction(strokes, notes, _moveAccumDeltaX, _moveAccumDeltaY, images, equations, links));
                DocumentModified?.Invoke();
            }
        }

        if (_pendingClickSelect is { } clickTarget)
        {
            _pendingClickSelect = null;
            _isLassoSelecting = false;
            _isMarqueeSelecting = false;
            _marqueeWorld = null;
            _lassoPointsWorld.Clear();
            _selectedStrokeIds.Clear();
            _selectedTextNoteIds.Clear();
            _selectedImageIds.Clear();
            _selectedEquationIds.Clear();
            _selectedLinkIds.Clear();
            switch (clickTarget.Kind)
            {
                case PendingClickSelectKind.TextNote: _selectedTextNoteIds.Add(clickTarget.Id); break;
                case PendingClickSelectKind.Equation: _selectedEquationIds.Add(clickTarget.Id); break;
                case PendingClickSelectKind.Link: _selectedLinkIds.Add(clickTarget.Id); break;
                case PendingClickSelectKind.Stroke: _selectedStrokeIds.Add(clickTarget.Id); break;
                case PendingClickSelectKind.Image: _selectedImageIds.Add(clickTarget.Id); break;
            }
            UpdateFloatingDeleteButton();
            SelectionChanged?.Invoke();
            InvalidateCanvas();
            return;
        }

        if (_isLassoSelecting)
        {
            _isLassoSelecting = false;
            _selectedStrokeIds.Clear();
            _selectedTextNoteIds.Clear();
            _selectedImageIds.Clear();
            _selectedEquationIds.Clear();
            _selectedLinkIds.Clear();

            if (_lassoPointsWorld.Count >= 3)
            {
                var polyBounds = StrokeGeometry.ComputePolygonBounds(_lassoPointsWorld);
                foreach (var s in _document.Strokes)
                {
                    if (!IsItemInSelectionScope(s.LayerId)) continue;
                    if (StrokeGeometry.IsStrokeCompletelyInsidePolygon(s, _lassoPointsWorld, polyBounds))
                    {
                        _selectedStrokeIds.Add(s.Id);
                    }
                }
                foreach (var n in _document.TextNotes)
                {
                    if (!IsItemInSelectionScope(n.LayerId)) continue;
                    if (StrokeGeometry.IsRectCompletelyInsidePolygon(n.Bounds, _lassoPointsWorld, polyBounds))
                    {
                        _selectedTextNoteIds.Add(n.Id);
                    }
                }
                foreach (var img in _document.Images)
                {
                    if (!IsItemInSelectionScope(img.LayerId)) continue;
                    if (StrokeGeometry.IsRectCompletelyInsidePolygon(img.Bounds, _lassoPointsWorld, polyBounds))
                    {
                        _selectedImageIds.Add(img.Id);
                    }
                }
                foreach (var eq in _document.Equations)
                {
                    if (!IsItemInSelectionScope(eq.LayerId)) continue;
                    if (StrokeGeometry.IsRectCompletelyInsidePolygon(eq.Bounds, _lassoPointsWorld, polyBounds))
                    {
                        _selectedEquationIds.Add(eq.Id);
                    }
                }
                foreach (var lnk in _document.Links)
                {
                    if (!IsItemInSelectionScope(lnk.LayerId)) continue;
                    if (StrokeGeometry.IsRectCompletelyInsidePolygon(lnk.Bounds, _lassoPointsWorld, polyBounds))
                    {
                        _selectedLinkIds.Add(lnk.Id);
                    }
                }
            }

            _lassoPointsWorld.Clear();
        }

        if (_isMarqueeSelecting)
        {
            _isMarqueeSelecting = false;
            _selectedStrokeIds.Clear();
            _selectedTextNoteIds.Clear();
            _selectedImageIds.Clear();
            _selectedEquationIds.Clear();
            _selectedLinkIds.Clear();
            if (_marqueeWorld is { IsEmpty: false } rect)
            {
                foreach (var s in _document.Strokes)
                {
                    if (IsItemInSelectionScope(s.LayerId) && s.Bounds.Intersects(rect)) _selectedStrokeIds.Add(s.Id);
                }
                foreach (var n in _document.TextNotes)
                {
                    if (IsItemInSelectionScope(n.LayerId) && n.Bounds.Intersects(rect)) _selectedTextNoteIds.Add(n.Id);
                }
                foreach (var img in _document.Images)
                {
                    if (IsItemInSelectionScope(img.LayerId) && img.Bounds.Intersects(rect)) _selectedImageIds.Add(img.Id);
                }
                foreach (var eq in _document.Equations)
                {
                    if (IsItemInSelectionScope(eq.LayerId) && eq.Bounds.Intersects(rect)) _selectedEquationIds.Add(eq.Id);
                }
                foreach (var lnk in _document.Links)
                {
                    if (IsItemInSelectionScope(lnk.LayerId) && lnk.Bounds.Intersects(rect)) _selectedLinkIds.Add(lnk.Id);
                }
            }
            _marqueeWorld = null;
        }

        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
    }

    private void ShiftSelectedItems(double dx, double dy)
    {
        foreach (var s in _document.Strokes)
        {
            if (!_selectedStrokeIds.Contains(s.Id)) continue;
            for (int i = 0; i < s.Points.Count; i++)
            {
                var p = s.Points[i];
                s.Points[i] = new InkPoint(p.X + dx, p.Y + dy, p.Pressure);
            }
            if (s.SubPaths != null)
            {
                for (int k = 0; k < s.SubPaths.Count; k++)
                {
                    var sp = s.SubPaths[k];
                    for (int i = 0; i < sp.Count; i++)
                    {
                        var p = sp[i];
                        sp[i] = new InkPoint(p.X + dx, p.Y + dy, p.Pressure);
                    }
                }
            }
            s.RecalculateBounds();
        }

        foreach (var n in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(n.Id)) continue;
            n.X += dx;
            n.Y += dy;
        }
        foreach (var img in _document.Images)
        {
            if (!_selectedImageIds.Contains(img.Id)) continue;
            img.X += dx;
            img.Y += dy;
        }
        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            eq.X += dx;
            eq.Y += dy;
        }
        foreach (var lnk in _document.Links)
        {
            if (!_selectedLinkIds.Contains(lnk.Id)) continue;
            lnk.X += dx;
            lnk.Y += dy;
        }
    }

    private bool IsItemInLayerScope(string? itemLayerId, bool allowAllLayers)
    {
        _document.EnsureDefaultLayer();
        var layer = _document.FindLayer(itemLayerId);
        if (!layer.IsVisible) return false;
        if (allowAllLayers) return true;
        return string.Equals(layer.Id, _document.ActiveLayerId, StringComparison.Ordinal);
    }

    private bool IsItemInSelectionScope(string? itemLayerId) => IsItemInLayerScope(itemLayerId, SelectAllLayers);
    private bool IsItemInEraserScope(string? itemLayerId) => IsItemInLayerScope(itemLayerId, EraseAllLayers);

    private string GetActiveLayerIdForNewItem()
    {
        _document.EnsureDefaultLayer();
        var active = _document.FindLayer(_document.ActiveLayerId);
        if (!active.IsVisible)
        {
            active.IsVisible = true;
            _layerPanel.Refresh();
        }
        return active.Id;
    }

    private void OnRenameLayerRequested(CanvasLayer layer)
    {
        var owner = Window.GetWindow(this);
        string? name = AppDialog.PromptText(owner, "Rename Layer", "Enter a new name for this layer:", layer.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        layer.Name = name.Trim();
        _layerPanel.Refresh();
        DocumentModified?.Invoke();
    }

    private void OnDeleteLayerRequested(CanvasLayer layer)
    {
        _document.EnsureDefaultLayer();
        if (_document.Layers.Count <= 1) return;

        string before = JsonSerializer.Serialize(_document);
        string targetId = layer.Id;
        bool isDefault = _document.Layers[0].Id == targetId;

        bool Matches(string? lid) =>
            string.Equals(lid, targetId, StringComparison.Ordinal) ||
            (isDefault && string.IsNullOrWhiteSpace(lid));

        _document.Strokes.RemoveAll(s => Matches(s.LayerId));
        _document.TextNotes.RemoveAll(n => Matches(n.LayerId));
        _document.Images.RemoveAll(im => Matches(im.LayerId));
        _document.Equations.RemoveAll(eq => Matches(eq.LayerId));
        _document.Links.RemoveAll(l => Matches(l.LayerId));
        _document.PdfPlacements.RemoveAll(p => Matches(p.LayerId));
        _document.Layers.Remove(layer);
        _document.EnsureDefaultLayer();

        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Delete Layer", before, after));
        ClearSelection();
        _layerPanel.Refresh();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    private InkStroke? FindStrokeAt(double wx, double wy)
    {
        double hitRadiusWorld = 10.0 / Math.Max(0.2, _camera.Zoom);
        for (int i = _document.Strokes.Count - 1; i >= 0; i--)
        {
            if (!IsItemInSelectionScope(_document.Strokes[i].LayerId)) continue;
            if (StrokeGeometry.HitTestStroke(_document.Strokes[i], wx, wy, hitRadiusWorld))
            {
                return _document.Strokes[i];
            }
        }
        return null;
    }

    private WorldRect? ComputeRawSelectionBoundsWorld()
    {
        if (!HasSelection) return null;

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        bool any = false;

        foreach (var s in _document.Strokes)
        {
            if (!_selectedStrokeIds.Contains(s.Id)) continue;
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
            any = true;
        }

        foreach (var n in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(n.Id)) continue;
            var b = n.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
            any = true;
        }

        foreach (var img in _document.Images)
        {
            if (!_selectedImageIds.Contains(img.Id)) continue;
            var b = img.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
            any = true;
        }

        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            var b = eq.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
            any = true;
        }

        foreach (var lnk in _document.Links)
        {
            if (!_selectedLinkIds.Contains(lnk.Id)) continue;
            var b = lnk.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
            any = true;
        }

        if (!any) return null;
        return new WorldRect(minX, minY, maxX, maxY);
    }

    private WorldRect? ComputeSelectionBoundsWorld()
    {
        var raw = ComputeRawSelectionBoundsWorld();
        if (raw is not { IsEmpty: false } r) return null;
        double pad = 6.0 / Math.Max(0.25, _camera.Zoom);
        return new WorldRect(Math.Max(0, r.Left - pad), Math.Max(0, r.Top - pad), r.Right + pad, r.Bottom + pad);
    }

    private void PruneStaleSelectionIds()
    {
        var liveStrokes = _document.Strokes.Select(s => s.Id).ToHashSet();
        var liveNotes = _document.TextNotes.Select(n => n.Id).ToHashSet();
        var liveImages = _document.Images.Select(i => i.Id).ToHashSet();
        var liveEquations = _document.Equations.Select(e => e.Id).ToHashSet();
        var liveLinks = _document.Links.Select(l => l.Id).ToHashSet();
        _selectedStrokeIds.RemoveWhere(id => !liveStrokes.Contains(id));
        _selectedTextNoteIds.RemoveWhere(id => !liveNotes.Contains(id));
        _selectedImageIds.RemoveWhere(id => !liveImages.Contains(id));
        _selectedEquationIds.RemoveWhere(id => !liveEquations.Contains(id));
        _selectedLinkIds.RemoveWhere(id => !liveLinks.Contains(id));
    }

    private void UpdateFloatingDeleteButton()
    {
        ExpandSelectionForGraphGroups();
        UpdateFloatingPdfCopyBar();

        var bounds = ComputeSelectionBoundsWorld();
        if (bounds is not { IsEmpty: false } sel || _isMarqueeSelecting || _isLassoSelecting)
        {
            _floatingSelectionBar.Visibility = Visibility.Collapsed;
            return;
        }

        bool isTextBoxOnly = (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0) &&
                             _selectedStrokeIds.Count == 0 &&
                             _selectedImageIds.Count == 0 &&
                             _selectedLinkIds.Count == 0;
        bool isSingleImageOnly = _selectedImageIds.Count == 1 &&
                                 _selectedStrokeIds.Count == 0 &&
                                 _selectedTextNoteIds.Count == 0 &&
                                 _selectedEquationIds.Count == 0 &&
                                 _selectedLinkIds.Count == 0;
        bool showStrokeColor = _selectedStrokeIds.Count > 0;
        bool showFill = HasSelectedClosedShape;
        bool showBeautify = BetterNotes.App.Services.GitHubUpdateService.EnableBeautifyHandwritingFeature && HasSelectedFreehandStrokes;

        _floatingColorButton.Visibility = showStrokeColor ? Visibility.Visible : Visibility.Collapsed;
        _floatingFillButton.Visibility = showFill ? Visibility.Visible : Visibility.Collapsed;
        _floatingFillDivider.Visibility = (showStrokeColor && showFill) ? Visibility.Visible : Visibility.Collapsed;

        _floatingTextBgButton.Visibility = isTextBoxOnly ? Visibility.Visible : Visibility.Collapsed;
        _floatingTextBgDivider.Visibility = isTextBoxOnly ? Visibility.Visible : Visibility.Collapsed;
        _floatingTextBorderButton.Visibility = isTextBoxOnly ? Visibility.Visible : Visibility.Collapsed;
        _floatingCropButton.Visibility = isSingleImageOnly ? Visibility.Visible : Visibility.Collapsed;

        _floatingActionDivider.Visibility = (showStrokeColor || isTextBoxOnly || isSingleImageOnly) ? Visibility.Visible : Visibility.Collapsed;
        _floatingCopyButton.Visibility = Visibility.Visible;
        _floatingDuplicateButton.Visibility = Visibility.Visible;
        _floatingBeautifyButton.Visibility = showBeautify ? Visibility.Visible : Visibility.Collapsed;
        _floatingDeleteDivider.Visibility = Visibility.Visible;

        _floatingSelectionBar.Visibility = Visibility.Visible;
        _floatingSelectionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double barWidth = _floatingSelectionBar.DesiredSize.Width > 10
            ? _floatingSelectionBar.DesiredSize.Width
            : (_floatingSelectionBar.ActualWidth > 10 ? _floatingSelectionBar.ActualWidth : 230.0);
        double barHeight = _floatingSelectionBar.DesiredSize.Height > 10
            ? _floatingSelectionBar.DesiredSize.Height
            : 30.0;

        var (sxLeft, syTop) = _camera.WorldToScreen(sel.Left, sel.Top);
        var (sxRight, syBottom) = _camera.WorldToScreen(sel.Right, sel.Bottom);
        double rotCenterX = (sxLeft + sxRight) * 0.5;
        double maxLeft = Math.Max(8.0, ActualWidth - barWidth - 8.0);
        double left = Math.Clamp(sxRight - barWidth, 8.0, maxLeft);
        double top = syTop - barHeight - 8.0;

        // Avoid covering the top-center circular rotation handle (at rotCenterX, syTop - 22, hit radius ~14px)
        // when the bounding box is slim or positioned near the canvas edge!
        bool overlapsRotNode = left < (rotCenterX + 20.0) && (left + barWidth) > (rotCenterX - 20.0);
        if (overlapsRotNode)
        {
            double aboveRotTop = syTop - 36.0 - barHeight - 6.0;
            if (aboveRotTop >= 6.0)
            {
                top = aboveRotTop;
                left = Math.Clamp(rotCenterX - (barWidth * 0.5), 8.0, maxLeft);
            }
            else
            {
                double belowBoxTop = syBottom + 12.0;
                double maxTop = Math.Max(6.0, ActualHeight - barHeight - 8.0);
                top = Math.Min(belowBoxTop, maxTop);
                left = Math.Clamp(rotCenterX - (barWidth * 0.5), 8.0, maxLeft);
            }
        }
        else if (top < 6.0)
        {
            double belowBoxTop = syBottom + 12.0;
            double maxTop = Math.Max(6.0, ActualHeight - barHeight - 8.0);
            top = belowBoxTop <= maxTop ? belowBoxTop : 6.0;
        }

        Canvas.SetLeft(_floatingSelectionBar, left);
        Canvas.SetTop(_floatingSelectionBar, top);
    }

    private static UIElement CreateFloatingBarIcon(string pathData, Color strokeColor, bool filled = false)
    {
        var brush = new SolidColorBrush(strokeColor);
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = brush,
            StrokeThickness = filled ? 0.6 : 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = filled ? brush : Brushes.Transparent,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        return path;
    }

    public void DuplicateSelection()
    {
        if (!HasSelection) return;

        var bundle = new CanvasClipboardBundle
        {
            Strokes = _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList(),
            TextNotes = _document.TextNotes.Where(n => _selectedTextNoteIds.Contains(n.Id)).ToList(),
            Images = _document.Images.Where(i => _selectedImageIds.Contains(i.Id)).ToList(),
            Equations = _document.Equations.Where(e => _selectedEquationIds.Contains(e.Id)).ToList(),
            Links = _document.Links.Where(l => _selectedLinkIds.Contains(l.Id)).ToList()
        };

        string json = JsonSerializer.Serialize(bundle);
        var clone = JsonSerializer.Deserialize<CanvasClipboardBundle>(json);
        if (clone == null) return;

        const double shift = 24.0;
        foreach (var s in clone.Strokes)
        {
            s.Id = Guid.NewGuid().ToString("N");
            for (int i = 0; i < s.Points.Count; i++)
            {
                s.Points[i] = new InkPoint(Math.Max(0, s.Points[i].X + shift), Math.Max(0, s.Points[i].Y + shift), s.Points[i].Pressure);
            }
            if (s.SubPaths != null)
            {
                foreach (var sp in s.SubPaths)
                {
                    for (int i = 0; i < sp.Count; i++)
                    {
                        sp[i] = new InkPoint(Math.Max(0, sp[i].X + shift), Math.Max(0, sp[i].Y + shift), sp[i].Pressure);
                    }
                }
            }
            s.RecalculateBounds();
        }
        foreach (var n in clone.TextNotes) { n.Id = Guid.NewGuid().ToString("N"); n.X = Math.Max(0, n.X + shift); n.Y = Math.Max(0, n.Y + shift); }
        foreach (var i in clone.Images) { i.Id = Guid.NewGuid().ToString("N"); i.X = Math.Max(0, i.X + shift); i.Y = Math.Max(0, i.Y + shift); }
        foreach (var e in clone.Equations) { e.Id = Guid.NewGuid().ToString("N"); e.X = Math.Max(0, e.X + shift); e.Y = Math.Max(0, e.Y + shift); }
        foreach (var l in clone.Links) { l.Id = Guid.NewGuid().ToString("N"); l.X = Math.Max(0, l.X + shift); l.Y = Math.Max(0, l.Y + shift); }

        _history.Execute(new PasteItemsAction(_document, clone.Strokes, clone.TextNotes, clone.Images, clone.Equations, clone.Links));
        ClearSelection();
        foreach (var s in clone.Strokes) _selectedStrokeIds.Add(s.Id);
        foreach (var n in clone.TextNotes) _selectedTextNoteIds.Add(n.Id);
        foreach (var i in clone.Images) _selectedImageIds.Add(i.Id);
        foreach (var e in clone.Equations) _selectedEquationIds.Add(e.Id);
        foreach (var l in clone.Links) _selectedLinkIds.Add(l.Id);
        UpdateFloatingDeleteButton();
        UpdateNavigationChrome();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public event Action<IReadOnlyList<InkStroke>>? RequestBeautifyHandwriting;
    public event Action<InkStroke>? FreehandPenStrokeCompleted;

    public void BeautifySelectedHandwriting()
    {
        var targets = _document.Strokes
            .Where(s => _selectedStrokeIds.Contains(s.Id) && s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 1)
            .ToList();
        if (targets.Count == 0) return;

        if (RequestBeautifyHandwriting != null)
        {
            RequestBeautifyHandwriting.Invoke(targets);
            return;
        }

        var changes = HandwritingBeautifier.BeautifyStrokes(targets);
        if (changes.Count == 0) return;

        _history.Execute(new BeautifyStrokesAction(
            changes.Select(c => (c.Stroke, c.OldPoints, c.NewPoints)).ToList()));
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void ApplyLiveBeautifyPreview(
        IReadOnlyList<InkStroke> originalRemoved,
        IReadOnlyList<InkStroke> previewAdded,
        IReadOnlyList<(InkStroke Stroke, List<InkPoint> Points)> inPlacePreview)
    {
        foreach (var s in originalRemoved) _document.Strokes.Remove(s);
        foreach (var s in previewAdded)
        {
            if (!_document.Strokes.Contains(s)) _document.Strokes.Add(s);
        }
        foreach (var (s, pts) in inPlacePreview)
        {
            s.Points = [.. pts];
            s.RecalculateBounds();
        }
        InvalidateCanvas();
    }

    public void CommitBeautifyResult(HandwritingBeautifier.BeautifyResult result)
    {
        if (!result.HasAnyChange) return;

        _history.Execute(new ReplaceBeautifiedStrokesAction(
            _document,
            result.StrokesToRemove,
            result.StrokesToAdd,
            result.InPlaceChanges.Select(c => (c.Stroke, c.OldPoints, c.NewPoints)).ToList()));

        foreach (var r in result.StrokesToRemove) _selectedStrokeIds.Remove(r.Id);
        foreach (var a in result.StrokesToAdd) _selectedStrokeIds.Add(a.Id);

        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void ApplyAutoBeautifyResult(HandwritingBeautifier.BeautifyResult result)
    {
        if (!result.HasAnyChange) return;

        _history.Execute(new ReplaceBeautifiedStrokesAction(
            _document,
            result.StrokesToRemove,
            result.StrokesToAdd,
            result.InPlaceChanges.Select(c => (c.Stroke, c.OldPoints, c.NewPoints)).ToList()));

        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void RecolorSelectedShapeFill(uint fillArgb)
    {
        var changes = new List<(InkStroke Stroke, uint OldFillArgb, uint NewFillArgb)>();
        foreach (var s in _document.Strokes)
        {
            if (_selectedStrokeIds.Contains(s.Id) && s.IsClosedShape && s.FillColorArgb != fillArgb)
            {
                changes.Add((s, s.FillColorArgb, fillArgb));
            }
        }

        if (changes.Count == 0) return;

        _history.Execute(new RecolorShapeFillAction(changes));
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    private uint GetPrimarySelectedShapeFillArgb()
    {
        foreach (var s in _document.Strokes)
        {
            if (_selectedStrokeIds.Contains(s.Id) && s.IsClosedShape)
            {
                return s.FillColorArgb;
            }
        }
        return 0x00000000;
    }

    private bool TryShowSelectionOrShapeContextMenu(Point screenPos)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenPos.X, screenPos.Y);
        var selBounds = ComputeSelectionBoundsWorld();
        bool insideCurrentSelection = selBounds is { IsEmpty: false } sb &&
                                      sb.Expand(8.0 / Math.Max(0.25, _camera.Zoom)).Contains(wx, wy);

        if (!insideCurrentSelection)
        {
            var hitStroke = FindStrokeAt(wx, wy);
            var hitNote = hitStroke == null ? FindTextNoteAt(wx, wy) : null;
            var hitEq = (hitStroke == null && hitNote == null) ? FindEquationAt(wx, wy) : null;
            var hitLink = (hitStroke == null && hitNote == null && hitEq == null) ? FindLinkAt(wx, wy) : null;
            var hitImg = (hitStroke == null && hitNote == null && hitEq == null && hitLink == null) ? FindImageAt(wx, wy) : null;

            if (hitStroke == null && hitNote == null && hitEq == null && hitLink == null && hitImg == null)
            {
                var hitPdf = FindPdfPlacementAt(wx, wy);

                // Empty canvas / PDF right-click menu: Paste, Copy Link to This Position, and Remove PDF if over a PDF
                var emptyCtx = new ContextMenu();
                if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style dmStyle) emptyCtx.Style = dmStyle;
                var iStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;
                var miPaste = new MenuItem { Header = "Paste  (Ctrl+V)", Style = iStyle };
                miPaste.Click += (_, _) => PasteRequested?.Invoke();
                emptyCtx.Items.Add(miPaste);
                emptyCtx.Items.Add(new Separator());
                var miCopyPosLink = new MenuItem { Header = "Copy Link to This Position", Style = iStyle };
                double capWx = Math.Max(0, wx), capWy = Math.Max(0, wy);
                miCopyPosLink.Click += (_, _) => CopyLinkToPositionRequested?.Invoke(capWx, capWy);
                emptyCtx.Items.Add(miCopyPosLink);

                if (hitPdf != null)
                {
                    emptyCtx.Items.Add(new Separator());
                    string pdfLabel = string.IsNullOrWhiteSpace(hitPdf.DisplayName) ? "PDF" : hitPdf.DisplayName;
                    var miRemovePdf = new MenuItem { Header = $"🗑 Remove PDF \"{pdfLabel}\"", Style = iStyle };
                    miRemovePdf.Click += (_, _) => RemovePdfPlacement(hitPdf);
                    emptyCtx.Items.Add(miRemovePdf);
                }

                emptyCtx.PlacementTarget = this;
                AppLocalization.TranslateVisualTree(emptyCtx);
                emptyCtx.IsOpen = true;
                return true;
            }

            _selectedStrokeIds.Clear();
            _selectedTextNoteIds.Clear();
            _selectedImageIds.Clear();
            _selectedEquationIds.Clear();
            _selectedLinkIds.Clear();
            if (hitStroke != null) _selectedStrokeIds.Add(hitStroke.Id);
            else if (hitNote != null) _selectedTextNoteIds.Add(hitNote.Id);
            else if (hitEq != null) _selectedEquationIds.Add(hitEq.Id);
            else if (hitLink != null) _selectedLinkIds.Add(hitLink.Id);
            else if (hitImg != null) _selectedImageIds.Add(hitImg.Id);
            UpdateFloatingDeleteButton();
            SelectionChanged?.Invoke();
            InvalidateCanvas();
        }

        if (!HasSelection) return false;

        bool hasClosedShape = HasSelectedClosedShape;
        bool hasNonEmptyFill = _document.Strokes.Any(s =>
            _selectedStrokeIds.Contains(s.Id) && s.IsClosedShape && (s.FillColorArgb >> 24) > 0);
        bool hasTextNotes = _selectedTextNoteIds.Count > 0;
        bool hasEquations = _selectedEquationIds.Count > 0;
        bool hasBoxItems = hasTextNotes || hasEquations;
        bool hasTextBg = (hasTextNotes && _document.TextNotes.Any(n =>
            _selectedTextNoteIds.Contains(n.Id) && (n.BackgroundColorArgb >> 24) > 0)) ||
            (hasEquations && _document.Equations.Any(e =>
            _selectedEquationIds.Contains(e.Id) && (e.BackgroundColorArgb >> 24) > 0));
        bool hasTextBorder = (hasTextNotes && _document.TextNotes.Any(n =>
            _selectedTextNoteIds.Contains(n.Id) && (n.BorderColorArgb >> 24) > 0)) ||
            (hasEquations && _document.Equations.Any(e =>
            _selectedEquationIds.Contains(e.Id) && (e.BorderColorArgb >> 24) > 0));

        var ctx = new ContextMenu();
        if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style darkMenuStyle)
        {
            ctx.Style = darkMenuStyle;
        }
        var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;

        if (hasClosedShape)
        {
            var miFill = new MenuItem { Header = "Fill Colour...", Style = itemStyle };
            miFill.Click += (_, _) =>
            {
                UIElement anchor = _floatingFillButton.Visibility == Visibility.Visible
                    ? _floatingFillButton
                    : _floatingSelectionBar;
                RequestShapeFillColorPicker?.Invoke(anchor, GetPrimarySelectedShapeFillArgb());
            };
            ctx.Items.Add(miFill);

            if (hasNonEmptyFill)
            {
                var miNoFill = new MenuItem { Header = "Remove Fill (No Colour)", Style = itemStyle };
                miNoFill.Click += (_, _) => RecolorSelectedShapeFill(0x00000000);
                ctx.Items.Add(miNoFill);
            }
        }

        if (hasBoxItems)
        {
            var miBoxBg = new MenuItem { Header = "Box Background Colour...", Style = itemStyle };
            miBoxBg.Click += (_, _) =>
                RequestTextNoteBoxBackgroundPicker?.Invoke(_floatingSelectionBar, GetPrimarySelectedTextNoteBoxBackgroundArgb());
            ctx.Items.Add(miBoxBg);

            if (hasTextBg)
            {
                var miRemoveBg = new MenuItem { Header = "Remove Box Background", Style = itemStyle };
                miRemoveBg.Click += (_, _) => RecolorSelectedTextNoteBox(0x00000000, null);
                ctx.Items.Add(miRemoveBg);
            }

            var miBoxBorder = new MenuItem { Header = "Box Border Colour...", Style = itemStyle };
            miBoxBorder.Click += (_, _) =>
                RequestTextNoteBoxBorderPicker?.Invoke(_floatingSelectionBar, GetPrimarySelectedTextNoteBoxBorderArgb());
            ctx.Items.Add(miBoxBorder);

            if (hasTextBorder)
            {
                var miRemoveBorder = new MenuItem { Header = "Remove Box Border", Style = itemStyle };
                miRemoveBorder.Click += (_, _) => RecolorSelectedTextNoteBox(null, 0x00000000);
                ctx.Items.Add(miRemoveBorder);
            }
        }

        if (HasSelectedStrokes || hasBoxItems)
        {
            var miOutline = new MenuItem
            {
                Header = HasSelectedStrokes
                    ? (hasClosedShape ? "Outline & Style..." : "Colour & Style...")
                    : "Text Colour...",
                Style = itemStyle
            };
            miOutline.Click += (_, _) =>
            {
                RequestSelectionColorPicker?.Invoke(_floatingColorButton, GetPrimarySelectedColorArgb());
            };
            ctx.Items.Add(miOutline);
            ctx.Items.Add(new Separator());
        }

        var miCopy = new MenuItem { Header = "Copy  (Ctrl+C)", Style = itemStyle };
        miCopy.Click += (_, _) => CopySelectionToClipboard();
        ctx.Items.Add(miCopy);

        var miDuplicate = new MenuItem { Header = "Duplicate  (Ctrl+D)", Style = itemStyle };
        miDuplicate.Click += (_, _) => DuplicateSelection();
        ctx.Items.Add(miDuplicate);

        var miCut = new MenuItem { Header = "Cut  (Ctrl+X)", Style = itemStyle };
        miCut.Click += (_, _) => CutSelectionToClipboard();
        ctx.Items.Add(miCut);

        // Date/Time Stamp update action
        var selectedDateTimeNotes = _document.TextNotes
            .Where(n => _selectedTextNoteIds.Contains(n.Id) && n.IsDateTimeStamp)
            .ToList();
        if (selectedDateTimeNotes.Count > 0)
        {
            ctx.Items.Add(new Separator());
            if (selectedDateTimeNotes.Count == 1)
            {
                var targetDt = selectedDateTimeNotes[0];
                var miChangeFmt = new MenuItem { Header = "🕒 Change Date/Time Format...", Style = itemStyle };
                miChangeFmt.Click += (_, _) => EditDateTimeFormatRequested?.Invoke(targetDt);
                ctx.Items.Add(miChangeFmt);
            }

            var miUpdateTime = new MenuItem { Header = "↻ Update to Current Date/Time", Style = itemStyle };
            miUpdateTime.Click += (_, _) => UpdateDateTimeNotesToNow(selectedDateTimeNotes);
            ctx.Items.Add(miUpdateTime);

            bool anyLive = selectedDateTimeNotes.Any(n => n.AutoUpdateDateTime);
            var miToggleLive = new MenuItem
            {
                Header = anyLive ? "⏸ Stop Live Auto-Update" : "▶ Enable Live Auto-Update",
                Style = itemStyle
            };
            miToggleLive.Click += (_, _) => ToggleDateTimeLiveUpdate(selectedDateTimeNotes, !anyLive);
            ctx.Items.Add(miToggleLive);
        }

        // Graph labels edit / remove when a graph stroke is selected
        var selectedGraphStroke = _document.Strokes.FirstOrDefault(s =>
            _selectedStrokeIds.Contains(s.Id) &&
            s.ShapeKind is CanvasShapeKind.Graph1Quadrant or CanvasShapeKind.Graph4Quadrant or CanvasShapeKind.Graph3D);
        if (selectedGraphStroke != null)
        {
            ctx.Items.Add(new Separator());
            var miEditGraph = new MenuItem { Header = "📊 Edit Graph Labels...", Style = itemStyle };
            miEditGraph.Click += (_, _) => EditGraphLabelsRequested?.Invoke(selectedGraphStroke);
            ctx.Items.Add(miEditGraph);

            if (!string.IsNullOrWhiteSpace(selectedGraphStroke.GraphGroupId))
            {
                var miRemoveGraph = new MenuItem { Header = "🗑 Remove Graph Labels", Style = itemStyle };
                miRemoveGraph.Click += (_, _) => RemoveGraphLabels(selectedGraphStroke);
                ctx.Items.Add(miRemoveGraph);
            }
        }

        // Save selected strokes as reusable stamp
        if (_selectedStrokeIds.Count > 0)
        {
            ctx.Items.Add(new Separator());
            var miSaveStamp = new MenuItem { Header = "🏷 Save as Stamp...", Style = itemStyle };
            miSaveStamp.Click += (_, _) =>
            {
                var strokes = _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList();
                if (strokes.Count > 0)
                {
                    SaveSelectedStrokesAsStampRequested?.Invoke(strokes);
                }
            };
            ctx.Items.Add(miSaveStamp);
        }

        // Crop & OCR actions for a selected image
        if (_selectedImageIds.Count == 1)
        {
            var imgTarget = _document.Images.FirstOrDefault(im => _selectedImageIds.Contains(im.Id));
            if (imgTarget != null)
            {
                ctx.Items.Add(new Separator());
                var miCrop = new MenuItem { Header = "✂ Crop Image...", Style = itemStyle };
                miCrop.Click += (_, _) => CropImageRequested?.Invoke(imgTarget);
                ctx.Items.Add(miCrop);

                var miOcr = new MenuItem { Header = "🔍 Copy Text from Image (OCR)", Style = itemStyle };
                miOcr.Click += (_, _) => CopyImageOcrTextRequested?.Invoke(imgTarget);
                ctx.Items.Add(miOcr);
            }
        }

        if (BetterNotes.App.Services.GitHubUpdateService.EnableBeautifyHandwritingFeature && HasSelectedFreehandStrokes)
        {
            ctx.Items.Add(new Separator());
            var miBeautify = new MenuItem { Header = "✨ Beautify Handwriting", Style = itemStyle };
            miBeautify.Click += (_, _) => BeautifySelectedHandwriting();
            ctx.Items.Add(miBeautify);
        }

        ctx.Items.Add(new Separator());

        var miDelete = new MenuItem { Header = "Delete", Style = itemStyle };
        miDelete.Click += (_, _) => DeleteSelection();
        if (_selectedEquationIds.Count == 1)
        {
            var eqTarget = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
            if (eqTarget != null)
            {
                var miEditEq = new MenuItem { Header = "Edit Equation...", Style = itemStyle };
                miEditEq.Click += (_, _) => EditEquationRequested?.Invoke(eqTarget);
                ctx.Items.Add(miEditEq);
            }
        }
        if (_selectedLinkIds.Count == 1)
        {
            var lnkTarget = _document.Links.FirstOrDefault(l => _selectedLinkIds.Contains(l.Id));
            if (lnkTarget != null)
            {
                var miOpenLink = new MenuItem { Header = "Open Link", Style = itemStyle };
                miOpenLink.Click += (_, _) => LinkActivated?.Invoke(lnkTarget);
                ctx.Items.Add(miOpenLink);

                var miEditLink = new MenuItem { Header = "Edit Link...", Style = itemStyle };
                miEditLink.Click += (_, _) => EditLinkRequested?.Invoke(lnkTarget);
                ctx.Items.Add(miEditLink);
            }
        }
        ctx.Items.Add(miDelete);

        ctx.PlacementTarget = this;
        AppLocalization.TranslateVisualTree(ctx);
        ctx.IsOpen = true;
        return true;
    }

    public void RefreshLocalization()
    {
        AppLocalization.TranslateVisualTree(this);
        _layerPanel.Refresh();
    }

    // ==================== INTERACTIVE GEOMETRIC SHAPE DRAWING ====================

    private double GetEffectiveGridSpacing()
    {
        if (_document.Background != PaperBackground.Blank && _document.BackgroundSpacing > 4.0)
        {
            return _document.BackgroundSpacing;
        }
        return 24.0;
    }

    private void StartShapeDrag(double screenX, double screenY, bool isDoubleClick = false)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        if (SnapShapeToGrid)
        {
            (wx, wy) = ShapeGeometryBuilder.SnapPointToGrid(wx, wy, GetEffectiveGridSpacing());
        }

        if (ActiveShapeKind == CanvasShapeKind.Polygon)
        {
            HandlePolygonClick(screenX, screenY, wx, wy, isDoubleClick);
            return;
        }

        CancelPolygonBuild();

        _activeShapeToolKind = ShapeInkToolKind;
        _activeShapeColorArgb = _activeShapeToolKind == InkToolKind.Highlighter ? HighlighterColorArgb : PenColorArgb;
        _activeShapeWidth = _activeShapeToolKind == InkToolKind.Highlighter ? HighlighterWidth : PenWidth;
        _activeShapeLineStyle = ActiveLineStyle;

        _isDrawingShape = true;
        _shapeStartWorld = (wx, wy);
        _shapeEndWorld = (wx, wy);

        if (ActiveShapeKind == CanvasShapeKind.ClosedLoop)
        {
            _freeformLoopPointsWorld.Clear();
            _freeformLoopPointsWorld.Add(new InkPoint(wx, wy, 0.5f));
            RenderFreeformLoopPreview();
        }
    }

    private void HandlePolygonClick(double screenX, double screenY, double wx, double wy, bool isDoubleClick)
    {
        if (!_isBuildingPolygon)
        {
            _activeShapeToolKind = ShapeInkToolKind;
            _activeShapeColorArgb = _activeShapeToolKind == InkToolKind.Highlighter ? HighlighterColorArgb : PenColorArgb;
            _activeShapeWidth = _activeShapeToolKind == InkToolKind.Highlighter ? HighlighterWidth : PenWidth;
            _activeShapeLineStyle = ActiveLineStyle;

            _polygonVerticesWorld.Clear();
            _polygonVerticesWorld.Add(new InkPoint(wx, wy, 0.5f));
            _isBuildingPolygon = true;
            _polygonHoverScreenPt = new Point(screenX, screenY);
            RenderPolygonPreview();
            return;
        }

        // Check if clicking near the first vertex to snap-close the polygon
        if (_polygonVerticesWorld.Count >= 3)
        {
            var (sx0, sy0) = _camera.WorldToScreen(_polygonVerticesWorld[0].X, _polygonVerticesWorld[0].Y);
            if (double.Hypot(screenX - sx0, screenY - sy0) <= 15.0)
            {
                CompleteCustomPolygon();
                return;
            }
        }

        double minWorldStep = 3.0 / Math.Max(0.25, _camera.Zoom);
        var last = _polygonVerticesWorld[^1];
        if (double.Hypot(wx - last.X, wy - last.Y) >= minWorldStep)
        {
            _polygonVerticesWorld.Add(new InkPoint(wx, wy, 0.5f));
        }

        if (isDoubleClick && _polygonVerticesWorld.Count >= 3)
        {
            CompleteCustomPolygon();
            return;
        }

        _polygonHoverScreenPt = new Point(screenX, screenY);
        RenderPolygonPreview();
    }

    private void RenderPolygonPreview()
    {
        if (!_isBuildingPolygon || _polygonVerticesWorld.Count == 0) return;

        var screenPts = new List<Point>(_polygonVerticesWorld.Count);
        for (int i = 0; i < _polygonVerticesWorld.Count; i++)
        {
            var (sx, sy) = _camera.WorldToScreen(_polygonVerticesWorld[i].X, _polygonVerticesWorld[i].Y);
            screenPts.Add(new Point(sx, sy));
        }

        var hoverPt = _polygonHoverScreenPt;
        if (SnapShapeToGrid)
        {
            var (hwx, hwy) = _camera.ScreenToWorld(hoverPt.X, hoverPt.Y);
            (hwx, hwy) = ShapeGeometryBuilder.SnapPointToGrid(hwx, hwy, GetEffectiveGridSpacing());
            var (hsx, hsy) = _camera.WorldToScreen(hwx, hwy);
            hoverPt = new Point(hsx, hsy);
        }

        bool nearStart = screenPts.Count >= 3 &&
                         double.Hypot(hoverPt.X - screenPts[0].X, hoverPt.Y - screenPts[0].Y) <= 15.0;
        if (nearStart)
        {
            hoverPt = screenPts[0];
        }

        _liveInkOverlay.UpdateShapePreview(
            screenPts,
            subScreenPaths: null,
            isClosed: false,
            _activeShapeColorArgb,
            _activeShapeWidth,
            _camera.Zoom,
            _activeShapeToolKind,
            _activeShapeLineStyle,
            rubberBandEndPt: hoverPt,
            showClosingGuide: screenPts.Count >= 2 && !nearStart,
            startSnapMarker: screenPts[0],
            startMarkerHighlighted: nearStart);
    }

    private void CompleteCustomPolygon()
    {
        if (!_isBuildingPolygon) return;
        var verts = new List<InkPoint>(_polygonVerticesWorld);
        CancelPolygonBuild();

        if (verts.Count < 3) return;
        verts.Add(verts[0]); // Seal closed loop cleanly

        var polyStroke = new InkStroke
        {
            Tool = _activeShapeToolKind,
            LineStyle = _activeShapeLineStyle,
            ShapeKind = CanvasShapeKind.Polygon,
            ColorArgb = _activeShapeColorArgb,
            FillColorArgb = 0x00000000,
            BaseWidth = _activeShapeWidth,
            Points = verts,
            SubPaths = null
        };
        polyStroke.RecalculateBounds();

        _history.Execute(new AddStrokeAction(_document, polyStroke));
        UpdateScrollBars();
        DocumentModified?.Invoke();
        InvalidateCanvas();

        if (!LockShapeDrawingMode)
        {
            ShapePlacementCompleted?.Invoke();
        }
    }

    private void CancelPolygonBuild()
    {
        if (!_isBuildingPolygon && _polygonVerticesWorld.Count == 0) return;
        _isBuildingPolygon = false;
        _polygonVerticesWorld.Clear();
        _liveInkOverlay.ClearShapePreview();
    }

    private void RenderFreeformLoopPreview()
    {
        if (_freeformLoopPointsWorld.Count == 0) return;
        var screenPts = new List<Point>(_freeformLoopPointsWorld.Count);
        for (int i = 0; i < _freeformLoopPointsWorld.Count; i++)
        {
            var (sx, sy) = _camera.WorldToScreen(_freeformLoopPointsWorld[i].X, _freeformLoopPointsWorld[i].Y);
            screenPts.Add(new Point(sx, sy));
        }

        _liveInkOverlay.UpdateShapePreview(
            screenPts,
            subScreenPaths: null,
            isClosed: false,
            _activeShapeColorArgb,
            _activeShapeWidth,
            _camera.Zoom,
            _activeShapeToolKind,
            _activeShapeLineStyle,
            showClosingGuide: screenPts.Count >= 2,
            startSnapMarker: screenPts[0],
            startMarkerHighlighted: false);
    }

    private void UpdateShapeDrag(double screenX, double screenY)
    {
        if (_isBuildingPolygon)
        {
            _polygonHoverScreenPt = new Point(screenX, screenY);
            RenderPolygonPreview();
            return;
        }

        if (!_isDrawingShape) return;

        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        if (SnapShapeToGrid && ActiveShapeKind != CanvasShapeKind.ClosedLoop)
        {
            (wx, wy) = ShapeGeometryBuilder.SnapPointToGrid(wx, wy, GetEffectiveGridSpacing());
        }
        _shapeEndWorld = (wx, wy);

        if (ActiveShapeKind == CanvasShapeKind.ClosedLoop)
        {
            double minStepSq = Math.Pow(2.0 / Math.Max(0.2, _camera.Zoom), 2);
            if (_freeformLoopPointsWorld.Count == 0)
            {
                _freeformLoopPointsWorld.Add(new InkPoint(wx, wy, 0.5f));
            }
            else
            {
                var last = _freeformLoopPointsWorld[^1];
                double dx = wx - last.X;
                double dy = wy - last.Y;
                if ((dx * dx) + (dy * dy) >= minStepSq)
                {
                    _freeformLoopPointsWorld.Add(new InkPoint(wx, wy, 0.5f));
                }
            }
            RenderFreeformLoopPreview();
            return;
        }

        bool constrain = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var built = ShapeGeometryBuilder.Build(
            ActiveShapeKind,
            _shapeStartWorld.X,
            _shapeStartWorld.Y,
            _shapeEndWorld.X,
            _shapeEndWorld.Y,
            constrain);

        var mainScreen = new List<Point>(built.MainPoints.Count);
        for (int i = 0; i < built.MainPoints.Count; i++)
        {
            var (sx, sy) = _camera.WorldToScreen(built.MainPoints[i].X, built.MainPoints[i].Y);
            mainScreen.Add(new Point(sx, sy));
        }

        List<List<Point>>? subScreen = null;
        if (built.SubPaths != null)
        {
            subScreen = new List<List<Point>>(built.SubPaths.Count);
            for (int s = 0; s < built.SubPaths.Count; s++)
            {
                var sp = built.SubPaths[s];
                var pts = new List<Point>(sp.Count);
                for (int i = 0; i < sp.Count; i++)
                {
                    var (sx, sy) = _camera.WorldToScreen(sp[i].X, sp[i].Y);
                    pts.Add(new Point(sx, sy));
                }
                subScreen.Add(pts);
            }
        }

        _liveInkOverlay.UpdateShapePreview(
            mainScreen,
            subScreen,
            ShapeGeometryBuilder.IsClosedShape(ActiveShapeKind),
            _activeShapeColorArgb,
            _activeShapeWidth,
            _camera.Zoom,
            _activeShapeToolKind,
            _activeShapeLineStyle);
    }

    private void FinishShapeDrag()
    {
        // Multi-click custom polygon stays open across clicks until closed
        if (_isBuildingPolygon)
        {
            return;
        }

        _liveInkOverlay.ClearShapePreview();
        if (!_isDrawingShape) return;
        _isDrawingShape = false;

        if (ActiveShapeKind == CanvasShapeKind.ClosedLoop)
        {
            var rawLoop = new List<InkPoint>(_freeformLoopPointsWorld);
            _freeformLoopPointsWorld.Clear();
            if (rawLoop.Count < 4) return;

            double minX = rawLoop.Min(p => p.X), maxX = rawLoop.Max(p => p.X);
            double minY = rawLoop.Min(p => p.Y), maxY = rawLoop.Max(p => p.Y);
            if (double.Hypot(maxX - minX, maxY - minY) < 8.0 / Math.Max(0.25, _camera.Zoom))
            {
                return;
            }

            var smoothed = StrokeGeometry.SmoothStrokePoints(rawLoop);
            smoothed.Add(smoothed[0]); // Seal closed loop cleanly

            var loopStroke = new InkStroke
            {
                Tool = _activeShapeToolKind,
                LineStyle = _activeShapeLineStyle,
                ShapeKind = CanvasShapeKind.ClosedLoop,
                LayerId = GetActiveLayerIdForNewItem(),
                ColorArgb = _activeShapeColorArgb,
                FillColorArgb = 0x00000000,
                BaseWidth = _activeShapeWidth,
                Points = smoothed,
                SubPaths = null
            };
            loopStroke.RecalculateBounds();

            _history.Execute(new AddStrokeAction(_document, loopStroke));
            UpdateScrollBars();
            DocumentModified?.Invoke();
            InvalidateCanvas();

            if (!LockShapeDrawingMode)
            {
                ShapePlacementCompleted?.Invoke();
            }
            return;
        }

        double dist = double.Hypot(_shapeEndWorld.X - _shapeStartWorld.X, _shapeEndWorld.Y - _shapeStartWorld.Y);
        double minWorldDrag = 4.0 / Math.Max(0.25, _camera.Zoom);
        if (dist < minWorldDrag)
        {
            return;
        }

        bool constrain = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var built = ShapeGeometryBuilder.Build(
            ActiveShapeKind,
            _shapeStartWorld.X,
            _shapeStartWorld.Y,
            _shapeEndWorld.X,
            _shapeEndWorld.Y,
            constrain);

        var shapeStroke = new InkStroke
        {
            Tool = _activeShapeToolKind,
            LineStyle = _activeShapeLineStyle,
            ShapeKind = ActiveShapeKind,
            LayerId = GetActiveLayerIdForNewItem(),
            ColorArgb = _activeShapeColorArgb,
            FillColorArgb = 0x00000000, // Default: transparent / no fill
            BaseWidth = _activeShapeWidth,
            Points = built.MainPoints,
            SubPaths = built.SubPaths
        };
        shapeStroke.RecalculateBounds();

        _history.Execute(new AddStrokeAction(_document, shapeStroke));
        UpdateScrollBars();
        DocumentModified?.Invoke();
        InvalidateCanvas();

        if (ActiveShapeKind is CanvasShapeKind.Graph1Quadrant or CanvasShapeKind.Graph4Quadrant or CanvasShapeKind.Graph3D)
        {
            var capturedKind = ActiveShapeKind;
            var capturedStroke = shapeStroke;
            Dispatcher.BeginInvoke(() => GraphShapeInserted?.Invoke(capturedKind, capturedStroke));
        }

        if (!LockShapeDrawingMode)
        {
            ShapePlacementCompleted?.Invoke();
        }
    }

    // ==================== PAGE LAYOUT, COLLAPSIBLE PDF, INSERT SPACE, STAMPS & GRAPH LABELS ====================

    public void SetPageLayout(PageLayoutMode layout)
    {
        if (_document.PageLayout == layout) return;
        string before = JsonSerializer.Serialize(_document);
        _document.PageLayout = layout;
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Change page layout", before, after));
        UpdateScrollBars();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    private (SavedStamp Stamp, double WorldX, double WorldY)? BuildStampGhost()
    {
        if (_placingStamp != null && _placingStampWorld is { } pt)
        {
            return (_placingStamp, pt.X, pt.Y);
        }
        return null;
    }

    public void BeginStampPlacement(SavedStamp stamp)
    {
        CommitActiveTextEdit();
        ClearSelection();
        _placingStamp = stamp;
        var (cx, cy) = _camera.ScreenToWorld(Math.Max(100, ActualWidth * 0.5), Math.Max(100, ActualHeight * 0.5));
        _placingStampWorld = (cx, cy);
        SetCanvasCursor(Cursors.Cross);
        Focus();
        InvalidateCanvas();
    }

    public void CancelStampPlacement()
    {
        if (_placingStamp == null) return;
        _placingStamp = null;
        _placingStampWorld = null;
        SetCanvasCursor(Cursors.Arrow);
        InvalidateCanvas();
    }

    public IReadOnlyList<InkStroke> GetSelectedStrokes()
    {
        if (_selectedStrokeIds.Count == 0) return [];
        return _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList();
    }

    private void ExpandSelectionForGraphGroups()
    {
        if (_selectedStrokeIds.Count == 0 && _selectedTextNoteIds.Count == 0) return;

        HashSet<string>? groupIds = null;
        foreach (var s in _document.Strokes)
        {
            if (_selectedStrokeIds.Contains(s.Id) && !string.IsNullOrWhiteSpace(s.GraphGroupId))
            {
                (groupIds ??= []).Add(s.GraphGroupId);
            }
        }
        foreach (var n in _document.TextNotes)
        {
            if (_selectedTextNoteIds.Contains(n.Id) && !string.IsNullOrWhiteSpace(n.GraphGroupId))
            {
                (groupIds ??= []).Add(n.GraphGroupId);
            }
        }

        if (groupIds == null) return;

        foreach (var s in _document.Strokes)
        {
            if (!string.IsNullOrWhiteSpace(s.GraphGroupId) && groupIds.Contains(s.GraphGroupId))
            {
                _selectedStrokeIds.Add(s.Id);
            }
        }
        foreach (var n in _document.TextNotes)
        {
            if (!string.IsNullOrWhiteSpace(n.GraphGroupId) && groupIds.Contains(n.GraphGroupId))
            {
                _selectedTextNoteIds.Add(n.Id);
            }
        }
    }

    private void TickLiveDateTimeStamps()
    {
        if (_document.TextNotes.Count == 0) return;
        bool anyChanged = false;
        var now = DateTime.Now;
        foreach (var n in _document.TextNotes)
        {
            if (!n.IsDateTimeStamp || !n.AutoUpdateDateTime) continue;
            if (_editingTextNote != null && _editingTextNote.Id == n.Id) continue;
            string fmt = string.IsNullOrWhiteSpace(n.DateTimeFormat) ? "g" : n.DateTimeFormat;
            string next = now.ToString(fmt, AppLocalization.CurrentCulture);
            if (!string.Equals(n.Text, next, StringComparison.Ordinal))
            {
                n.SetPlainTextPreservingStyle(next);
                anyChanged = true;
            }
        }
        if (anyChanged)
        {
            InvalidateCanvas();
        }
    }

    private void ToggleDateTimeLiveUpdate(List<TextNote> notes, bool enableLive)
    {
        if (notes.Count == 0) return;
        string before = JsonSerializer.Serialize(_document);
        foreach (var n in notes)
        {
            n.AutoUpdateDateTime = enableLive;
            if (enableLive)
            {
                string fmt = string.IsNullOrWhiteSpace(n.DateTimeFormat) ? "g" : n.DateTimeFormat;
                n.SetPlainTextPreservingStyle(DateTime.Now.ToString(fmt, AppLocalization.CurrentCulture));
            }
        }
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Toggle Live Date/Time", before, after));
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    public void ReplaceGraphLabelsAndTicks(InkStroke graphStroke, IReadOnlyList<TextNote> newNotes, IReadOnlyList<InkStroke> newTicks)
    {
        string before = JsonSerializer.Serialize(_document);
        if (!string.IsNullOrWhiteSpace(graphStroke.GraphGroupId))
        {
            string gid = graphStroke.GraphGroupId;
            _document.TextNotes.RemoveAll(n => string.Equals(n.GraphGroupId, gid, StringComparison.Ordinal));
            _document.Strokes.RemoveAll(s => s.Id != graphStroke.Id && string.Equals(s.GraphGroupId, gid, StringComparison.Ordinal));
        }
        foreach (var s in newTicks) { s.LayerId = graphStroke.LayerId ?? GetActiveLayerIdForNewItem(); _document.Strokes.Add(s); }
        foreach (var n in newNotes) { n.LayerId = graphStroke.LayerId ?? GetActiveLayerIdForNewItem(); _document.TextNotes.Add(n); }
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Edit Graph Labels", before, after));
        ClearSelection();
        _selectedStrokeIds.Add(graphStroke.Id);
        UpdateFloatingDeleteButton();
        UpdateScrollBars();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    public void RemoveGraphLabels(InkStroke graphStroke)
    {
        if (string.IsNullOrWhiteSpace(graphStroke.GraphGroupId)) return;
        string gid = graphStroke.GraphGroupId;
        string before = JsonSerializer.Serialize(_document);
        _document.TextNotes.RemoveAll(n => string.Equals(n.GraphGroupId, gid, StringComparison.Ordinal));
        _document.Strokes.RemoveAll(s => s.Id != graphStroke.Id && string.Equals(s.GraphGroupId, gid, StringComparison.Ordinal));
        graphStroke.GraphGroupId = null;
        graphStroke.GraphLabelsJson = null;
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Remove Graph Labels", before, after));
        ClearSelection();
        _selectedStrokeIds.Add(graphStroke.Id);
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    private CanvasRenderer.InsertSpaceOverlay? BuildInsertSpaceOverlay()
    {
        if (_insertSpaceDragging)
        {
            return new CanvasRenderer.InsertSpaceOverlay(
                _insertSpaceAnchorWorldY,
                IsDragging: true,
                _insertSpaceCurrentDeltaY,
                _insertSpaceAllowSplit,
                _insertSpaceSnappedBetweenPdf);
        }

        if (CurrentTool == CanvasTool.InsertSpace && _insertSpaceHoverWorldY.HasValue)
        {
            bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var res = CanvasInsertSpaceService.ResolveInsertY(_document, _insertSpaceHoverWorldY.Value, shiftHeld);
            return new CanvasRenderer.InsertSpaceOverlay(
                res.EffectiveY,
                IsDragging: false,
                DeltaY: 0,
                res.WillSplitPdf,
                res.SnappedBetweenPdfPages);
        }

        return null;
    }

    private void UpdateInsertSpaceHover(double screenX, double screenY)
    {
        var (_, wy) = _camera.ScreenToWorld(screenX, screenY);
        _insertSpaceHoverWorldY = wy;
        InvalidateCanvas();
    }

    private void BeginInsertSpaceDrag(double screenX, double screenY)
    {
        var (_, wy) = _camera.ScreenToWorld(screenX, screenY);
        bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var res = CanvasInsertSpaceService.ResolveInsertY(_document, wy, shiftHeld);
        _insertSpaceDragging = true;
        _insertSpaceAnchorWorldY = res.EffectiveY;
        _insertSpaceCurrentDeltaY = 0;
        _insertSpaceAllowSplit = res.WillSplitPdf;
        _insertSpaceSnappedBetweenPdf = res.SnappedBetweenPdfPages;
        _insertSpaceHoverWorldY = res.EffectiveY;
        InvalidateCanvas();
    }

    private void UpdateInsertSpaceDrag(double screenX, double screenY)
    {
        if (!_insertSpaceDragging) return;
        var (_, wy) = _camera.ScreenToWorld(screenX, screenY);
        _insertSpaceCurrentDeltaY = wy - _insertSpaceAnchorWorldY;
        InvalidateCanvas();
    }

    public bool CancelActiveModesOnEscape()
    {
        if (_placingStamp != null)
        {
            CancelStampPlacement();
            return true;
        }
        if (_insertSpaceDragging || CurrentTool == CanvasTool.InsertSpace)
        {
            _insertSpaceDragging = false;
            _insertSpaceCurrentDeltaY = 0;
            _insertSpaceHoverWorldY = null;
            if (_mouseMode == PointerActiveMode.InsertSpace)
            {
                _mouseMode = PointerActiveMode.None;
                ReleaseMouseCapture();
            }
            if (_stylusMode == PointerActiveMode.InsertSpace)
            {
                _stylusMode = PointerActiveMode.None;
                ReleaseStylusCapture();
            }
            InsertSpaceCancelled?.Invoke();
            InvalidateCanvas();
            return true;
        }
        return false;
    }

    public void UpdateDateTimeNoteFormat(TextNote note, string format, bool autoUpdateLive)
    {
        string before = JsonSerializer.Serialize(_document);
        string fmt = string.IsNullOrWhiteSpace(format) ? "g" : format;
        note.DateTimeFormat = fmt;
        note.AutoUpdateDateTime = autoUpdateLive;
        note.SetPlainTextPreservingStyle(DateTime.Now.ToString(fmt, AppLocalization.CurrentCulture));
        note.Width = Math.Max(note.Width, note.Text.Length * 10 + 36);
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Change Date/Time Format", before, after));
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    private void FinishInsertSpaceDrag()
    {
        if (!_insertSpaceDragging) return;
        double anchorY = _insertSpaceAnchorWorldY;
        double deltaY = _insertSpaceCurrentDeltaY;
        bool allowSplit = _insertSpaceAllowSplit;
        _insertSpaceDragging = false;
        _insertSpaceCurrentDeltaY = 0;

        if (Math.Abs(deltaY) >= 4.0)
        {
            // When dragging UP (deltaY < 0), shift everything BELOW anchorY down by +absDelta AND
            // pan the camera down by absDelta*zoom so items above appear to move up seamlessly even when PDFs start at Y=0!
            bool draggedUp = deltaY < 0;
            double shiftDown = Math.Abs(deltaY);
            string before = JsonSerializer.Serialize(_document);
            if (CanvasInsertSpaceService.ApplyInsertSpace(_document, anchorY, shiftDown, allowSplit))
            {
                if (draggedUp)
                {
                    _camera.PanY -= shiftDown * _camera.Zoom;
                }
                string after = JsonSerializer.Serialize(_document);
                _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Insert Space", before, after));
                UpdateScrollBars();
                DocumentModified?.Invoke();
                HistoryChanged?.Invoke();
                CameraChanged?.Invoke();
            }
        }
        InvalidateCanvas();
    }

    public void InsertDateTimeStampAtViewportCenter(string? format = null, bool autoUpdateLive = false)
    {
        CommitActiveTextEdit();
        var (cx, cy) = _camera.ScreenToWorld(Math.Max(100, ActualWidth * 0.5), Math.Max(100, ActualHeight * 0.45));
        string fmt = string.IsNullOrWhiteSpace(format) ? "g" : format;
        string formatted = DateTime.Now.ToString(fmt, AppLocalization.CurrentCulture);
        var note = new TextNote
        {
            X = cx - 90,
            Y = cy - 16,
            Width = Math.Max(140, formatted.Length * 10 + 36),
            Height = 36,
            Text = formatted,
            FontSize = 15,
            ColorArgb = 0xFF334155u,
            BackgroundColorArgb = 0xFFF1F5F9u,
            BorderColorArgb = 0xFFCBD5E1u,
            BorderThickness = 1.0,
            IsDateTimeStamp = true,
            DateTimeFormat = fmt,
            AutoUpdateDateTime = autoUpdateLive,
            LayerId = GetActiveLayerIdForNewItem()
        };
        _history.Execute(new AddTextNoteAction(_document, note));
        ClearSelection();
        _selectedTextNoteIds.Add(note.Id);
        SelectionChanged?.Invoke();
        UpdateScrollBars();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    private void UpdateDateTimeNotesToNow(List<TextNote> notes)
    {
        if (notes.Count == 0) return;
        string before = JsonSerializer.Serialize(_document);
        foreach (var n in notes)
        {
            string fmt = string.IsNullOrWhiteSpace(n.DateTimeFormat) ? "g" : n.DateTimeFormat;
            n.SetPlainTextPreservingStyle(DateTime.Now.ToString(fmt, AppLocalization.CurrentCulture));
        }
        string after = JsonSerializer.Serialize(_document);
        _history.RecordAlreadyExecuted(new DocumentSnapshotUndoAction(_document, "Update Date/Time", before, after));
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    public void InsertSavedStampAtViewportCenter(SavedStamp stamp)
    {
        var (cx, cy) = _camera.ScreenToWorld(Math.Max(100, ActualWidth * 0.5), Math.Max(100, ActualHeight * 0.5));
        InsertSavedStampAt(stamp, cx, cy);
    }

    public void InsertSavedStampAt(SavedStamp stamp, double centerWorldX, double centerWorldY)
    {
        if (stamp.Strokes.Count == 0) return;
        CommitActiveTextEdit();
        double offsetX = centerWorldX - (stamp.Width * 0.5);
        double offsetY = centerWorldY - (stamp.Height * 0.5);

        string activeLayerId = GetActiveLayerIdForNewItem();
        var clones = new List<InkStroke>(stamp.Strokes.Count);
        foreach (var src in stamp.Strokes)
        {
            var copy = new InkStroke
            {
                Id = Guid.NewGuid().ToString("N"),
                Tool = src.Tool,
                LineStyle = src.LineStyle,
                ShapeKind = src.ShapeKind,
                LayerId = activeLayerId,
                ColorArgb = src.ColorArgb,
                FillColorArgb = src.FillColorArgb,
                BaseWidth = src.BaseWidth,
                Points = src.Points.Select(p => new InkPoint(p.X + offsetX, p.Y + offsetY, p.Pressure)).ToList(),
                SubPaths = src.SubPaths?.Select(sp => sp.Select(p => new InkPoint(p.X + offsetX, p.Y + offsetY, p.Pressure)).ToList()).ToList()
            };
            copy.RecalculateBounds();
            clones.Add(copy);
        }

        _history.Execute(new PasteItemsAction(_document, clones, [], [], [], []));
        ClearSelection();
        foreach (var c in clones) _selectedStrokeIds.Add(c.Id);
        SelectionChanged?.Invoke();
        UpdateScrollBars();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    public void AddGraphLabelsAndTicks(IReadOnlyList<TextNote> notes, IReadOnlyList<InkStroke> tickStrokes)
    {
        if (notes.Count == 0 && tickStrokes.Count == 0) return;
        _history.Execute(new PasteItemsAction(_document, tickStrokes, notes, [], [], []));
        UpdateScrollBars();
        DocumentModified?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateCanvas();
    }

    public void CancelShapeDrag()
    {
        _isDrawingShape = false;
        _isBuildingPolygon = false;
        _polygonVerticesWorld.Clear();
        _freeformLoopPointsWorld.Clear();
        _liveInkOverlay.ClearShapePreview();
    }

    // ==================== PDF TEXT SELECTION & SEARCH HIGHLIGHTS ====================

    private bool TryHitTestPdfPage(
        double worldX,
        double worldY,
        out PdfPlacement placement,
        out int pageIndex,
        out double normU,
        out double normV)
    {
        var probeRect = new WorldRect(worldX - 1, worldY - 1, worldX + 1, worldY + 1);
        foreach (var pdf in _document.PdfPlacements)
        {
            var (startIdx, endIdx) = pdf.GetVisiblePageRange(probeRect, overscanWorld: 4.0);
            if (startIdx < 0) continue;

            for (int i = startIdx; i <= endIdx; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                if (r.Contains(worldX, worldY) && r.Width > 0 && r.Height > 0)
                {
                    placement = pdf;
                    pageIndex = i;
                    normU = Math.Clamp((worldX - r.Left) / r.Width, 0.0, 1.0);
                    normV = Math.Clamp((worldY - r.Top) / r.Height, 0.0, 1.0);
                    return true;
                }
            }
        }

        placement = null!;
        pageIndex = -1;
        normU = 0;
        normV = 0;
        return false;
    }

    private void BeginPdfTextSelection(double screenX, double screenY, bool isDoubleClick)
    {
        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        if (!TryHitTestPdfPage(wx, wy, out var pdf, out int pageIdx, out double u, out double v))
        {
            // Fallback: check if user clicked/dragged inside an embedded image for OCR text selection
            var hitImg = _document.Images.LastOrDefault(im => im.Bounds.Contains(wx, wy));
            if (hitImg != null && !string.IsNullOrWhiteSpace(hitImg.EmbeddedAssetId))
            {
                var bytes = CanvasRenderer.EmbeddedImageBytesResolver?.Invoke(hitImg.EmbeddedAssetId);
                var ocr = ImageOcrService.Shared.RecognizeSync(hitImg.EmbeddedAssetId, bytes);
                if (ocr.Words.Count > 0)
                {
                    _pdfTextSelPlacement = null;
                    _pdfTextSelLayout = null;
                    _pdfTextSelPageIndex = -1;
                    _imageOcrSelTarget = hitImg;
                    _imageOcrSelResult = ocr;
                    _imageOcrDragStartWorld = (wx, wy);
                    _floatingPdfCopyButton.Content = AppLocalization.L("📋 Copy Text");

                    if (isDoubleClick)
                    {
                        _isDraggingImageOcrText = false;
                        var hitWord = ocr.Words.FirstOrDefault(w => ImageOcrService.ToWorldRect(hitImg, w).Contains(wx, wy));
                        _pdfTextSelectionRectsWorld.Clear();
                        if (!string.IsNullOrEmpty(hitWord.Text))
                        {
                            _pdfTextSelectionRectsWorld.Add(ImageOcrService.ToWorldRect(hitImg, hitWord));
                            _selectedPdfText = hitWord.Text;
                        }
                        else
                        {
                            foreach (var w in ocr.Words) _pdfTextSelectionRectsWorld.Add(ImageOcrService.ToWorldRect(hitImg, w));
                            _selectedPdfText = ocr.FullText;
                        }
                        UpdateFloatingPdfCopyBar();
                    }
                    else
                    {
                        _isDraggingImageOcrText = true;
                        _pdfTextSelectionRectsWorld.Clear();
                        _selectedPdfText = string.Empty;
                        _floatingPdfCopyBar.Visibility = Visibility.Collapsed;
                    }
                    return;
                }
            }

            ClearPdfTextSelection();
            return;
        }

        _imageOcrSelTarget = null;
        _imageOcrSelResult = null;
        _isDraggingImageOcrText = false;

        var layout = _pdfTextService.GetPageTextLayout(pdf, pageIdx);
        if (layout == null || layout.CharCount == 0)
        {
            ClearPdfTextSelection();
            return;
        }

        int charIdx = layout.FindNearestCharIndex(u, v);
        if (charIdx < 0)
        {
            ClearPdfTextSelection();
            return;
        }

        _pdfTextSelPlacement = pdf;
        _pdfTextSelPageIndex = pageIdx;
        _pdfTextSelLayout = layout;
        _floatingPdfCopyButton.Content = AppLocalization.L("📋 Copy Text");

        if (isDoubleClick)
        {
            var (wStart, wEnd) = layout.GetWordRange(charIdx);
            _pdfTextSelAnchorChar = wStart;
            _pdfTextSelActiveChar = wEnd;
            _isDraggingPdfText = false;
            RebuildPdfTextSelectionGeometry();
            UpdateFloatingPdfCopyBar();
        }
        else
        {
            _pdfTextSelAnchorChar = charIdx;
            _pdfTextSelActiveChar = charIdx;
            _isDraggingPdfText = true;
            _pdfTextSelectionRectsWorld.Clear();
            _selectedPdfText = string.Empty;
            _floatingPdfCopyBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdatePdfTextSelection(double screenX, double screenY)
    {
        if (_isDraggingImageOcrText && _imageOcrSelTarget != null && _imageOcrSelResult != null)
        {
            var (iwx, iwy) = _camera.ScreenToWorld(screenX, screenY);
            var selBox = new WorldRect(
                Math.Min(_imageOcrDragStartWorld.X, iwx),
                Math.Min(_imageOcrDragStartWorld.Y, iwy),
                Math.Max(_imageOcrDragStartWorld.X, iwx),
                Math.Max(_imageOcrDragStartWorld.Y, iwy));
            _pdfTextSelectionRectsWorld.Clear();
            var picked = new List<string>();
            foreach (var w in _imageOcrSelResult.Words)
            {
                var wr = ImageOcrService.ToWorldRect(_imageOcrSelTarget, w);
                if (wr.Intersects(selBox))
                {
                    _pdfTextSelectionRectsWorld.Add(wr);
                    picked.Add(w.Text);
                }
            }
            _selectedPdfText = string.Join(" ", picked);
            return;
        }

        if (!_isDraggingPdfText || _pdfTextSelPlacement == null || _pdfTextSelLayout == null || _pdfTextSelPageIndex < 0)
        {
            return;
        }

        var (wx, wy) = _camera.ScreenToWorld(screenX, screenY);
        var pageRect = _pdfTextSelPlacement.GetPageWorldRect(_pdfTextSelPageIndex);
        if (pageRect.Width <= 0 || pageRect.Height <= 0) return;

        double u = Math.Clamp((wx - pageRect.Left) / pageRect.Width, 0.0, 1.0);
        double v = Math.Clamp((wy - pageRect.Top) / pageRect.Height, 0.0, 1.0);

        int charIdx = _pdfTextSelLayout.FindNearestCharIndex(u, v);
        if (charIdx < 0) return;

        _pdfTextSelActiveChar = charIdx;
        RebuildPdfTextSelectionGeometry();
    }

    private void FinishPdfTextSelection()
    {
        if (_isDraggingImageOcrText)
        {
            _isDraggingImageOcrText = false;
            if (_pdfTextSelectionRectsWorld.Count == 0)
            {
                ClearPdfTextSelection();
                return;
            }
            UpdateFloatingPdfCopyBar();
            return;
        }

        if (_isDraggingPdfText)
        {
            _isDraggingPdfText = false;
            // Single click without dragging clears empty 0-drag selection
            if (_pdfTextSelectionRectsWorld.Count == 0)
            {
                ClearPdfTextSelection();
                return;
            }
        }
        UpdateFloatingPdfCopyBar();
    }

    private void RebuildPdfTextSelectionGeometry()
    {
        _pdfTextSelectionRectsWorld.Clear();
        _selectedPdfText = string.Empty;

        if (_pdfTextSelPlacement == null || _pdfTextSelLayout == null ||
            _pdfTextSelPageIndex < 0 || _pdfTextSelAnchorChar < 0 || _pdfTextSelActiveChar < 0)
        {
            return;
        }

        var pageRect = _pdfTextSelPlacement.GetPageWorldRect(_pdfTextSelPageIndex);
        var normRects = _pdfTextSelLayout.BuildSelectionRects(_pdfTextSelAnchorChar, _pdfTextSelActiveChar);
        foreach (var nr in normRects)
        {
            _pdfTextSelectionRectsWorld.Add(nr.ToWorldRect(pageRect));
        }
        _selectedPdfText = _pdfTextSelLayout.ExtractText(_pdfTextSelAnchorChar, _pdfTextSelActiveChar);
    }

    public void ClearPdfTextSelection()
    {
        _pdfTextSelPlacement = null;
        _pdfTextSelPageIndex = -1;
        _pdfTextSelLayout = null;
        _pdfTextSelAnchorChar = -1;
        _pdfTextSelActiveChar = -1;
        _isDraggingPdfText = false;
        _pdfTextSelectionRectsWorld.Clear();
        _selectedPdfText = string.Empty;
        _floatingPdfCopyBar.Visibility = Visibility.Collapsed;
        InvalidateCanvas();
    }

    public bool CopySelectedPdfText()
    {
        if (string.IsNullOrEmpty(_selectedPdfText)) return false;
        try
        {
            Clipboard.SetText(_selectedPdfText);
            _internalClipboardJson = null;
            _lastSnapshotPngBytes = null;
            _floatingPdfCopyButton.Content = AppLocalization.L("✓ Copied!");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateFloatingPdfCopyBar()
    {
        if (!HasPdfTextSelection || _pdfTextSelectionRectsWorld.Count == 0 || _isDraggingPdfText)
        {
            _floatingPdfCopyBar.Visibility = Visibility.Collapsed;
            return;
        }

        double minL = double.PositiveInfinity, minT = double.PositiveInfinity, maxR = double.NegativeInfinity;
        foreach (var r in _pdfTextSelectionRectsWorld)
        {
            if (r.Left < minL) minL = r.Left;
            if (r.Top < minT) minT = r.Top;
            if (r.Right > maxR) maxR = r.Right;
        }

        var (sxCenter, syTop) = _camera.WorldToScreen((minL + maxR) * 0.5, minT);
        double barWidth = _floatingPdfCopyBar.ActualWidth > 10 ? _floatingPdfCopyBar.ActualWidth : 132;
        double left = Math.Clamp(sxCenter - (barWidth * 0.5), 8, Math.Max(8, ActualWidth - barWidth - 8));
        double top = Math.Max(6, syTop - 36);

        Canvas.SetLeft(_floatingPdfCopyBar, left);
        Canvas.SetTop(_floatingPdfCopyBar, top);
        _floatingPdfCopyBar.Visibility = Visibility.Visible;
    }

    public void SetPdfSearchMatches(List<PdfSearchMatch> matches, int activeIndex = 0, bool scrollToActive = true)
    {
        _pdfSearchMatches = matches;
        _allPdfSearchHighlightRects = [];
        foreach (var m in matches)
        {
            _allPdfSearchHighlightRects.AddRange(m.HighlightRectsWorld);
        }

        if (matches.Count == 0)
        {
            _activePdfSearchMatchIndex = -1;
            _activePdfSearchHighlightRects = [];
            InvalidateCanvas();
            return;
        }

        SetActivePdfSearchMatch(Math.Clamp(activeIndex, 0, matches.Count - 1), scrollToActive);
    }

    public void SetActivePdfSearchMatch(int index, bool scrollToMatch = true)
    {
        if (_pdfSearchMatches.Count == 0)
        {
            _activePdfSearchMatchIndex = -1;
            _activePdfSearchHighlightRects = [];
            InvalidateCanvas();
            return;
        }

        int wrapped = ((index % _pdfSearchMatches.Count) + _pdfSearchMatches.Count) % _pdfSearchMatches.Count;
        _activePdfSearchMatchIndex = wrapped;
        var match = _pdfSearchMatches[wrapped];
        _activePdfSearchHighlightRects = match.HighlightRectsWorld;

        if (scrollToMatch)
        {
            CenterOnWorldRect(match.FocusBoundsWorld, notifyAutoSave: false);
        }
        else
        {
            InvalidateCanvas();
        }
    }

    public void ClearPdfSearchMatches()
    {
        _pdfSearchMatches = [];
        _activePdfSearchMatchIndex = -1;
        _allPdfSearchHighlightRects = [];
        _activePdfSearchHighlightRects = [];
        InvalidateCanvas();
    }

    public void CenterOnWorldRect(WorldRect targetRect, bool notifyAutoSave = true)
    {
        StopCameraMotion();
        if (ActualWidth <= 40 || ActualHeight <= 40) return;

        // Ensure comfortable readable zoom when jumping to a PDF text match
        if (_camera.Zoom < 0.75)
        {
            _camera.SetZoomClamped(1.0);
        }

        double desiredPanX = (ActualWidth * 0.42) - (targetRect.CenterX * _camera.Zoom);
        double desiredPanY = (ActualHeight * 0.38) - (targetRect.CenterY * _camera.Zoom);
        _camera.PanX = Math.Min(0.0, desiredPanX);
        _camera.PanY = Math.Min(0.0, desiredPanY);
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        if (notifyAutoSave)
        {
            CameraChanged?.Invoke();
        }
        InvalidateCanvas();
    }

    // ==================== STROKE & ERASER HELPERS ====================

    private void StartStroke(InkToolKind kind)
    {
        ResetHoldToShapeState();
        _activeStrokeRulerEdge = 0;
        _activeStroke = new InkStroke
        {
            Tool = kind,
            LineStyle = ActiveLineStyle,
            LayerId = GetActiveLayerIdForNewItem(),
            ColorArgb = kind == InkToolKind.Highlighter ? HighlighterColorArgb : PenColorArgb,
            BaseWidth = kind == InkToolKind.Highlighter ? HighlighterWidth : PenWidth
        };
        _liveInkOverlay.BeginStroke(_activeStroke.ColorArgb, _activeStroke.BaseWidth, _camera.Zoom, kind, ActiveLineStyle);
    }

    private void NotifyHoldToShapeProgress(Point screenPt)
    {
        if (!EnableHoldToShape || _activeStroke == null || _activeHoldShape != null)
        {
            return;
        }

        if (_activeStroke.Points.Count < 6)
        {
            _holdAnchorScreenPt = screenPt;
            return;
        }

        if (!_shapeHoldTimer.IsEnabled)
        {
            _holdAnchorScreenPt = screenPt;
            _shapeHoldTimer.Start();
            return;
        }

        double movePx = double.Hypot(screenPt.X - _holdAnchorScreenPt.X, screenPt.Y - _holdAnchorScreenPt.Y);
        if (movePx > 7.0)
        {
            _holdAnchorScreenPt = screenPt;
            _shapeHoldTimer.Stop();
            _shapeHoldTimer.Start();
        }
    }

    private void OnShapeHoldTimerTick(object? sender, EventArgs e)
    {
        _shapeHoldTimer.Stop();
        if (!EnableHoldToShape || _activeStroke == null || _activeHoldShape != null || _activeStroke.Points.Count < 6)
        {
            return;
        }

        var recognized = FreehandShapeRecognizer.TryRecognize(_activeStroke.Points);
        if (recognized == null)
        {
            return;
        }

        var geom = recognized.BuildInitialGeometry();
        _activeHoldShape = recognized;
        _activeHoldShapeWorldPoints = geom.MainPoints;
        _activeHoldShapeSubPaths = geom.SubPaths;
        _liveInkOverlay.Clear();
        RenderActiveHoldShapePreview();
    }

    private void UpdateActiveHoldShape(Point screenPos)
    {
        if (_activeHoldShape == null || _activeStroke == null) return;

        var (wx, wy) = _camera.ScreenToWorld(screenPos.X, screenPos.Y);
        bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var geom = _activeHoldShape.BuildAdjustedGeometry(
            wx,
            wy,
            snapToGrid: SnapShapeToGrid,
            gridSpacing: GetEffectiveGridSpacing(),
            constrainAngles: shiftHeld);
        _activeHoldShapeWorldPoints = geom.MainPoints;
        _activeHoldShapeSubPaths = geom.SubPaths;
        RenderActiveHoldShapePreview();
    }

    private void RenderActiveHoldShapePreview()
    {
        if (_activeHoldShape == null || _activeStroke == null || _activeHoldShapeWorldPoints is not { Count: >= 2 } worldPts)
        {
            return;
        }

        var screenPts = new List<Point>(worldPts.Count);
        for (int i = 0; i < worldPts.Count; i++)
        {
            var (sx, sy) = _camera.WorldToScreen(worldPts[i].X, worldPts[i].Y);
            screenPts.Add(new Point(sx, sy));
        }

        List<List<Point>>? subScreen = null;
        if (_activeHoldShapeSubPaths != null)
        {
            subScreen = new List<List<Point>>(_activeHoldShapeSubPaths.Count);
            for (int s = 0; s < _activeHoldShapeSubPaths.Count; s++)
            {
                var sp = _activeHoldShapeSubPaths[s];
                var pts = new List<Point>(sp.Count);
                for (int i = 0; i < sp.Count; i++)
                {
                    var (sx, sy) = _camera.WorldToScreen(sp[i].X, sp[i].Y);
                    pts.Add(new Point(sx, sy));
                }
                subScreen.Add(pts);
            }
        }

        _liveInkOverlay.UpdateShapePreview(
            screenPts,
            subScreenPaths: subScreen,
            isClosed: !_activeHoldShape.IsLine,
            _activeStroke.ColorArgb,
            _activeStroke.BaseWidth,
            _camera.Zoom,
            _activeStroke.Tool,
            _activeStroke.LineStyle);
    }

    private void ResetHoldToShapeState()
    {
        _shapeHoldTimer.Stop();
        _activeHoldShape = null;
        _activeHoldShapeWorldPoints = null;
        _activeHoldShapeSubPaths = null;
        _liveInkOverlay.ClearShapePreview();
    }

    private void FinishActiveStroke()
    {
        var snappedShape = _activeHoldShape;
        var snappedPts = _activeHoldShapeWorldPoints;
        var snappedSubPaths = _activeHoldShapeSubPaths;
        ResetHoldToShapeState();

        if (_activeStroke == null)
        {
            _liveInkOverlay.Clear();
            return;
        }

        var completed = _activeStroke;
        _activeStroke = null;
        _liveInkOverlay.Clear();
        HideEraserCursor();

        if (snappedShape != null && snappedPts is { Count: >= 2 })
        {
            // Preserve the original freehand stroke on the undo stack BEFORE the snap-replacement,
            // so pressing Ctrl+Z once restores the user's original hand-drawn shape!
            var originalFreehand = completed;
            if (originalFreehand.Points.Count > 3)
            {
                originalFreehand.Points = StrokeGeometry.SmoothStrokePoints(originalFreehand.Points);
            }
            originalFreehand.ShapeKind = CanvasShapeKind.None;
            originalFreehand.RecalculateBounds();

            var snappedStroke = new InkStroke
            {
                Tool = originalFreehand.Tool,
                LineStyle = originalFreehand.LineStyle,
                ShapeKind = snappedShape.Kind,
                ColorArgb = originalFreehand.ColorArgb,
                FillColorArgb = 0x00000000,
                BaseWidth = originalFreehand.BaseWidth,
                Points = snappedPts,
                SubPaths = snappedSubPaths
            };
            snappedStroke.RecalculateBounds();

            _document.Strokes.Add(originalFreehand);
            _history.RecordAlreadyExecuted(new AddStrokeAction(_document, originalFreehand));
            _history.Execute(new ReplaceStrokeAction(_document, originalFreehand, snappedStroke, "Snap to shape"));

            UpdateScrollBars();
            DocumentModified?.Invoke();
            InvalidateCanvas();
            return;
        }

        if (completed.Points.Count == 0) return;

        if (completed.Points.Count > 3)
        {
            completed.Points = StrokeGeometry.SmoothStrokePoints(completed.Points);
        }

        completed.RecalculateBounds();

        // OneNote-style scratch-out gesture (Pen only — never Marker):
        // Scribbling back and forth over existing ink erases the ink underneath AND discards the scribble.
        if (EnableScratchOutGesture && completed.Tool == InkToolKind.Pen && _document.Strokes.Count > 0)
        {
            var scratchTargets = ScratchOutDetector.DetectTargets(completed, _document.Strokes);
            if (scratchTargets.Count > 0)
            {
                WorldRect? eraseDirty = null;
                foreach (var target in scratchTargets)
                {
                    ExpandDirtyRect(ref eraseDirty, target.Bounds);
                }

                _history.Execute(new RemoveStrokesAction(_document, scratchTargets));
                PruneStaleSelectionIds();
                UpdateFloatingDeleteButton();
                DocumentModified?.Invoke();
                RedrawDirtyWorldRegion(eraseDirty);
                return;
            }
        }

        _history.Execute(new AddStrokeAction(_document, completed));
        if (completed.Tool == InkToolKind.Pen && !completed.IsShape && completed.Points.Count >= 2)
        {
            FreehandPenStrokeCompleted?.Invoke(completed);
        }
        if (completed.Bounds.Width < 14.0 && completed.Bounds.Height < 14.0)
        {
            _lastCommittedTapStrokeId = completed.Id;
            _lastCommittedTapStrokeUtc = DateTime.UtcNow;
        }
        else
        {
            _lastCommittedTapStrokeId = null;
        }
        UpdateScrollBars();
        DocumentModified?.Invoke();

        // Fast path (< 0.4 ms): stamp finished Pen stroke directly onto the persistent Skia
        // backbuffer with a tiny dirty-rect GPU upload (no full-screen redraw between letters!).
        bool canIncrementalStamp = completed.Tool == InkToolKind.Pen && _skCanvas.HasValidBackBuffer;
        if (canIncrementalStamp)
        {
            var sb = completed.Bounds;
            for (int i = 0; i < _document.TextNotes.Count; i++)
            {
                if (_document.TextNotes[i].Bounds.Intersects(sb))
                {
                    canIncrementalStamp = false;
                    break;
                }
            }
        }

        if (canIncrementalStamp)
        {
            var sb = completed.Bounds;
            var (sx0, sy0) = _camera.WorldToScreen(sb.Left, sb.Top);
            var (sx1, sy1) = _camera.WorldToScreen(sb.Right, sb.Bottom);
            double padDip = Math.Max(10.0, completed.BaseWidth * _camera.Zoom * 1.5);
            var dirtyDip = new Rect(
                Math.Min(sx0, sx1) - padDip,
                Math.Min(sy0, sy1) - padDip,
                Math.Abs(sx1 - sx0) + (padDip * 2.0),
                Math.Abs(sy1 - sy0) + (padDip * 2.0));

            bool stamped = _skCanvas.TryStampDirtyDipRect(dirtyDip, (canvas, dpiScale) =>
            {
                canvas.Save();
                canvas.Scale(dpiScale, dpiScale);
                canvas.Translate((float)_camera.PanX, (float)_camera.PanY);
                canvas.Scale((float)_camera.Zoom, (float)_camera.Zoom);
                CanvasRenderer.DrawStroke(canvas, completed);
                canvas.Restore();
            });

            if (stamped)
            {
                return;
            }
        }

        // For highlighters or strokes overlapping TextNotes, do a fast dirty-rect region redraw
        // (merges overlapping same-color highlighters cleanly in < 0.5 ms with no full-screen lag!)
        RedrawDirtyWorldRegion(completed.Bounds);
    }

    private static void ExpandDirtyRect(ref WorldRect? acc, WorldRect add)
    {
        if (add.IsEmpty) return;
        if (acc is not { } cur)
        {
            acc = add;
            return;
        }
        acc = new WorldRect(
            Math.Min(cur.Left, add.Left),
            Math.Min(cur.Top, add.Top),
            Math.Max(cur.Right, add.Right),
            Math.Max(cur.Bottom, add.Bottom));
    }

    private void EraseAtSegment(double ax, double ay, double bx, double by, ref WorldRect? dirtyWorldBounds)
    {
        double radiusWorld = EraserRadiusPx / Math.Max(0.1, _camera.Zoom);

        if (EraserMode == EraserMode.Stroke)
        {
            for (int i = _document.Strokes.Count - 1; i >= 0; i--)
            {
                var stroke = _document.Strokes[i];
                if (!IsItemInEraserScope(stroke.LayerId)) continue;
                if (StrokeGeometry.HitTestStrokeSegment(stroke, ax, ay, bx, by, radiusWorld))
                {
                    ExpandDirtyRect(ref dirtyWorldBounds, stroke.Bounds);
                    _document.Strokes.RemoveAt(i);
                    if (!_addedPiecesInCurrentSwipe.Remove(stroke))
                    {
                        _erasedInCurrentSwipe.Add(stroke);
                    }
                }
            }
            return;
        }

        var newlyAdded = new List<InkStroke>();
        for (int i = _document.Strokes.Count - 1; i >= 0; i--)
        {
            var stroke = _document.Strokes[i];
            if (!IsItemInEraserScope(stroke.LayerId)) continue;
            if (stroke.IsShape)
            {
                if (StrokeGeometry.HitTestStrokeSegment(stroke, ax, ay, bx, by, radiusWorld))
                {
                    ExpandDirtyRect(ref dirtyWorldBounds, stroke.Bounds);
                    _document.Strokes.RemoveAt(i);
                    if (!_addedPiecesInCurrentSwipe.Remove(stroke))
                    {
                        _erasedInCurrentSwipe.Add(stroke);
                    }
                }
                continue;
            }
            if (StrokeGeometry.TryPointEraseStroke(stroke, ax, ay, bx, by, radiusWorld, out var pieces))
            {
                ExpandDirtyRect(ref dirtyWorldBounds, stroke.Bounds);
                _document.Strokes.RemoveAt(i);
                if (!_addedPiecesInCurrentSwipe.Remove(stroke))
                {
                    _erasedInCurrentSwipe.Add(stroke);
                }
                newlyAdded.AddRange(pieces);
            }
        }

        foreach (var piece in newlyAdded)
        {
            ExpandDirtyRect(ref dirtyWorldBounds, piece.Bounds);
            _document.Strokes.Add(piece);
            _addedPiecesInCurrentSwipe.Add(piece);
        }
    }

    private void FinishEraseSwipe()
    {
        if (_erasedInCurrentSwipe.Count > 0 || _addedPiecesInCurrentSwipe.Count > 0)
        {
            if (_addedPiecesInCurrentSwipe.Count == 0)
            {
                _history.RecordAlreadyExecuted(new RemoveStrokesAction(_document, _erasedInCurrentSwipe));
            }
            else
            {
                _history.RecordAlreadyExecuted(new ReplaceStrokesAction(_document, _erasedInCurrentSwipe, _addedPiecesInCurrentSwipe));
            }
            _erasedInCurrentSwipe.Clear();
            _addedPiecesInCurrentSwipe.Clear();
            DocumentModified?.Invoke();
        }
        _lastEraserWorld = null;
    }

    // ==================== INLINE TEXT NOTE EDITING ====================

    private bool TryDoubleTapSelectedTextNote(Point localPos, bool invokedByTouchOrPen)
    {
        var (wx, wy) = _camera.ScreenToWorld(localPos.X, localPos.Y);

        var hitEq = FindEquationAt(wx, wy);
        if (hitEq != null)
        {
            bool eqWasSelected = _selectedEquationIds.Contains(hitEq.Id) ||
                                 (_recentlyClearedEquationId == hitEq.Id &&
                                  (DateTime.UtcNow - _recentlyClearedEquationUtc).TotalMilliseconds < 650);
            bool allowUnselectedEqEdit = CurrentTool is CanvasTool.Select or CanvasTool.Text or CanvasTool.Pan;
            if (eqWasSelected || allowUnselectedEqEdit)
            {
                if (_lastCommittedTapStrokeId != null &&
                    (DateTime.UtcNow - _lastCommittedTapStrokeUtc).TotalMilliseconds < 650 &&
                    _document.Strokes.Count > 0 &&
                    _document.Strokes[^1].Id == _lastCommittedTapStrokeId)
                {
                    _history.Undo();
                }
                _lastCommittedTapStrokeId = null;
                _recentlyClearedEquationId = null;

                StopCameraMotion();
                CommitActiveTextEdit();
                ClearSelection();
                InvalidateCanvas();
                EditEquationRequested?.Invoke(hitEq);
                return true;
            }
        }

        var hitNote = FindTextNoteAt(wx, wy);
        if (hitNote == null) return false;

        bool wasSelected = _selectedTextNoteIds.Contains(hitNote.Id) ||
                           (_recentlyClearedTextNoteId == hitNote.Id &&
                            (DateTime.UtcNow - _recentlyClearedTextNoteUtc).TotalMilliseconds < 650);
        if (!wasSelected) return false;

        // If Tap 1 in Paint mode accidentally dropped a tiny dot stroke on the canvas, undo it cleanly.
        if (_lastCommittedTapStrokeId != null &&
            (DateTime.UtcNow - _lastCommittedTapStrokeUtc).TotalMilliseconds < 650 &&
            _document.Strokes.Count > 0 &&
            _document.Strokes[^1].Id == _lastCommittedTapStrokeId)
        {
            _history.Undo();
        }
        _lastCommittedTapStrokeId = null;
        _recentlyClearedTextNoteId = null;

        StopCameraMotion();
        CommitActiveTextEdit();
        ClearSelection();
        BeginEditTextNote(hitNote, invokedByTouchOrPen);
        InvalidateCanvas();
        return true;
    }

    private TextNote? FindTextNoteAt(double wx, double wy)
    {
        for (int i = _document.TextNotes.Count - 1; i >= 0; i--)
        {
            if (!IsItemInSelectionScope(_document.TextNotes[i].LayerId)) continue;
            if (_document.TextNotes[i].Bounds.Contains(wx, wy))
            {
                return _document.TextNotes[i];
            }
        }
        return null;
    }

    private void CreateAndEditTextNoteAt(double wx, double wy, bool invokedByTouchOrPen = false)
    {
        var newNote = new TextNote
        {
            X = Math.Max(0, wx),
            Y = Math.Max(0, wy),
            Width = 80,
            Height = Math.Max(28, _defaultTextFontSize * 1.6),
            FontFamily = _defaultTextFontFamily,
            FontSize = _defaultTextFontSize,
            ColorArgb = _defaultTextColorArgb,
            LayerId = GetActiveLayerIdForNewItem(),
            Text = string.Empty,
            Paragraphs =
            [
                new RichTextParagraph
                {
                    Runs =
                    [
                        new RichTextRun
                        {
                            Text = string.Empty,
                            FontFamily = _defaultTextFontFamily,
                            FontSize = _defaultTextFontSize,
                            ColorArgb = _defaultTextColorArgb
                        }
                    ]
                }
            ]
        };
        _history.Execute(new AddTextNoteAction(_document, newNote));
        DocumentModified?.Invoke();
        BeginEditTextNote(newNote, invokedByTouchOrPen);
    }

    private void BeginEditTextNote(TextNote note, bool invokedByTouchOrPen = false)
    {
        if (note.IsDateTimeStamp)
        {
            // Date/Time stamps are non-editable directly so live auto-update never breaks; open Format dialog instead
            EditDateTimeFormatRequested?.Invoke(note);
            return;
        }
        CommitActiveTextEdit();
        _editingTextNote = note;
        _selectedStrokeIds.Clear();
        _selectedTextNoteIds.Clear();
        _floatingSelectionBar.Visibility = Visibility.Collapsed;

        var flowDoc = RichTextDocumentConverter.BuildFlowDocument(note);
        var rtb = new RichTextBox(flowDoc)
        {
            AcceptsReturn = true,
            AcceptsTab = false,
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.FromArgb(115, 139, 92, 246)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            IsDocumentEnabled = true,
            AutoWordSelection = false
        };
        InputMethod.SetIsInputMethodEnabled(rtb, true);

        // Pick a crisp caret colour contrasting the box background (if set) or page paper colour
        uint effectivePaperArgb = (note.BackgroundColorArgb >> 24) > 128
            ? note.BackgroundColorArgb
            : _document.PagePaperColorArgb;
        rtb.CaretBrush = IsDarkPaperColor(effectivePaperArgb) ? Brushes.White : Brushes.Black;

        rtb.PreviewTouchDown += (_, _) =>
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);
        rtb.PreviewStylusDown += (_, _) =>
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);

        rtb.TextChanged += (_, _) =>
        {
            if (_isSyncingRichText || _editingTextNote == null || _activeRichTextBox == null) return;
            SyncActiveTextEdit();
            DocumentModified?.Invoke();
        };

        rtb.SelectionChanged += (_, _) =>
        {
            if (_activeRichTextBox == null) return;
            NotifyTextSelectionFormat();
        };

        rtb.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (_formatPainterState != null && _activeRichTextBox != null)
            {
                Dispatcher.BeginInvoke(() => ApplyFormatPainterToActiveRichTextBox(), DispatcherPriority.Input);
            }
        };

        rtb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CommitActiveTextEdit();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab)
            {
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                ChangeTextIndent(shift ? -1 : 1);
                e.Handled = true;
                return;
            }
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                if (e.Key == Key.B) { ToggleTextBold(); e.Handled = true; }
                else if (e.Key == Key.I) { ToggleTextItalic(); e.Handled = true; }
                else if (e.Key == Key.U) { ToggleTextUnderline(); e.Handled = true; }
                else if (e.Key == Key.L && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    ToggleTextBullets();
                    e.Handled = true;
                }
            }
        };

        _activeRichTextBox = rtb;
        ApplyLiveTextBoxChrome();
        _overlayCanvas.Children.Add(rtb);
        SyncActiveTextEdit();
        UpdateActiveTextBoxLayout();

        rtb.Focus();
        rtb.CaretPosition = rtb.Document.ContentEnd;
        if (invokedByTouchOrPen)
        {
            Dispatcher.BeginInvoke(TouchKeyboardHelper.TryShowTouchKeyboard, DispatcherPriority.Input);
        }
        TextEditingStateChanged?.Invoke(true);
        NotifyTextSelectionFormat();
        InvalidateCanvas();
    }

    private void ApplyLiveTextBoxChrome()
    {
        if (_activeRichTextBox == null || _editingTextNote == null) return;

        bool hasBg = (_editingTextNote.BackgroundColorArgb >> 24) > 0;
        bool hasBorder = (_editingTextNote.BorderColorArgb >> 24) > 0;

        _activeRichTextBox.Background = hasBg
            ? RichTextDocumentConverter.ArgbToBrush(_editingTextNote.BackgroundColorArgb)
            : Brushes.Transparent;

        if (hasBorder)
        {
            _activeRichTextBox.BorderBrush = RichTextDocumentConverter.ArgbToBrush(_editingTextNote.BorderColorArgb);
            _activeRichTextBox.BorderThickness = new Thickness(Math.Clamp(_editingTextNote.BorderThickness, 0.5, 12.0));
        }
        else
        {
            _activeRichTextBox.BorderBrush = new SolidColorBrush(Color.FromArgb(115, 139, 92, 246));
            _activeRichTextBox.BorderThickness = new Thickness(1);
        }

        uint effectivePaperArgb = (_editingTextNote.BackgroundColorArgb >> 24) > 128
            ? _editingTextNote.BackgroundColorArgb
            : _document.PagePaperColorArgb;
        _activeRichTextBox.CaretBrush = IsDarkPaperColor(effectivePaperArgb) ? Brushes.White : Brushes.Black;
    }

    /// <summary>
    /// Syncs the live RichTextBox contents and auto-sized bounds into the active TextNote
    /// WITHOUT closing or interrupting the user's typing (called by auto-save and on text edits).
    /// </summary>
    public void SyncActiveTextEdit()
    {
        if (_activeRichTextBox == null || _editingTextNote == null) return;

        _isSyncingRichText = true;
        try
        {
            RichTextDocumentConverter.SyncFlowDocumentToNote(_activeRichTextBox.Document, _editingTextNote);
            var (measuredW, measuredH) = RichTextRenderer.MeasureNoteSize(_editingTextNote);
            // Add modest caret breathing room while actively typing; box hugs content tightly
            _editingTextNote.Width = Math.Clamp(measuredW + 24.0, 56.0, RichTextRenderer.DefaultMaxAutoWidth);
            _editingTextNote.Height = Math.Max(measuredH + 6.0, Math.Max(28.0, _editingTextNote.FontSize * 1.6));
            UpdateActiveTextBoxLayout();
        }
        finally
        {
            _isSyncingRichText = false;
        }
    }

    public void CommitActiveTextEdit()
    {
        if (_activeRichTextBox == null || _editingTextNote == null)
        {
            return;
        }

        var note = _editingTextNote;
        var rtb = _activeRichTextBox;

        RichTextDocumentConverter.SyncFlowDocumentToNote(rtb.Document, note);

        _editingTextNote = null;
        _activeRichTextBox = null;
        _overlayCanvas.Children.Remove(rtb);

        if (string.IsNullOrWhiteSpace(note.Text))
        {
            _document.TextNotes.Remove(note);
            _selectedTextNoteIds.Remove(note.Id);
        }
        else
        {
            // Tighten final bounding box tightly around the formatted text
            var (w, h) = RichTextRenderer.MeasureNoteSize(note);
            note.Width = w;
            note.Height = h;
        }

        TextEditingStateChanged?.Invoke(false);
        DocumentModified?.Invoke();
        UpdateFloatingDeleteButton();
        InvalidateCanvas();
    }

    private void UpdateActiveTextBoxLayout()
    {
        if (_activeRichTextBox == null || _editingTextNote == null)
        {
            return;
        }

        var (sx, sy) = _camera.WorldToScreen(_editingTextNote.X, _editingTextNote.Y);
        Canvas.SetLeft(_activeRichTextBox, sx);
        Canvas.SetTop(_activeRichTextBox, sy);
        _activeRichTextBox.Width = Math.Max(56.0, _editingTextNote.Width);
        _activeRichTextBox.Height = Math.Max(28.0, _editingTextNote.Height);
        _activeRichTextBox.Document.PageWidth = Math.Max(52.0, _editingTextNote.Width - 2.0);
        _activeRichTextBox.LayoutTransform = new ScaleTransform(_camera.Zoom, _camera.Zoom);
    }

    private static bool IsDarkPaperColor(uint argb)
    {
        if (argb == 0) return false;
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return (0.299 * r) + (0.587 * g) + (0.114 * b) < 128.0;
    }

    // ==================== WORD-STYLE RICH TEXT FORMATTING COMMANDS ====================

    public RichTextFormatState GetActiveTextFormatState()
    {
        if (_activeRichTextBox != null)
        {
            var state = RichTextDocumentConverter.ReadSelectionState(_activeRichTextBox, _defaultTextColorArgb, _lastTextHighlightArgb);
            if (_editingTextNote != null)
            {
                state.BoxBackgroundArgb = _editingTextNote.BackgroundColorArgb;
                state.BoxBorderArgb = _editingTextNote.BorderColorArgb;
                state.BoxBorderThickness = _editingTextNote.BorderThickness;
                state.BoxCornerRadius = _editingTextNote.CornerRadius;
            }
            return state;
        }

        if (_selectedTextNoteIds.Count > 0)
        {
            var primary = _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
            if (primary != null)
            {
                var paras = primary.GetEffectiveParagraphs();
                var firstPara = paras.FirstOrDefault();
                var firstRun = firstPara?.Runs.FirstOrDefault();
                return new RichTextFormatState
                {
                    FontFamily = !string.IsNullOrWhiteSpace(firstRun?.FontFamily) ? firstRun.FontFamily : primary.FontFamily,
                    FontSize = firstRun != null && firstRun.FontSize > 0 ? firstRun.FontSize : primary.FontSize,
                    Bold = firstRun?.Bold ?? false,
                    Italic = firstRun?.Italic ?? false,
                    Underline = firstRun?.Underline ?? false,
                    Strikethrough = firstRun?.Strikethrough ?? false,
                    Script = firstRun?.Script ?? TextScriptKind.Normal,
                    ColorArgb = firstRun != null && firstRun.ColorArgb != 0 ? firstRun.ColorArgb : primary.ColorArgb,
                    HighlightArgb = firstRun != null && (firstRun.HighlightArgb >> 24) > 0 ? firstRun.HighlightArgb : _lastTextHighlightArgb,
                    ListMarker = firstPara?.ListMarker ?? ListMarkerKind.None,
                    Alignment = firstPara?.Alignment ?? TextAlignmentKind.Left,
                    LineSpacing = firstPara != null && firstPara.LineSpacing > 0 ? firstPara.LineSpacing : 1.25,
                    BoxBackgroundArgb = primary.BackgroundColorArgb,
                    BoxBorderArgb = primary.BorderColorArgb,
                    BoxBorderThickness = primary.BorderThickness > 0 ? primary.BorderThickness : 1.4,
                    BoxCornerRadius = primary.CornerRadius
                };
            }
        }

        if (_selectedEquationIds.Count > 0)
        {
            var primaryEq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
            if (primaryEq != null)
            {
                bool hasHl = (primaryEq.HighlightArgb >> 24) > 0;
                return new RichTextFormatState
                {
                    FontFamily = !string.IsNullOrWhiteSpace(primaryEq.FontFamily) ? primaryEq.FontFamily : "Cambria Math",
                    FontSize = primaryEq.FontSize > 0 ? primaryEq.FontSize : 22.0,
                    Bold = primaryEq.Bold,
                    Italic = primaryEq.Italic,
                    Underline = primaryEq.Underline,
                    Strikethrough = primaryEq.Strikethrough,
                    Script = TextScriptKind.Normal,
                    ColorArgb = primaryEq.ColorArgb != 0 ? primaryEq.ColorArgb : _defaultTextColorArgb,
                    HighlightArgb = hasHl ? primaryEq.HighlightArgb : _lastTextHighlightArgb,
                    HasActiveHighlight = hasHl,
                    ListMarker = ListMarkerKind.None,
                    Alignment = primaryEq.Alignment,
                    LineSpacing = 1.25,
                    BoxBackgroundArgb = primaryEq.BackgroundColorArgb,
                    BoxBorderArgb = primaryEq.BorderColorArgb,
                    BoxBorderThickness = primaryEq.BorderThickness > 0 ? primaryEq.BorderThickness : 1.4,
                    BoxCornerRadius = primaryEq.CornerRadius
                };
            }
        }

        return new RichTextFormatState
        {
            FontFamily = _defaultTextFontFamily,
            FontSize = _defaultTextFontSize,
            ColorArgb = _defaultTextColorArgb,
            HighlightArgb = _lastTextHighlightArgb,
            BoxBackgroundArgb = GetPrimarySelectedTextNoteBoxBackgroundArgb(),
            BoxBorderArgb = GetPrimarySelectedTextNoteBoxBorderArgb(),
            BoxBorderThickness = GetPrimarySelectedTextNoteBorderThickness(),
            BoxCornerRadius = GetPrimarySelectedTextNoteCornerRadius()
        };
    }

    public void ApplyTextBoxBackgroundColor(uint argb)
    {
        if (_editingTextNote != null)
        {
            uint oldBg = _editingTextNote.BackgroundColorArgb;
            if (oldBg != argb)
            {
                _history.Execute(new RecolorTextNoteBoxAction(
                    [(_editingTextNote, oldBg, argb, _editingTextNote.BorderColorArgb, _editingTextNote.BorderColorArgb)]));
            }
            ApplyLiveTextBoxChrome();
            DocumentModified?.Invoke();
            NotifyTextSelectionFormat();
            _activeRichTextBox?.Focus();
            InvalidateCanvas();
            return;
        }

        if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
        {
            RecolorSelectedTextNoteBox(argb, null);
            NotifyTextSelectionFormat();
        }
    }

    public void ApplyTextBoxBorderColor(uint argb)
    {
        if (_editingTextNote != null)
        {
            uint oldBorder = _editingTextNote.BorderColorArgb;
            if (oldBorder != argb)
            {
                _history.Execute(new RecolorTextNoteBoxAction(
                    [(_editingTextNote, _editingTextNote.BackgroundColorArgb, _editingTextNote.BackgroundColorArgb, oldBorder, argb)]));
            }
            ApplyLiveTextBoxChrome();
            DocumentModified?.Invoke();
            NotifyTextSelectionFormat();
            _activeRichTextBox?.Focus();
            InvalidateCanvas();
            return;
        }

        if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
        {
            RecolorSelectedTextNoteBox(null, argb);
            NotifyTextSelectionFormat();
        }
    }

    public void ApplyTextBoxBorderThickness(double thickness)
    {
        double clamped = Math.Clamp(thickness, 0.5, 12.0);
        if (_editingTextNote != null)
        {
            if ((_editingTextNote.BorderColorArgb >> 24) == 0)
            {
                _history.Execute(new RecolorTextNoteBoxAction(
                    [(_editingTextNote, _editingTextNote.BackgroundColorArgb, _editingTextNote.BackgroundColorArgb, _editingTextNote.BorderColorArgb, 0xFF64748Bu)]));
            }
            if (Math.Abs(_editingTextNote.BorderThickness - clamped) > 0.01)
            {
                _history.Execute(new RestyleTextNoteBoxChromeAction(
                    [(_editingTextNote, _editingTextNote.BorderThickness, clamped, _editingTextNote.CornerRadius, _editingTextNote.CornerRadius)]));
            }
            ApplyLiveTextBoxChrome();
            DocumentModified?.Invoke();
            NotifyTextSelectionFormat();
            _activeRichTextBox?.Focus();
            InvalidateCanvas();
            return;
        }

        if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
        {
            RestyleSelectedTextNoteBoxChrome(clamped, null);
            NotifyTextSelectionFormat();
        }
    }

    public void ApplyTextBoxCornerRadius(double radius)
    {
        double clamped = Math.Clamp(radius, 0.0, 40.0);
        if (_editingTextNote != null)
        {
            if (Math.Abs(_editingTextNote.CornerRadius - clamped) > 0.01)
            {
                _history.Execute(new RestyleTextNoteBoxChromeAction(
                    [(_editingTextNote, _editingTextNote.BorderThickness, _editingTextNote.BorderThickness, _editingTextNote.CornerRadius, clamped)]));
            }
            ApplyLiveTextBoxChrome();
            DocumentModified?.Invoke();
            NotifyTextSelectionFormat();
            _activeRichTextBox?.Focus();
            InvalidateCanvas();
            return;
        }

        if (_selectedTextNoteIds.Count > 0 || _selectedEquationIds.Count > 0)
        {
            RestyleSelectedTextNoteBoxChrome(null, clamped);
            NotifyTextSelectionFormat();
        }
    }

    private void NotifyTextSelectionFormat()
    {
        TextSelectionFormatChanged?.Invoke(GetActiveTextFormatState());
    }

    private void AfterRichTextCommand()
    {
        if (_activeRichTextBox == null) return;
        SyncActiveTextEdit();
        DocumentModified?.Invoke();
        NotifyTextSelectionFormat();
        _activeRichTextBox.Focus();
    }

    private bool MutateSelectedTextNotes(Action<TextNote> mutator)
    {
        if (_selectedTextNoteIds.Count == 0) return false;
        bool any = false;
        foreach (var note in _document.TextNotes)
        {
            if (!_selectedTextNoteIds.Contains(note.Id)) continue;
            note.Paragraphs = note.GetEffectiveParagraphs();
            mutator(note);
            note.Text = note.ComputePlainText();
            var (w, h) = RichTextRenderer.MeasureNoteSize(note);
            note.Width = w;
            note.Height = h;
            any = true;
        }
        if (any)
        {
            UpdateFloatingDeleteButton();
            DocumentModified?.Invoke();
            NotifyTextSelectionFormat();
            InvalidateCanvas();
        }
        return any;
    }

    private bool MutateSelectedEquations(Action<EquationNote> mutator, bool remeasure)
    {
        if (_selectedEquationIds.Count == 0) return false;
        var before = new List<EquationFormatSnapshot>();
        var after = new List<EquationFormatSnapshot>();
        foreach (var eq in _document.Equations)
        {
            if (!_selectedEquationIds.Contains(eq.Id)) continue;
            var prevSnap = EquationFormatSnapshot.Capture(eq);
            mutator(eq);
            if (remeasure)
            {
                var (w, h) = MathFormulaRenderer.MeasureEquation(eq);
                eq.Width = w;
                eq.Height = h;
            }
            var nextSnap = EquationFormatSnapshot.Capture(eq);
            if (prevSnap != nextSnap)
            {
                before.Add(prevSnap);
                after.Add(nextSnap);
            }
        }
        if (after.Count == 0) return false;
        _history.RecordAlreadyExecuted(new RestyleEquationFormatAction(before, after));
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        NotifyTextSelectionFormat();
        InvalidateCanvas();
        return true;
    }

    public void ApplyTextFontFamily(string fontFamily)
    {
        _defaultTextFontFamily = fontFamily;
        if (_activeRichTextBox == null)
        {
            bool mutatedNotes = MutateSelectedTextNotes(n =>
            {
                n.FontFamily = fontFamily;
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.FontFamily = fontFamily;
            });
            bool mutatedEqs = MutateSelectedEquations(eq => eq.FontFamily = fontFamily, remeasure: true);
            if (!mutatedNotes && !mutatedEqs)
            {
                NotifyTextSelectionFormat();
            }
            return;
        }
        RichTextDocumentConverter.ApplyFontFamily(_activeRichTextBox, fontFamily);
        AfterRichTextCommand();
    }

    public void ApplyTextFontSize(double fontSize)
    {
        _defaultTextFontSize = Math.Clamp(fontSize, 6.0, 144.0);
        if (_activeRichTextBox == null)
        {
            bool mutatedNotes = MutateSelectedTextNotes(n =>
            {
                n.FontSize = _defaultTextFontSize;
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.FontSize = _defaultTextFontSize;
            });
            double eqFontSize = Math.Clamp(fontSize, 8.0, 144.0);
            bool mutatedEqs = MutateSelectedEquations(eq => eq.FontSize = eqFontSize, remeasure: true);
            if (!mutatedNotes && !mutatedEqs)
            {
                NotifyTextSelectionFormat();
            }
            return;
        }
        RichTextDocumentConverter.ApplyFontSize(_activeRichTextBox, _defaultTextFontSize);
        AfterRichTextCommand();
    }

    public void ToggleTextBold()
    {
        if (_activeRichTextBox == null)
        {
            bool target = !GetActiveTextFormatState().Bold;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.Bold = target;
            });
            MutateSelectedEquations(eq => eq.Bold = target, remeasure: true);
            return;
        }
        RichTextDocumentConverter.ToggleBold(_activeRichTextBox);
        AfterRichTextCommand();
    }

    public void ToggleTextItalic()
    {
        if (_activeRichTextBox == null)
        {
            bool target = !GetActiveTextFormatState().Italic;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.Italic = target;
            });
            MutateSelectedEquations(eq => eq.Italic = target, remeasure: true);
            return;
        }
        RichTextDocumentConverter.ToggleItalic(_activeRichTextBox);
        AfterRichTextCommand();
    }

    public void ToggleTextUnderline()
    {
        if (_activeRichTextBox == null)
        {
            bool target = !GetActiveTextFormatState().Underline;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.Underline = target;
            });
            MutateSelectedEquations(eq => eq.Underline = target, remeasure: false);
            return;
        }
        RichTextDocumentConverter.ToggleDecoration(_activeRichTextBox, TextDecorationLocation.Underline);
        AfterRichTextCommand();
    }

    public void ToggleTextStrikethrough()
    {
        if (_activeRichTextBox == null)
        {
            bool target = !GetActiveTextFormatState().Strikethrough;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.Strikethrough = target;
            });
            MutateSelectedEquations(eq => eq.Strikethrough = target, remeasure: false);
            return;
        }
        RichTextDocumentConverter.ToggleDecoration(_activeRichTextBox, TextDecorationLocation.Strikethrough);
        AfterRichTextCommand();
    }

    public void ApplyTextFontColor(uint argb)
    {
        _defaultTextColorArgb = argb;
        if (_activeRichTextBox == null)
        {
            bool mutatedNotes = MutateSelectedTextNotes(n =>
            {
                n.ColorArgb = argb;
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.ColorArgb = argb;
            });
            bool mutatedEqs = MutateSelectedEquations(eq => eq.ColorArgb = argb, remeasure: false);
            if (!mutatedNotes && !mutatedEqs)
            {
                NotifyTextSelectionFormat();
            }
            return;
        }
        RichTextDocumentConverter.ApplyFontColor(_activeRichTextBox, argb);
        AfterRichTextCommand();
    }

    public void ApplyTextHighlightColor(uint argb)
    {
        if ((argb >> 24) > 0) _lastTextHighlightArgb = argb;
        if (_activeRichTextBox == null)
        {
            bool mutatedNotes = MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.HighlightArgb = argb;
            });
            bool mutatedEqs = MutateSelectedEquations(eq => eq.HighlightArgb = argb, remeasure: false);
            if (!mutatedNotes && !mutatedEqs)
            {
                NotifyTextSelectionFormat();
            }
            return;
        }
        RichTextDocumentConverter.ApplyHighlightColor(_activeRichTextBox, argb);
        AfterRichTextCommand();
    }

    public void ApplyTextScript(TextScriptKind script)
    {
        if (_activeRichTextBox == null)
        {
            var target = GetActiveTextFormatState().Script == script ? TextScriptKind.Normal : script;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) foreach (var r in p.Runs) r.Script = target;
            });
            return;
        }
        RichTextDocumentConverter.ApplyScript(_activeRichTextBox, script);
        AfterRichTextCommand();
    }

    public void ClearTextFormatting()
    {
        if (_activeRichTextBox == null)
        {
            MutateSelectedTextNotes(n =>
            {
                n.FontFamily = _defaultTextFontFamily;
                n.FontSize = _defaultTextFontSize;
                n.ColorArgb = _defaultTextColorArgb;
                foreach (var p in n.Paragraphs)
                {
                    p.Alignment = TextAlignmentKind.Left;
                    p.IndentLevel = 0;
                    p.ListMarker = ListMarkerKind.None;
                    p.LineSpacing = 1.25;
                    foreach (var r in p.Runs)
                    {
                        r.FontFamily = _defaultTextFontFamily;
                        r.FontSize = _defaultTextFontSize;
                        r.ColorArgb = _defaultTextColorArgb;
                        r.HighlightArgb = 0;
                        r.Bold = false;
                        r.Italic = false;
                        r.Underline = false;
                        r.Strikethrough = false;
                        r.Script = TextScriptKind.Normal;
                    }
                }
            });
            MutateSelectedEquations(eq =>
            {
                eq.FontFamily = "Cambria Math";
                eq.FontSize = 22.0;
                eq.ColorArgb = _defaultTextColorArgb;
                eq.HighlightArgb = 0;
                eq.Bold = false;
                eq.Italic = false;
                eq.Underline = false;
                eq.Strikethrough = false;
                eq.Alignment = TextAlignmentKind.Center;
            }, remeasure: true);
            return;
        }
        RichTextDocumentConverter.ClearFormatting(_activeRichTextBox, _defaultTextFontFamily, _defaultTextFontSize, _defaultTextColorArgb);
        AfterRichTextCommand();
    }

    public void ToggleTextBullets()
    {
        if (_activeRichTextBox == null)
        {
            var target = GetActiveTextFormatState().ListMarker == ListMarkerKind.Bullet ? ListMarkerKind.None : ListMarkerKind.Bullet;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) p.ListMarker = target;
            });
            return;
        }
        RichTextDocumentConverter.ToggleBullets(_activeRichTextBox);
        AfterRichTextCommand();
    }

    public void ToggleTextNumbering()
    {
        if (_activeRichTextBox == null)
        {
            var target = GetActiveTextFormatState().ListMarker == ListMarkerKind.Numbered ? ListMarkerKind.None : ListMarkerKind.Numbered;
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) p.ListMarker = target;
            });
            return;
        }
        RichTextDocumentConverter.ToggleNumbering(_activeRichTextBox);
        AfterRichTextCommand();
    }

    public void ChangeTextIndent(int delta)
    {
        if (_activeRichTextBox == null)
        {
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) p.IndentLevel = Math.Clamp(p.IndentLevel + delta, 0, 8);
            });
            return;
        }
        RichTextDocumentConverter.ChangeIndent(_activeRichTextBox, delta);
        AfterRichTextCommand();
    }

    public void ApplyTextAlignment(TextAlignmentKind alignment)
    {
        if (_activeRichTextBox == null)
        {
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) p.Alignment = alignment;
            });
            MutateSelectedEquations(eq => eq.Alignment = alignment, remeasure: false);
            return;
        }
        RichTextDocumentConverter.ApplyAlignment(_activeRichTextBox, alignment);
        AfterRichTextCommand();
    }

    public void ApplyTextLineSpacing(double multiplier)
    {
        if (_activeRichTextBox == null)
        {
            double clamped = Math.Clamp(multiplier, 0.9, 3.0);
            MutateSelectedTextNotes(n =>
            {
                foreach (var p in n.Paragraphs) p.LineSpacing = clamped;
            });
            return;
        }
        RichTextDocumentConverter.ApplyLineSpacing(_activeRichTextBox, multiplier);
        AfterRichTextCommand();
    }

    // ==================== CANVAS SCROLLBARS & FLOATING PDF PAGE NAVIGATOR ====================

    private static ScrollBar CreateCanvasScrollBar(Orientation orientation)
    {
        bool isVertical = orientation == Orientation.Vertical;
        string isDirRev = isVertical ? "True" : "False";
        string decCmd = isVertical ? "ScrollBar.PageUpCommand" : "ScrollBar.PageLeftCommand";
        string incCmd = isVertical ? "ScrollBar.PageDownCommand" : "ScrollBar.PageRightCommand";
        string thumbMargin = isVertical ? "2.5,1,2.5,1" : "1,2.5,1,2.5";
        string thumbMinSize = isVertical ? "MinHeight=\"36\"" : "MinWidth=\"36\"";

        string xaml = $@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                 TargetType='ScrollBar'>
    <Border Background='#2264748B' CornerRadius='5'>
        <Track x:Name='PART_Track' IsDirectionReversed='{isDirRev}'>
            <Track.DecreaseRepeatButton>
                <RepeatButton Command='{{x:Static {decCmd}}}' Focusable='False'>
                    <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                            <Border Background='Transparent'/>
                        </ControlTemplate>
                    </RepeatButton.Template>
                </RepeatButton>
            </Track.DecreaseRepeatButton>
            <Track.Thumb>
                <Thumb {thumbMinSize}>
                    <Thumb.Template>
                        <ControlTemplate TargetType='Thumb'>
                            <Border x:Name='ThumbPill' Background='#8864748B' CornerRadius='4' Margin='{thumbMargin}'/>
                            <ControlTemplate.Triggers>
                                <Trigger Property='IsMouseOver' Value='True'>
                                    <Setter TargetName='ThumbPill' Property='Background' Value='#CC64748B'/>
                                </Trigger>
                                <Trigger Property='IsDragging' Value='True'>
                                    <Setter TargetName='ThumbPill' Property='Background' Value='#EE6366F1'/>
                                </Trigger>
                            </ControlTemplate.Triggers>
                        </ControlTemplate>
                    </Thumb.Template>
                </Thumb>
            </Track.Thumb>
            <Track.IncreaseRepeatButton>
                <RepeatButton Command='{{x:Static {incCmd}}}' Focusable='False'>
                    <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                            <Border Background='Transparent'/>
                        </ControlTemplate>
                    </RepeatButton.Template>
                </RepeatButton>
            </Track.IncreaseRepeatButton>
        </Track>
    </Border>
</ControlTemplate>";

        var sbTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);

        return new ScrollBar
        {
            Orientation = orientation,
            Template = sbTemplate,
            Focusable = false,
            Cursor = Cursors.Arrow,
            HorizontalAlignment = isVertical ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
            VerticalAlignment = isVertical ? VerticalAlignment.Stretch : VerticalAlignment.Bottom,
            Width = isVertical ? 13 : double.NaN,
            Height = isVertical ? double.NaN : 13,
            Margin = isVertical ? new Thickness(0, 2, 1, 16) : new Thickness(2, 0, 16, 1),
            Visibility = Visibility.Collapsed
        };
    }

    private (Border Root, Button PrevBtn, TextBox PageInput, TextBlock TotalText, Button NextBtn) BuildPdfPageNavigator()
    {
        var prevBtn = new Button
        {
            Content = "▲",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = 10,
            Focusable = false,
            ToolTip = "Previous PDF page"
        };
        prevBtn.Click += (_, _) => StepPdfPage(-1);

        var nextBtn = new Button
        {
            Content = "▼",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = 10,
            Focusable = false,
            ToolTip = "Next PDF page"
        };
        nextBtn.Click += (_, _) => StepPdfPage(1);

        var pagePrefix = new TextBlock
        {
            Text = "Page",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 5, 0)
        };
        pagePrefix.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        var pageInput = new TextBox
        {
            Text = "1",
            MinWidth = 36,
            MaxWidth = 64,
            Height = 24,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MaxLength = 6,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4, 0, 4, 0),
            BorderThickness = new Thickness(1),
            ToolTip = "Enter a PDF page number and press Enter"
        };
        pageInput.SetResourceReference(Control.BackgroundProperty, "BgDarkest");
        pageInput.SetResourceReference(Control.ForegroundProperty, "TextPrimaryDark");
        pageInput.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        pageInput.SetResourceReference(Control.BorderBrushProperty, "BorderDark");

        pageInput.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (s is TextBox tb && !tb.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                tb.Focus();
                tb.SelectAll();
            }
        };
        pageInput.GotKeyboardFocus += (s, _) =>
        {
            _pdfPageInputDirty = false;
            if (s is TextBox tb) tb.SelectAll();
        };
        pageInput.TextChanged += (_, _) =>
        {
            if (!_isUpdatingPdfPageText)
            {
                _pdfPageInputDirty = true;
            }
        };
        pageInput.PreviewTextInput += (_, e) =>
        {
            foreach (char ch in e.Text)
            {
                if (!char.IsDigit(ch))
                {
                    e.Handled = true;
                    return;
                }
            }
        };
        pageInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitPdfPageNumberInput();
                Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _pdfPageInputDirty = false;
                _lastDisplayedPdfPageNum = -1;
                UpdatePdfPageNavigator();
                Focus();
                e.Handled = true;
            }
        };
        pageInput.LostKeyboardFocus += (_, _) =>
        {
            if (_pdfPageInputDirty)
            {
                CommitPdfPageNumberInput();
            }
            else
            {
                _lastDisplayedPdfPageNum = -1;
                UpdatePdfPageNavigator();
            }
        };

        var totalText = new TextBlock
        {
            Text = "/ 1",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 6, 0)
        };
        totalText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(prevBtn);
        panel.Children.Add(pagePrefix);
        panel.Children.Add(pageInput);
        panel.Children.Add(totalText);
        panel.Children.Add(nextBtn);

        var root = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Arrow,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.25
            },
            Child = panel
        };
        root.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        root.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        return (root, prevBtn, pageInput, totalText, nextBtn);
    }

    private (Border Root, Button ZoomValueBtn, Button ResetIconBtn) BuildZoomNavigator()
    {
        var toolStyle = (Style)Application.Current.FindResource("RibbonToolButtonStyle");

        var btnZoomOut = new Button
        {
            Content = "−",
            Style = toolStyle,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Zoom Out (Ctrl+-)",
            Focusable = false
        };
        btnZoomOut.Click += (_, _) => ZoomByFactor(1.0 / 1.15);

        var btnZoomValue = new Button
        {
            Content = "100%",
            Style = toolStyle,
            MinWidth = 46,
            Height = 24,
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(2, 0, 2, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Click to reset zoom to 100%",
            Focusable = false
        };
        btnZoomValue.Click += (_, _) => ResetZoom();

        var btnZoomIn = new Button
        {
            Content = "+",
            Style = toolStyle,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Zoom In (Ctrl+=)",
            Focusable = false
        };
        btnZoomIn.Click += (_, _) => ZoomByFactor(1.15);

        var divider = new Border
        {
            Width = 1,
            Height = 14,
            Margin = new Thickness(4, 0, 4, 0),
            Opacity = 0.7
        };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");

        var btnReset = new Button
        {
            Content = "↺",
            Style = toolStyle,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            FontSize = 13,
            ToolTip = "Reset Zoom (100%)",
            Focusable = false
        };
        btnReset.Click += (_, _) => ResetZoom();

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(btnZoomOut);
        panel.Children.Add(btnZoomValue);
        panel.Children.Add(btnZoomIn);
        panel.Children.Add(divider);
        panel.Children.Add(btnReset);

        var root = new Border
        {
            Padding = new Thickness(5, 4, 5, 4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Arrow,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.25
            },
            Child = panel
        };
        root.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        root.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        return (root, btnZoomValue, btnReset);
    }

    private void UpdateZoomNavigator()
    {
        int pct = (int)Math.Round(_camera.Zoom * 100.0);
        if (pct == _lastDisplayedZoomPercent)
        {
            return;
        }

        _lastDisplayedZoomPercent = pct;
        _btnZoomResetValue.Content = $"{pct}%";
        bool atDefault = pct == 100;
        _btnZoomResetIcon.Opacity = atDefault ? 0.45 : 1.0;
    }

    private void OnVerticalScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (_isSyncingScrollBars) return;

        StopCameraMotion();
        bool isTracking = e.ScrollEventType == ScrollEventType.ThumbTrack;
        bool isEnded = e.ScrollEventType == ScrollEventType.EndScroll;
        _isDraggingScrollBar = isTracking;

        _camera.PanY = Math.Min(0.0, -Math.Max(0.0, e.NewValue) * _camera.Zoom);
        _document.CameraPanX = _camera.PanX;
        _document.CameraPanY = _camera.PanY;
        _document.CameraZoom = _camera.Zoom;

        if (_activeRichTextBox != null) UpdateActiveTextBoxLayout();
        if (HasSelection || HasPdfTextSelection) UpdateFloatingDeleteButton();
        UpdatePdfPageNavigator();
        ViewportChanged?.Invoke();
        InvalidateCanvas();

        if (!isTracking || isEnded)
        {
            UpdateScrollBars();
            CameraChanged?.Invoke();
        }
    }

    private void OnHorizontalScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (_isSyncingScrollBars) return;

        StopCameraMotion();
        bool isTracking = e.ScrollEventType == ScrollEventType.ThumbTrack;
        bool isEnded = e.ScrollEventType == ScrollEventType.EndScroll;
        _isDraggingScrollBar = isTracking;

        _camera.PanX = Math.Min(0.0, -Math.Max(0.0, e.NewValue) * _camera.Zoom);
        _document.CameraPanX = _camera.PanX;
        _document.CameraPanY = _camera.PanY;
        _document.CameraZoom = _camera.Zoom;

        if (_activeRichTextBox != null) UpdateActiveTextBoxLayout();
        if (HasSelection || HasPdfTextSelection) UpdateFloatingDeleteButton();
        ViewportChanged?.Invoke();
        InvalidateCanvas();

        if (!isTracking || isEnded)
        {
            UpdateScrollBars();
            CameraChanged?.Invoke();
        }
    }

    private void UpdateNavigationChrome()
    {
        UpdateScrollBars();
        UpdatePdfPageNavigator();
        UpdateZoomNavigator();
    }

    private (double WidthWorld, double HeightWorld) ComputeContentExtentWorld()
    {
        double zoom = Math.Max(0.15, _camera.Zoom);
        double viewLeft = -_camera.PanX / zoom;
        double viewTop = -_camera.PanY / zoom;
        double viewW = Math.Max(1.0, ActualWidth) / zoom;
        double viewH = Math.Max(1.0, ActualHeight) / zoom;

        double maxX = viewLeft + viewW;
        double maxY = viewTop + viewH;

        for (int i = 0; i < _document.PdfPlacements.Count; i++)
        {
            var b = _document.PdfPlacements[i].GetTotalBounds();
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 360.0 > maxY) maxY = b.Bottom + 360.0;
        }

        for (int i = 0; i < _document.Strokes.Count; i++)
        {
            var b = _document.Strokes[i].Bounds;
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 240.0 > maxY) maxY = b.Bottom + 240.0;
        }

        for (int i = 0; i < _document.TextNotes.Count; i++)
        {
            var b = _document.TextNotes[i].Bounds;
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 240.0 > maxY) maxY = b.Bottom + 240.0;
        }
        for (int i = 0; i < _document.Images.Count; i++)
        {
            var b = _document.Images[i].Bounds;
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 240.0 > maxY) maxY = b.Bottom + 240.0;
        }
        for (int i = 0; i < _document.Equations.Count; i++)
        {
            var b = _document.Equations[i].Bounds;
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 240.0 > maxY) maxY = b.Bottom + 240.0;
        }
        for (int i = 0; i < _document.Links.Count; i++)
        {
            var b = _document.Links[i].Bounds;
            if (b.Right + 240.0 > maxX) maxX = b.Right + 240.0;
            if (b.Bottom + 240.0 > maxY) maxY = b.Bottom + 240.0;
        }

        return (maxX, maxY);
    }

    private void UpdateScrollBars()
    {
        if (_isDraggingScrollBar || ActualWidth <= 10 || ActualHeight <= 10)
        {
            return;
        }

        double zoom = Math.Max(0.15, _camera.Zoom);
        double viewW = ActualWidth / zoom;
        double viewH = ActualHeight / zoom;
        double curX = Math.Max(0.0, -_camera.PanX / zoom);
        double curY = Math.Max(0.0, -_camera.PanY / zoom);

        var (extentW, extentH) = ComputeContentExtentWorld();

        double maxV = Math.Max(0.0, extentH - viewH);
        double maxH = Math.Max(0.0, extentW - viewW);

        _isSyncingScrollBars = true;
        try
        {
            bool showV = maxV > 12.0 || curY > 1.0;
            _vScrollBar.Visibility = showV ? Visibility.Visible : Visibility.Collapsed;
            if (showV)
            {
                _vScrollBar.Minimum = 0.0;
                _vScrollBar.Maximum = Math.Max(curY, maxV);
                _vScrollBar.ViewportSize = viewH;
                _vScrollBar.SmallChange = Math.Max(24.0, viewH * 0.08);
                _vScrollBar.LargeChange = Math.Max(60.0, viewH * 0.85);
                _vScrollBar.Value = Math.Clamp(curY, 0.0, _vScrollBar.Maximum);
            }

            bool showH = maxH > 12.0 || curX > 1.0;
            _hScrollBar.Visibility = showH ? Visibility.Visible : Visibility.Collapsed;
            if (showH)
            {
                _hScrollBar.Minimum = 0.0;
                _hScrollBar.Maximum = Math.Max(curX, maxH);
                _hScrollBar.ViewportSize = viewW;
                _hScrollBar.SmallChange = Math.Max(24.0, viewW * 0.08);
                _hScrollBar.LargeChange = Math.Max(60.0, viewW * 0.85);
                _hScrollBar.Value = Math.Clamp(curX, 0.0, _hScrollBar.Maximum);
            }
        }
        finally
        {
            _isSyncingScrollBars = false;
        }
    }

    private PdfPlacement? GetActivePdfPlacement(out double anchorYWorld)
    {
        double zoom = Math.Max(0.15, _camera.Zoom);
        double viewTop = -_camera.PanY / zoom;
        double viewH = Math.Max(1.0, ActualHeight) / zoom;
        // Anchor slightly below top of viewport so jumped-to pages read exact page number immediately
        anchorYWorld = viewTop + Math.Min(viewH * 0.32, 220.0 / zoom);

        int count = _document.PdfPlacements.Count;
        if (count == 0) return null;
        if (count == 1) return _document.PdfPlacements[0];

        PdfPlacement? best = null;
        double bestDist = double.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            var pdf = _document.PdfPlacements[i];
            if (pdf.Pages.Count == 0) continue;
            var b = pdf.GetTotalBounds();
            double dist = anchorYWorld < b.Top ? (b.Top - anchorYWorld)
                        : anchorYWorld > b.Bottom ? (anchorYWorld - b.Bottom)
                        : 0.0;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = pdf;
            }
        }
        return best ?? _document.PdfPlacements[0];
    }

    private void UpdatePdfPageNavigator()
    {
        var pdf = GetActivePdfPlacement(out double anchorYWorld);
        if (pdf == null || pdf.Pages.Count == 0)
        {
            if (_pdfPageNavBar.Visibility != Visibility.Collapsed)
            {
                _pdfPageNavBar.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (_pdfPageNavBar.Visibility != Visibility.Visible)
        {
            _pdfPageNavBar.Visibility = Visibility.Visible;
        }

        int total = pdf.Pages.Count;
        int currentPageNum = pdf.GetCurrentPageIndex(anchorYWorld) + 1;

        if (total != _lastDisplayedPdfPageTotal)
        {
            _lastDisplayedPdfPageTotal = total;
            _txtPdfPageTotal.Text = $"/ {total}";
        }

        if (currentPageNum != _lastDisplayedPdfPageNum)
        {
            _lastDisplayedPdfPageNum = currentPageNum;
            _btnPrevPdfPage.IsEnabled = currentPageNum > 1;
            _btnNextPdfPage.IsEnabled = currentPageNum < total;

            if (!_txtPdfPageNumber.IsKeyboardFocused)
            {
                _isUpdatingPdfPageText = true;
                try
                {
                    _txtPdfPageNumber.Text = currentPageNum.ToString();
                }
                finally
                {
                    _isUpdatingPdfPageText = false;
                }
            }
        }
    }

    private void StepPdfPage(int delta)
    {
        var pdf = GetActivePdfPlacement(out double anchorYWorld);
        if (pdf == null || pdf.Pages.Count == 0) return;

        int currentIdx = pdf.GetCurrentPageIndex(anchorYWorld);
        int targetIdx = Math.Clamp(currentIdx + delta, 0, pdf.Pages.Count - 1);
        JumpToPdfPage(targetIdx);
    }

    private void CommitPdfPageNumberInput()
    {
        _pdfPageInputDirty = false;
        var pdf = GetActivePdfPlacement(out _);
        if (pdf == null || pdf.Pages.Count == 0) return;

        if (int.TryParse(_txtPdfPageNumber.Text.Trim(), out int enteredPage))
        {
            int clampedIdx = Math.Clamp(enteredPage, 1, pdf.Pages.Count) - 1;
            _lastDisplayedPdfPageNum = -1;
            JumpToPdfPage(clampedIdx);
        }
        else
        {
            _lastDisplayedPdfPageNum = -1;
            UpdatePdfPageNavigator();
        }
    }

    public void JumpToPdfPage(int zeroBasedPageIndex)
    {
        var pdf = GetActivePdfPlacement(out _);
        if (pdf == null || pdf.Pages.Count == 0) return;

        StopCameraMotion();
        int clampedIdx = Math.Clamp(zeroBasedPageIndex, 0, pdf.Pages.Count - 1);
        var pageRect = pdf.GetPageWorldRect(clampedIdx);

        double zoom = Math.Max(0.15, _camera.Zoom);
        _camera.PanY = Math.Min(0.0, 16.0 - (pageRect.Top * zoom));

        // If the PDF is completely outside the horizontal viewport, bring its left edge smoothly into view
        double viewLeftWorld = -_camera.PanX / zoom;
        double viewRightWorld = viewLeftWorld + (Math.Max(1.0, ActualWidth) / zoom);
        if (pageRect.Right < viewLeftWorld + 40.0 || pageRect.Left > viewRightWorld - 40.0)
        {
            _camera.PanX = Math.Min(0.0, 24.0 - (pageRect.Left * zoom));
        }

        _lastDisplayedPdfPageNum = -1;
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    // ==================== RULER, SNAPSHOT, IMAGES, EQUATIONS, LINKS, CLIPBOARD & FORMAT PAINTER ====================

    public void ToggleRuler() => SetRulerVisible(_rulerOverlay.Visibility != Visibility.Visible);

    public void SetRulerVisible(bool visible)
    {
        if (visible)
        {
            _rulerOverlay.ShowCentered(ActualWidth > 100 ? ActualWidth : 900, ActualHeight > 100 ? ActualHeight : 600);
        }
        else
        {
            _rulerOverlay.Hide();
            _activeStrokeRulerEdge = 0;
        }
    }

    private ImagePlacement? FindImageAt(double wx, double wy)
    {
        for (int i = _document.Images.Count - 1; i >= 0; i--)
        {
            if (!IsItemInSelectionScope(_document.Images[i].LayerId)) continue;
            if (_document.Images[i].Bounds.Contains(wx, wy)) return _document.Images[i];
        }
        return null;
    }

    private EquationNote? FindEquationAt(double wx, double wy)
    {
        for (int i = _document.Equations.Count - 1; i >= 0; i--)
        {
            if (!IsItemInSelectionScope(_document.Equations[i].LayerId)) continue;
            if (_document.Equations[i].Bounds.Contains(wx, wy)) return _document.Equations[i];
        }
        return null;
    }

    private CanvasLink? FindLinkAt(double wx, double wy)
    {
        for (int i = _document.Links.Count - 1; i >= 0; i--)
        {
            if (!IsItemInSelectionScope(_document.Links[i].LayerId)) continue;
            if (_document.Links[i].Bounds.Contains(wx, wy)) return _document.Links[i];
        }
        return null;
    }

    public (double WorldX, double WorldY) GetViewportCenterWorld()
    {
        double sx = ActualWidth > 100 ? ActualWidth * 0.5 : 420.0;
        double sy = ActualHeight > 100 ? ActualHeight * 0.5 : 280.0;
        var (wx, wy) = _camera.ScreenToWorld(sx, sy);
        return (Math.Max(24.0, wx), Math.Max(24.0, wy));
    }

    public void InsertImage(
        string embeddedAssetId,
        string fileName,
        double pixelW,
        double pixelH,
        double? worldX = null,
        double? worldY = null,
        double? explicitWorldWidth = null,
        double? explicitWorldHeight = null)
    {
        CommitActiveTextEdit();
        double w;
        double h;
        if (explicitWorldWidth is > 1.0 && explicitWorldHeight is > 1.0)
        {
            // Exact 1:1 world size (used by BetterNotes Snapshot so pasted snapshots match original size!)
            w = explicitWorldWidth.Value;
            h = explicitWorldHeight.Value;
        }
        else
        {
            w = pixelW > 1 ? pixelW : 320.0;
            h = pixelH > 1 ? pixelH : 240.0;
            // Scale down oversized photos cleanly so they fit comfortably on the page
            double maxInitial = 560.0;
            if (w > maxInitial || h > maxInitial)
            {
                double s = maxInitial / Math.Max(w, h);
                w *= s;
                h *= s;
            }
        }

        var (cx, cy) = GetViewportCenterWorld();
        double x = Math.Max(16.0, (worldX ?? cx) - (w * 0.5));
        double y = Math.Max(16.0, (worldY ?? cy) - (h * 0.5));

        var placement = new ImagePlacement
        {
            EmbeddedAssetId = embeddedAssetId,
            FileName = fileName,
            LayerId = GetActiveLayerIdForNewItem(),
            X = x,
            Y = y,
            Width = w,
            Height = h,
            OriginalWidth = pixelW,
            OriginalHeight = pixelH
        };

        _history.Execute(new AddImageAction(_document, placement));
        ClearSelection();
        _selectedImageIds.Add(placement.Id);
        UpdateFloatingDeleteButton();
        UpdateNavigationChrome();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void ApplyImageCrop(ImagePlacement img, double newLeft, double newTop, double newRight, double newBottom)
    {
        double nl = Math.Clamp(newLeft, 0.0, 0.96);
        double nt = Math.Clamp(newTop, 0.0, 0.96);
        double nr = Math.Clamp(newRight, nl + 0.04, 1.0);
        double nb = Math.Clamp(newBottom, nt + 0.04, 1.0);

        double oldL = Math.Clamp(img.CropLeft, 0.0, 0.96);
        double oldT = Math.Clamp(img.CropTop, 0.0, 0.96);
        double oldR = Math.Clamp(img.CropRight, oldL + 0.04, 1.0);
        double oldB = Math.Clamp(img.CropBottom, oldT + 0.04, 1.0);

        if (Math.Abs(nl - oldL) < 0.0005 && Math.Abs(nt - oldT) < 0.0005 &&
            Math.Abs(nr - oldR) < 0.0005 && Math.Abs(nb - oldB) < 0.0005)
        {
            return;
        }

        // Keep the cropped visual region locked in place at its current world scale
        double oldSpanW = Math.Max(0.04, oldR - oldL);
        double oldSpanH = Math.Max(0.04, oldB - oldT);
        double fullW = img.Width / oldSpanW;
        double fullH = img.Height / oldSpanH;
        double fullX = img.X - (oldL * fullW);
        double fullY = img.Y - (oldT * fullH);

        double newX = Math.Max(0.0, fullX + (nl * fullW));
        double newY = Math.Max(0.0, fullY + (nt * fullH));
        double newW = Math.Max(16.0, (nr - nl) * fullW);
        double newH = Math.Max(16.0, (nb - nt) * fullH);

        _history.Execute(new CropImageAction(
            img,
            img.X, img.Y, img.Width, img.Height, oldL, oldT, oldR, oldB,
            newX, newY, newW, newH, nl, nt, nr, nb));

        ClearSelection();
        _selectedImageIds.Add(img.Id);
        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void InsertEquation(string latex, double fontSize, uint colorArgb)
    {
        CommitActiveTextEdit();
        var (w, h) = MathFormulaRenderer.MeasureEquation(latex, fontSize);
        var (cx, cy) = GetViewportCenterWorld();
        var eq = new EquationNote
        {
            LayerId = GetActiveLayerIdForNewItem(),
            X = Math.Max(16.0, cx - (w * 0.5)),
            Y = Math.Max(16.0, cy - (h * 0.5)),
            Width = w,
            Height = h,
            Latex = latex,
            FontSize = fontSize,
            ColorArgb = colorArgb
        };
        _history.Execute(new AddEquationAction(_document, eq));
        ClearSelection();
        _selectedEquationIds.Add(eq.Id);
        UpdateFloatingDeleteButton();
        UpdateNavigationChrome();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void UpdateEquation(EquationNote eq, string latex, double fontSize, uint colorArgb)
    {
        var (w, h) = MathFormulaRenderer.MeasureEquation(latex, fontSize, eq.FontFamily, eq.Bold, eq.Italic);
        _history.Execute(new EditEquationAction(
            eq,
            eq.Latex, eq.FontSize, eq.Width, eq.Height, eq.ColorArgb,
            latex, fontSize, w, h, colorArgb));
        ClearSelection();
        _selectedEquationIds.Add(eq.Id);
        UpdateFloatingDeleteButton();
        SelectionChanged?.Invoke();
        NotifyTextSelectionFormat();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void InsertCanvasLink(CanvasLink link, double? worldX = null, double? worldY = null)
    {
        CommitActiveTextEdit();
        var (w, h) = CanvasRenderer.MeasureCanvasLinkSize(link);
        var (cx, cy) = GetViewportCenterWorld();
        link.X = Math.Max(16.0, (worldX ?? cx) - (w * 0.5));
        link.Y = Math.Max(16.0, (worldY ?? cy) - (h * 0.5));
        link.Width = w;
        link.Height = h;
        link.LayerId = GetActiveLayerIdForNewItem();

        _history.Execute(new AddCanvasLinkAction(_document, link));
        ClearSelection();
        _selectedLinkIds.Add(link.Id);
        UpdateFloatingDeleteButton();
        UpdateNavigationChrome();
        SelectionChanged?.Invoke();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void UpdateCanvasLink(CanvasLink existing, CanvasLink updated)
    {
        existing.Kind = updated.Kind;
        existing.DisplayText = updated.DisplayText;
        existing.Url = updated.Url;
        existing.TargetNotebookId = updated.TargetNotebookId;
        existing.TargetSectionId = updated.TargetSectionId;
        existing.TargetPageId = updated.TargetPageId;
        existing.TargetPdfPageIndex = updated.TargetPdfPageIndex;
        existing.TargetWorldX = updated.TargetWorldX;
        existing.TargetWorldY = updated.TargetWorldY;
        existing.TargetZoom = updated.TargetZoom;
        existing.TargetIsExactViewport = updated.TargetIsExactViewport;
        existing.ColorArgb = updated.ColorArgb;
        var (w, h) = CanvasRenderer.MeasureCanvasLinkSize(existing);
        existing.Width = w;
        existing.Height = h;
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void InsertEmojiText(string emoji)
    {
        if (string.IsNullOrEmpty(emoji)) return;

        if (_activeRichTextBox != null && _editingTextNote != null)
        {
            var sel = _activeRichTextBox.Selection;
            sel.Text = emoji;
            var end = sel.End;
            _activeRichTextBox.CaretPosition = end;
            AfterRichTextCommand();
            return;
        }

        // Insert as a clean standalone text note at viewport center
        var (cx, cy) = GetViewportCenterWorld();
        var note = new TextNote
        {
            X = Math.Max(16.0, cx - 24.0),
            Y = Math.Max(16.0, cy - 20.0),
            FontFamily = "Segoe UI Emoji",
            FontSize = 26.0,
            ColorArgb = _defaultTextColorArgb,
            Text = emoji,
            Paragraphs =
            [
                new RichTextParagraph
                {
                    Runs =
                    [
                        new RichTextRun
                        {
                            Text = emoji,
                            FontFamily = "Segoe UI Emoji",
                            FontSize = 26.0,
                            ColorArgb = _defaultTextColorArgb
                        }
                    ]
                }
            ]
        };
        var (w, h) = RichTextRenderer.MeasureNoteSize(note);
        note.Width = w;
        note.Height = h;
        _history.Execute(new AddTextNoteAction(_document, note));
        ClearSelection();
        _selectedTextNoteIds.Add(note.Id);
        UpdateFloatingDeleteButton();
        DocumentModified?.Invoke();
        InvalidateCanvas();
    }

    public void JumpToWorldPosition(
        double? worldX,
        double? worldY,
        int? pdfPageIndex,
        double? targetZoom = null,
        bool exactViewportTopLeft = false)
    {
        if (pdfPageIndex is { } pIdx && _document.PdfPlacements.Count > 0)
        {
            JumpToPdfPage(pIdx);
            return;
        }

        if (worldX == null && worldY == null && targetZoom == null) return;
        StopCameraMotion();
        if (targetZoom is { } tz && tz > 0.05)
        {
            _camera.SetZoomClamped(tz);
        }

        double zoom = Math.Max(0.15, _camera.Zoom);
        if (exactViewportTopLeft)
        {
            if (worldX is { } wx)
            {
                _camera.PanX = Math.Min(0.0, -(wx * zoom));
            }
            if (worldY is { } wy)
            {
                _camera.PanY = Math.Min(0.0, -(wy * zoom));
            }
        }
        else
        {
            if (worldX is { } wx)
            {
                _camera.PanX = Math.Min(0.0, (ActualWidth * 0.25) - (wx * zoom));
            }
            if (worldY is { } wy)
            {
                _camera.PanY = Math.Min(0.0, (ActualHeight * 0.25) - (wy * zoom));
            }
        }
        SyncCameraToDocument();
        UpdateActiveTextBoxLayout();
        UpdateFloatingDeleteButton();
        CameraChanged?.Invoke();
        InvalidateCanvas();
    }

    // ==================== SNAPSHOT (SCREEN SNIP TO CLIPBOARD) ====================

    private void StartSnapshotDrag(Point screenPt)
    {
        _snapshotStartScreen = screenPt;
        _snapshotCurrentScreenRect = new Rect(screenPt, new Size(0, 0));
        _liveInkOverlay.UpdateSnapshotRect(_snapshotCurrentScreenRect, ActualWidth, ActualHeight);
    }

    private void UpdateSnapshotDrag(Point screenPt)
    {
        double x = Math.Min(_snapshotStartScreen.X, screenPt.X);
        double y = Math.Min(_snapshotStartScreen.Y, screenPt.Y);
        double w = Math.Abs(screenPt.X - _snapshotStartScreen.X);
        double h = Math.Abs(screenPt.Y - _snapshotStartScreen.Y);
        _snapshotCurrentScreenRect = new Rect(x, y, w, h);
        _liveInkOverlay.UpdateSnapshotRect(_snapshotCurrentScreenRect, ActualWidth, ActualHeight);
    }

    private void FinishSnapshotDrag()
    {
        var rect = _snapshotCurrentScreenRect;
        _liveInkOverlay.ClearSnapshotRect();

        if (rect.Width >= 8 && rect.Height >= 8)
        {
            var (wx0, wy0) = _camera.ScreenToWorld(rect.Left, rect.Top);
            var (wx1, wy1) = _camera.ScreenToWorld(rect.Right, rect.Bottom);
            CaptureWorldRectToClipboard(new WorldRect(wx0, wy0, wx1, wy1));
        }

        SnapshotCompleted?.Invoke();
    }

    private void CaptureWorldRectToClipboard(WorldRect worldRect)
    {
        if (worldRect.Width < 2 || worldRect.Height < 2) return;

        // Render at crisp 2x HiDPI (clamped so huge regions stay fast & safe in RAM)
        const double maxDimPx = 3200.0;
        double scale = Math.Clamp(_camera.Zoom * 2.0, 1.5, 3.0);
        int pxW = (int)Math.Ceiling(worldRect.Width * scale);
        int pxH = (int)Math.Ceiling(worldRect.Height * scale);
        if (pxW > maxDimPx || pxH > maxDimPx)
        {
            double shrink = maxDimPx / Math.Max(pxW, pxH);
            scale *= shrink;
            pxW = Math.Max(1, (int)Math.Ceiling(worldRect.Width * scale));
            pxH = Math.Max(1, (int)Math.Ceiling(worldRect.Height * scale));
        }

        var snapCam = new ViewportCamera();
        snapCam.SetZoomClamped(scale);
        snapCam.PanX = -worldRect.Left * scale;
        snapCam.PanY = -worldRect.Top * scale;

        using var bmp = new SKBitmap(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var skCanvas = new SKCanvas(bmp))
        {
            var emptySet = new HashSet<string>();
            _renderer.Render(
                skCanvas,
                pxW,
                pxH,
                dpiScale: 1.0f,
                _document,
                snapCam,
                _pdfService,
                activeStroke: null,
                editingTextNoteId: null,
                selectedStrokeIds: emptySet,
                selectedTextNoteIds: emptySet,
                selectionBoundsWorld: null,
                marqueeWorld: null,
                lassoPolygonWorld: null,
                eraserCursor: null,
                clipWorldOverride: worldRect,
                isNavigating: false);
        }

        // Encode lossless PNG first, then decode a frozen Bgra32 BitmapSource so Windows Clipboard
        // (both CF_DIB and PNG stream) pastes reliably in BetterNotes AND external apps (Paint, Word, Discord)!
        byte[]? pngBytes = null;
        try
        {
            using var skImg = SKImage.FromBitmap(bmp);
            using var pngData = skImg?.Encode(SKEncodedImageFormat.Png, 100);
            pngBytes = pngData?.ToArray();
        }
        catch { }

        BitmapSource? clipBitmap = null;
        if (pngBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(pngBytes);
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                bgra.Freeze();
                clipBitmap = bgra;
            }
            catch { }
        }
        if (clipBitmap == null)
        {
            var wb = new WriteableBitmap(pxW, pxH, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, pxW, pxH), bmp.GetPixels(), bmp.ByteCount, bmp.RowBytes);
            wb.Freeze();
            clipBitmap = wb;
        }

        // Clear any stale internal canvas copy so Ctrl+V pastes this snapshot immediately!
        _internalClipboardJson = null;

        bool copiedToOs = false;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var data = new DataObject();
                data.SetImage(clipBitmap);
                if (pngBytes is { Length: > 0 })
                {
                    data.SetData("PNG", new MemoryStream(pngBytes), autoConvert: false);
                }
                Clipboard.SetDataObject(data, copy: true);
                copiedToOs = true;
                break;
            }
            catch
            {
                try
                {
                    Clipboard.SetImage(clipBitmap);
                    copiedToOs = true;
                    break;
                }
                catch
                {
                    if (attempt < 4) Thread.Sleep(30);
                }
            }
        }

        if (pngBytes is { Length: > 0 })
        {
            _lastSnapshotPngBytes = pngBytes;
            _lastSnapshotWorldSize = (worldRect.Width, worldRect.Height);
            _lastSnapshotClipboardSeq = NativePointerInput.GetClipboardSequenceNumber();
        }

        if (copiedToOs || pngBytes is { Length: > 0 })
        {
            SnapshotCopied?.Invoke();
        }
    }

    // ==================== TEXT FORMAT PAINTER ====================

    public void ToggleFormatPainter(bool lockContinuous = false)
    {
        var now = DateTime.UtcNow;

        if (_formatPainterState != null)
        {
            // Double-click within 480ms upgrades single-use Format Painter into continuous lock!
            if (lockContinuous || (!_formatPainterLocked && (now - _lastFormatPainterToggleUtc).TotalMilliseconds < 480))
            {
                _formatPainterLocked = true;
                _lastFormatPainterToggleUtc = DateTime.MinValue;
                FormatPainterStateChanged?.Invoke(true);
                return;
            }

            CancelFormatPainter();
            return;
        }

        RichTextFormatState? captured = null;
        if (_activeRichTextBox != null)
        {
            captured = GetActiveTextFormatState();
        }
        else if (_selectedTextNoteIds.Count > 0)
        {
            var note = _document.TextNotes.FirstOrDefault(n => _selectedTextNoteIds.Contains(n.Id));
            var firstRun = note?.GetEffectiveParagraphs().FirstOrDefault()?.Runs.FirstOrDefault();
            if (note != null)
            {
                captured = new RichTextFormatState
                {
                    FontFamily = firstRun?.FontFamily ?? note.FontFamily,
                    FontSize = firstRun?.FontSize ?? note.FontSize,
                    ColorArgb = firstRun?.ColorArgb ?? note.ColorArgb,
                    HighlightArgb = firstRun?.HighlightArgb ?? 0,
                    HasActiveHighlight = (firstRun?.HighlightArgb ?? 0) >> 24 > 0,
                    Bold = firstRun?.Bold ?? false,
                    Italic = firstRun?.Italic ?? false,
                    Underline = firstRun?.Underline ?? false,
                    Strikethrough = firstRun?.Strikethrough ?? false,
                    Script = firstRun?.Script ?? TextScriptKind.Normal
                };
            }
        }
        else if (_selectedEquationIds.Count > 0)
        {
            var eq = _document.Equations.FirstOrDefault(e => _selectedEquationIds.Contains(e.Id));
            if (eq != null)
            {
                captured = new RichTextFormatState
                {
                    FontFamily = string.IsNullOrWhiteSpace(eq.FontFamily) ? "Cambria Math" : eq.FontFamily,
                    FontSize = eq.FontSize,
                    ColorArgb = eq.ColorArgb,
                    HighlightArgb = eq.HighlightArgb,
                    HasActiveHighlight = (eq.HighlightArgb >> 24) > 0,
                    Bold = eq.Bold,
                    Italic = eq.Italic,
                    Underline = eq.Underline,
                    Strikethrough = eq.Strikethrough,
                    Alignment = eq.Alignment,
                    BoxBackgroundArgb = eq.BackgroundColorArgb,
                    BoxBorderArgb = eq.BorderColorArgb,
                    BoxBorderThickness = eq.BorderThickness,
                    BoxCornerRadius = eq.CornerRadius
                };
            }
        }
        else
        {
            captured = GetActiveTextFormatState();
        }

        _formatPainterState = captured;
        _formatPainterLocked = lockContinuous;
        _lastFormatPainterToggleUtc = now;
        FormatPainterStateChanged?.Invoke(_formatPainterState != null);
    }

    public void CancelFormatPainter()
    {
        if (_formatPainterState == null) return;
        _formatPainterState = null;
        _formatPainterLocked = false;
        FormatPainterStateChanged?.Invoke(false);
    }

    private void ApplyFormatPainterToActiveRichTextBox()
    {
        if (_formatPainterState == null || _activeRichTextBox == null) return;
        var s = _formatPainterState;
        RichTextDocumentConverter.ApplyFontFamily(_activeRichTextBox, s.FontFamily);
        RichTextDocumentConverter.ApplyFontSize(_activeRichTextBox, s.FontSize);
        RichTextDocumentConverter.ApplyFontColor(_activeRichTextBox, s.ColorArgb);
        RichTextDocumentConverter.ApplyHighlightColor(_activeRichTextBox, s.HasActiveHighlight ? s.HighlightArgb : 0);
        RichTextDocumentConverter.ApplyScript(_activeRichTextBox, s.Script);

        var cur = RichTextDocumentConverter.ReadSelectionState(_activeRichTextBox, s.ColorArgb, s.HighlightArgb);
        if (cur.Bold != s.Bold) RichTextDocumentConverter.ToggleBold(_activeRichTextBox);
        if (cur.Italic != s.Italic) RichTextDocumentConverter.ToggleItalic(_activeRichTextBox);
        if (cur.Underline != s.Underline) RichTextDocumentConverter.ToggleDecoration(_activeRichTextBox, TextDecorationLocation.Underline);
        if (cur.Strikethrough != s.Strikethrough) RichTextDocumentConverter.ToggleDecoration(_activeRichTextBox, TextDecorationLocation.Strikethrough);

        AfterRichTextCommand();
        if (!_formatPainterLocked) CancelFormatPainter();
    }

    private void ApplyFormatPainterToTextNote(TextNote note)
    {
        if (_formatPainterState == null) return;
        var s = _formatPainterState;
        note.FontFamily = s.FontFamily;
        note.FontSize = s.FontSize;
        note.ColorArgb = s.ColorArgb;
        foreach (var p in note.GetEffectiveParagraphs())
        {
            foreach (var r in p.Runs)
            {
                r.FontFamily = s.FontFamily;
                r.FontSize = s.FontSize;
                r.ColorArgb = s.ColorArgb;
                r.HighlightArgb = s.HasActiveHighlight ? s.HighlightArgb : 0;
                r.Bold = s.Bold;
                r.Italic = s.Italic;
                r.Underline = s.Underline;
                r.Strikethrough = s.Strikethrough;
                r.Script = s.Script;
            }
        }
        var (w, h) = RichTextRenderer.MeasureNoteSize(note);
        note.Width = w;
        note.Height = h;
        DocumentModified?.Invoke();
        InvalidateCanvas();
        if (!_formatPainterLocked) CancelFormatPainter();
    }

    private void ApplyFormatPainterToEquation(EquationNote eq)
    {
        if (_formatPainterState == null) return;
        var s = _formatPainterState;
        var before = EquationFormatSnapshot.Capture(eq);
        eq.FontFamily = string.IsNullOrWhiteSpace(s.FontFamily) ? "Cambria Math" : s.FontFamily;
        eq.FontSize = Math.Clamp(s.FontSize, 8.0, 144.0);
        eq.ColorArgb = s.ColorArgb;
        eq.HighlightArgb = s.HasActiveHighlight ? s.HighlightArgb : 0;
        eq.Bold = s.Bold;
        eq.Italic = s.Italic;
        eq.Underline = s.Underline;
        eq.Strikethrough = s.Strikethrough;
        var (w, h) = MathFormulaRenderer.MeasureEquation(eq);
        eq.Width = w;
        eq.Height = h;
        var after = EquationFormatSnapshot.Capture(eq);
        if (before != after)
        {
            _history.RecordAlreadyExecuted(new RestyleEquationFormatAction([before], [after]));
        }
        UpdateFloatingDeleteButton();
        NotifyTextSelectionFormat();
        DocumentModified?.Invoke();
        InvalidateCanvas();
        if (!_formatPainterLocked) CancelFormatPainter();
    }

    // ==================== UNIFIED CLIPBOARD (COPY / CUT / PASTE) ====================

    private sealed class CanvasClipboardBundle
    {
        public List<InkStroke> Strokes { get; set; } = [];
        public List<TextNote> TextNotes { get; set; } = [];
        public List<ImagePlacement> Images { get; set; } = [];
        public List<EquationNote> Equations { get; set; } = [];
        public List<CanvasLink> Links { get; set; } = [];
    }

    public bool CopySelectionToClipboard()
    {
        if (_activeRichTextBox != null)
        {
            _activeRichTextBox.Copy();
            return true;
        }
        if (HasPdfTextSelection)
        {
            return CopySelectedPdfText();
        }
        if (!HasSelection) return false;

        var bundle = new CanvasClipboardBundle
        {
            Strokes = _document.Strokes.Where(s => _selectedStrokeIds.Contains(s.Id)).ToList(),
            TextNotes = _document.TextNotes.Where(n => _selectedTextNoteIds.Contains(n.Id)).ToList(),
            Images = _document.Images.Where(i => _selectedImageIds.Contains(i.Id)).ToList(),
            Equations = _document.Equations.Where(e => _selectedEquationIds.Contains(e.Id)).ToList(),
            Links = _document.Links.Where(l => _selectedLinkIds.Contains(l.Id)).ToList()
        };

        _internalClipboardJson = JsonSerializer.Serialize(bundle);
        _pasteCascadeOffset = 0;

        // Place our custom format directly on the Windows Clipboard so handwriting/shapes/objects
        // ALWAYS win over stale screenshots or text on Ctrl+V (even across pages or windows!).
        try
        {
            var data = new DataObject();
            data.SetData(CanvasClipboardFormat, _internalClipboardJson);
            if (bundle.TextNotes.Count > 0)
            {
                data.SetText(string.Join("\n\n", bundle.TextNotes.Select(n => n.ComputePlainText())));
            }
            else if (bundle.Equations.Count > 0)
            {
                data.SetText(string.Join("\n", bundle.Equations.Select(e => e.Latex)));
            }
            else if (bundle.Links.Count > 0)
            {
                data.SetText(bundle.Links[0].Kind == CanvasLinkKind.WebUrl ? bundle.Links[0].Url : bundle.Links[0].DisplayText);
            }
            Clipboard.SetDataObject(data, copy: true);
        }
        catch { }

        return true;
    }

    public bool CutSelectionToClipboard()
    {
        if (_activeRichTextBox != null)
        {
            _activeRichTextBox.Cut();
            AfterRichTextCommand();
            return true;
        }
        if (!CopySelectionToClipboard()) return false;
        DeleteSelection();
        return true;
    }

    public bool PasteFromClipboard(Func<byte[], string, string?> embedImageBytes, bool plainTextOnly = false)
    {
        // 1. If actively typing inside a text box, paste straight into it
        if (_activeRichTextBox != null)
        {
            if (plainTextOnly && Clipboard.ContainsText())
            {
                _activeRichTextBox.Selection.Text = Clipboard.GetText();
                _activeRichTextBox.CaretPosition = _activeRichTextBox.Selection.End;
            }
            else
            {
                _activeRichTextBox.Paste();
            }
            AfterRichTextCommand();
            return true;
        }

        // 2. Check for BetterNotes canvas clipboard items FIRST (handwriting, shapes, images, text boxes, equations, links)
        if (!plainTextOnly)
        {
            string? canvasJson = null;
            try
            {
                if (Clipboard.ContainsData(CanvasClipboardFormat))
                {
                    canvasJson = Clipboard.GetData(CanvasClipboardFormat) as string;
                }
            }
            catch { }

            // Fallback to in-memory clipboard if OS clipboard had no image/text override
            if (string.IsNullOrWhiteSpace(canvasJson) && !string.IsNullOrWhiteSpace(_internalClipboardJson))
            {
                bool osHasOther = false;
                try { osHasOther = Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || Clipboard.ContainsText(); } catch { }
                if (!osHasOther)
                {
                    canvasJson = _internalClipboardJson;
                }
            }

            if (!string.IsNullOrWhiteSpace(canvasJson))
            {
                try
                {
                    var bundle = JsonSerializer.Deserialize<CanvasClipboardBundle>(canvasJson);
                    if (bundle != null && (bundle.Strokes.Count > 0 || bundle.TextNotes.Count > 0 || bundle.Images.Count > 0 || bundle.Equations.Count > 0 || bundle.Links.Count > 0))
                    {
                        _pasteCascadeOffset++;
                        double shiftX = 24.0 * _pasteCascadeOffset;
                        double shiftY = 24.0 * _pasteCascadeOffset;

                        // Compute bundle bounds so pasting on another page / far viewport centers cleanly in view!
                        double bMinX = double.PositiveInfinity, bMinY = double.PositiveInfinity;
                        double bMaxX = double.NegativeInfinity, bMaxY = double.NegativeInfinity;
                        void IncludeRect(WorldRect r)
                        {
                            if (r.IsEmpty) return;
                            if (r.Left < bMinX) bMinX = r.Left;
                            if (r.Top < bMinY) bMinY = r.Top;
                            if (r.Right > bMaxX) bMaxX = r.Right;
                            if (r.Bottom > bMaxY) bMaxY = r.Bottom;
                        }
                        foreach (var s in bundle.Strokes) { s.RecalculateBounds(); IncludeRect(s.Bounds); }
                        foreach (var n in bundle.TextNotes) IncludeRect(n.Bounds);
                        foreach (var i in bundle.Images) IncludeRect(i.Bounds);
                        foreach (var e in bundle.Equations) IncludeRect(e.Bounds);
                        foreach (var l in bundle.Links) IncludeRect(l.Bounds);

                        if (double.IsFinite(bMinX) && ActualWidth > 40 && ActualHeight > 40)
                        {
                            var viewRect = _camera.GetVisibleWorldRect(ActualWidth, ActualHeight);
                            var origBounds = new WorldRect(bMinX, bMinY, bMaxX, bMaxY);
                            if (!origBounds.Intersects(viewRect))
                            {
                                var (vcx, vcy) = GetViewportCenterWorld();
                                shiftX = Math.Max(-bMinX + 16.0, vcx - origBounds.CenterX + (18.0 * (_pasteCascadeOffset - 1)));
                                shiftY = Math.Max(-bMinY + 16.0, vcy - origBounds.CenterY + (18.0 * (_pasteCascadeOffset - 1)));
                            }
                        }

                        foreach (var s in bundle.Strokes)
                        {
                            s.Id = Guid.NewGuid().ToString("N");
                            for (int i = 0; i < s.Points.Count; i++)
                                s.Points[i] = new InkPoint(Math.Max(0, s.Points[i].X + shiftX), Math.Max(0, s.Points[i].Y + shiftY), s.Points[i].Pressure);
                            if (s.SubPaths != null)
                                foreach (var sp in s.SubPaths)
                                    for (int i = 0; i < sp.Count; i++)
                                        sp[i] = new InkPoint(Math.Max(0, sp[i].X + shiftX), Math.Max(0, sp[i].Y + shiftY), sp[i].Pressure);
                            s.RecalculateBounds();
                        }
                        foreach (var n in bundle.TextNotes) { n.Id = Guid.NewGuid().ToString("N"); n.X = Math.Max(0, n.X + shiftX); n.Y = Math.Max(0, n.Y + shiftY); }
                        foreach (var i in bundle.Images) { i.Id = Guid.NewGuid().ToString("N"); i.X = Math.Max(0, i.X + shiftX); i.Y = Math.Max(0, i.Y + shiftY); }
                        foreach (var e in bundle.Equations) { e.Id = Guid.NewGuid().ToString("N"); e.X = Math.Max(0, e.X + shiftX); e.Y = Math.Max(0, e.Y + shiftY); }
                        foreach (var l in bundle.Links) { l.Id = Guid.NewGuid().ToString("N"); l.X = Math.Max(0, l.X + shiftX); l.Y = Math.Max(0, l.Y + shiftY); }

                        _history.Execute(new PasteItemsAction(_document, bundle.Strokes, bundle.TextNotes, bundle.Images, bundle.Equations, bundle.Links));
                        ClearSelection();
                        foreach (var s in bundle.Strokes) _selectedStrokeIds.Add(s.Id);
                        foreach (var n in bundle.TextNotes) _selectedTextNoteIds.Add(n.Id);
                        foreach (var i in bundle.Images) _selectedImageIds.Add(i.Id);
                        foreach (var e in bundle.Equations) _selectedEquationIds.Add(e.Id);
                        foreach (var l in bundle.Links) _selectedLinkIds.Add(l.Id);
                        UpdateFloatingDeleteButton();
                        UpdateNavigationChrome();
                        SelectionChanged?.Invoke();
                        DocumentModified?.Invoke();
                        InvalidateCanvas();
                        return true;
                    }
                }
                catch { }
            }
        }

        // 3. Check for an image on the Windows Clipboard (Snapshot, screenshots, copied image files).
        // NOTE: Word/OneNote/Excel text copies often attach an auxiliary Bitmap alongside UnicodeText,
        // so only prefer Image when there is an explicit PNG / file drop / our own snapshot, OR no Text on clipboard!
        if (!plainTextOnly)
        {
            try
            {
                // 3a. Direct lossless recovery of a BetterNotes Snapshot if clipboard hasn't changed since capture
                if (_lastSnapshotPngBytes is { Length: > 16 } snapPng &&
                    NativePointerInput.GetClipboardSequenceNumber() == _lastSnapshotClipboardSeq)
                {
                    using var sk = SKImage.FromEncodedData(snapPng);
                    if (sk != null)
                    {
                        string? assetId = embedImageBytes(snapPng, $"snapshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                        if (!string.IsNullOrWhiteSpace(assetId))
                        {
                            InsertImage(
                                assetId,
                                "Snapshot.png",
                                sk.Width,
                                sk.Height,
                                explicitWorldWidth: _lastSnapshotWorldSize?.Width,
                                explicitWorldHeight: _lastSnapshotWorldSize?.Height);
                            return true;
                        }
                    }
                }

                // 3b. Explicit lossless PNG stream on clipboard (Snipping Tool, browsers, BetterNotes Snapshot)
                bool hasTextOnClipboard = Clipboard.ContainsText(TextDataFormat.UnicodeText) || Clipboard.ContainsText();
                if (Clipboard.ContainsData("PNG") && !hasTextOnClipboard)
                {
                    byte[]? pngBytes = null;
                    object? rawPng = Clipboard.GetData("PNG");
                    if (rawPng is MemoryStream pms) pngBytes = pms.ToArray();
                    else if (rawPng is Stream ps)
                    {
                        using var copyMs = new MemoryStream();
                        ps.CopyTo(copyMs);
                        pngBytes = copyMs.ToArray();
                    }
                    else if (rawPng is byte[] pb) pngBytes = pb;

                    if (pngBytes is { Length: > 16 })
                    {
                        using var sk = SKImage.FromEncodedData(pngBytes);
                        if (sk != null)
                        {
                            string? assetId = embedImageBytes(pngBytes, $"pasted_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                            if (!string.IsNullOrWhiteSpace(assetId))
                            {
                                InsertImage(assetId, "Pasted Image.png", sk.Width, sk.Height);
                                return true;
                            }
                        }
                    }
                }

                // 3c. Generic bitmap/screenshot on clipboard (when NOT a rich-text copy from Word/Excel/Browser)
                if (Clipboard.ContainsImage() && !hasTextOnClipboard)
                {
                    var bmpSource = Clipboard.GetImage();
                    if (bmpSource != null)
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bmpSource));
                        using var ms = new MemoryStream();
                        encoder.Save(ms);
                        byte[] pngBytes = ms.ToArray();
                        string? assetId = embedImageBytes(pngBytes, $"pasted_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                        if (!string.IsNullOrWhiteSpace(assetId))
                        {
                            InsertImage(assetId, "Pasted Image.png", bmpSource.PixelWidth, bmpSource.PixelHeight);
                            return true;
                        }
                    }
                }
                else if (Clipboard.ContainsFileDropList())
                {
                    var files = Clipboard.GetFileDropList();
                    foreach (string? f in files)
                    {
                        if (string.IsNullOrWhiteSpace(f) || !File.Exists(f)) continue;
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
                        {
                            byte[] bytes = File.ReadAllBytes(f);
                            using var sk = SKImage.FromEncodedData(bytes);
                            if (sk != null)
                            {
                                string? assetId = embedImageBytes(bytes, Path.GetFileName(f));
                                if (!string.IsNullOrWhiteSpace(assetId))
                                {
                                    InsertImage(assetId, Path.GetFileName(f), sk.Width, sk.Height);
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 4. Check for plain / Unicode text / URL / BetterNotes internal link on Windows Clipboard -> always add as TextBox!
        try
        {
            if (Clipboard.ContainsText(TextDataFormat.UnicodeText) || Clipboard.ContainsText())
            {
                string txt = Clipboard.ContainsText(TextDataFormat.UnicodeText)
                    ? Clipboard.GetText(TextDataFormat.UnicodeText).Trim()
                    : Clipboard.GetText().Trim();
                if (string.IsNullOrWhiteSpace(txt)) return false;

                if (!plainTextOnly && txt.StartsWith("betternotes://", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseInternalLinkUri(txt, out var parsedLink) && parsedLink != null)
                    {
                        InsertCanvasLink(parsedLink);
                        return true;
                    }
                }

                if (!plainTextOnly && (txt.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) && !txt.Contains('\n') && !txt.Contains(' '))
                {
                    InsertCanvasLink(new CanvasLink
                    {
                        Kind = CanvasLinkKind.WebUrl,
                        DisplayText = txt,
                        Url = txt,
                        ColorArgb = 0xFF2563EB
                    });
                    return true;
                }

                var (cx, cy) = GetViewportCenterWorld();
                var note = new TextNote
                {
                    X = Math.Max(16.0, cx - 120.0),
                    Y = Math.Max(16.0, cy - 20.0),
                    FontFamily = _defaultTextFontFamily,
                    FontSize = _defaultTextFontSize,
                    ColorArgb = _defaultTextColorArgb,
                    Text = txt
                };
                note.Paragraphs = note.GetEffectiveParagraphs();
                var (w, h) = RichTextRenderer.MeasureNoteSize(note);
                note.Width = w;
                note.Height = h;
                _history.Execute(new AddTextNoteAction(_document, note));
                ClearSelection();
                _selectedTextNoteIds.Add(note.Id);
                UpdateFloatingDeleteButton();
                UpdateNavigationChrome();
                SelectionChanged?.Invoke();
                DocumentModified?.Invoke();
                InvalidateCanvas();
                return true;
            }
        }
        catch { }

        return false;
    }

    public static string BuildInternalLinkUri(string notebookId, string sectionId, string pageId, string title, double? worldX = null, double? worldY = null, int? pdfPageIdx = null)
    {
        var qs = new List<string>
        {
            $"nb={Uri.EscapeDataString(notebookId)}",
            $"sec={Uri.EscapeDataString(sectionId)}",
            $"pg={Uri.EscapeDataString(pageId)}",
            $"t={Uri.EscapeDataString(title)}"
        };
        if (worldX.HasValue) qs.Add($"x={worldX.Value:0.#}");
        if (worldY.HasValue) qs.Add($"y={worldY.Value:0.#}");
        if (pdfPageIdx.HasValue) qs.Add($"pdf={pdfPageIdx.Value}");
        return "betternotes://link?" + string.Join("&", qs);
    }

    public static bool TryParseInternalLinkUri(string uriText, out CanvasLink? link)
    {
        link = null;
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "betternotes", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq > 0) map[part[..eq]] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }

        if (!map.TryGetValue("pg", out var pgId) || string.IsNullOrWhiteSpace(pgId)) return false;
        map.TryGetValue("nb", out var nbId);
        map.TryGetValue("sec", out var secId);
        map.TryGetValue("t", out var title);
        double? wx = map.TryGetValue("x", out var xs) && double.TryParse(xs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var xv) ? xv : null;
        double? wy = map.TryGetValue("y", out var ys) && double.TryParse(ys, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var yv) ? yv : null;
        int? pdf = map.TryGetValue("pdf", out var ps) && int.TryParse(ps, out var pv) ? pv : null;

        link = new CanvasLink
        {
            Kind = CanvasLinkKind.InternalPage,
            DisplayText = string.IsNullOrWhiteSpace(title) ? "Page Link" : title,
            TargetNotebookId = nbId,
            TargetSectionId = secId,
            TargetPageId = pgId,
            TargetWorldX = wx,
            TargetWorldY = wy,
            TargetPdfPageIndex = pdf,
            ColorArgb = 0xFF7C3AED
        };
        return true;
    }
}
