using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using BetterNotes.App.Theming;
using BetterNotes.App.Services;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Interactive overlay layer hosting placeable, movable, resizable, pinnable, theme-matched
/// To-Do List and Stopwatch widgets.
/// Unpinned widgets live in world coordinates (tracking pan &amp; zoom); pinned widgets stay fixed
/// at their exact screen coordinates and visual scale while scrolling and zooming the page.
/// </summary>
public sealed class CanvasWidgetsLayer : Canvas
{
    private const double MinContentScale = 0.25;
    private const double MaxContentScale = 3.2;
    private const string WidgetClipboardFormat = "BetterNotes.CanvasWidget.v1";

    private static readonly JsonSerializerOptions ClipboardJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private enum WidgetKind
    {
        TodoList,
        Stopwatch,
        StopwatchResult,
        MediaItem
    }

    private sealed record WidgetClipboardPayload(
        string Kind,
        CanvasTodoList? TodoList,
        CanvasStopwatch? Stopwatch,
        CanvasStopwatchResult? StopwatchResult);

    public double DefaultTodoWidth { get; set; } = 280.0;
    public double DefaultTodoHeight { get; set; } = 240.0;
    public double DefaultTodoContentScale { get; set; } = 1.0;

    public double DefaultStopwatchWidth { get; set; } = 236.0;
    public double DefaultStopwatchHeight { get; set; } = 126.0;
    public double DefaultStopwatchContentScale { get; set; } = 1.0;

    private PageDocument? _document;
    private ViewportCamera? _camera;

    private readonly Dictionary<string, Border> _todoCards = new();
    private readonly Dictionary<string, StopwatchCardState> _stopwatchCards = new();
    private readonly Dictionary<string, Border> _resultCards = new();
    private readonly Dictionary<string, Border> _mediaCards = new();
    private readonly Dictionary<string, Action> _mediaDisposersById = new();
    private readonly DispatcherTimer _tickTimer;

    public Func<string, string, string?>? ResolveEmbeddedMediaPath { get; set; }

    private (WidgetKind Kind, string Id)? _selectedWidget;
    public bool HasSelectedWidget => _selectedWidget != null;

    private sealed class StopwatchCardState
    {
        public required CanvasStopwatch Model { get; init; }
        public required Border Card { get; init; }
        public required TextBlock TimeText { get; init; }
        public required TextBox TimeEditBox { get; init; }
        public required Button StartPauseButton { get; init; }
        public required Button RoundButton { get; init; }
        public required Button ResetButton { get; init; }
        public required Button SaveResultButton { get; init; }
        public required RowDefinition TimerRow { get; init; }
        public required Viewbox TimeViewbox { get; init; }
        public required RowDefinition ControlsRow { get; init; }
        public required StackPanel ControlsPanel { get; init; }
        public required Button PinButton { get; init; }
        public required Ellipse StatusDot { get; init; }
        public bool IsRunning { get; set; }
        public long RunStartTimestamp { get; set; }
        public long BaseElapsedMs { get; set; }

        public long CurrentElapsedMs => IsRunning
            ? BaseElapsedMs + (long)Stopwatch.GetElapsedTime(RunStartTimestamp).TotalMilliseconds
            : Model.ElapsedMs;
    }

    public event Action? DocumentModified;
    public event Action<double, double, double>? TodoDefaultSizeChanged;
    public event Action<double, double, double>? StopwatchDefaultSizeChanged;

    public CanvasWidgetsLayer()
    {
        Background = null; // Clicks outside widget cards pass straight through to the canvas!
        ClipToBounds = true;

        _tickTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _tickTimer.Tick += OnStopwatchTick;
    }

    public void BindDocument(PageDocument doc, ViewportCamera camera)
    {
        FlushRunningStopwatchesToModels();
        _tickTimer.Stop();
        _selectedWidget = null;

        _document = doc;
        _camera = camera;
        RebuildAllWidgets();
        AppLocalization.TranslateVisualTree(this);
        SyncLayout();
    }

    public void RefreshLocalization()
    {
        AppLocalization.TranslateVisualTree(this);
        foreach (var st in _stopwatchCards.Values)
        {
            st.StartPauseButton.Content = st.IsRunning ? AppLocalization.T("widget.pause") : AppLocalization.T("widget.start");
            st.RoundButton.Content = AppLocalization.T("widget.round");
            st.ResetButton.Content = AppLocalization.T("widget.reset");
            st.SaveResultButton.Content = AppLocalization.T("widget.save");
        }
    }

    // ==================== WIDGET SELECTION, COPY, PASTE, DUPLICATE & DELETE ====================

    public void ClearSelection()
    {
        if (_selectedWidget == null) return;
        _selectedWidget = null;
        RefreshAllSelectionVisuals();
    }

    private void SelectWidget(WidgetKind kind, string id)
    {
        if (_selectedWidget is { } cur && cur.Kind == kind && cur.Id == id) return;
        _selectedWidget = (kind, id);
        RefreshAllSelectionVisuals();
        SyncLayout();
    }

    private void RefreshAllSelectionVisuals()
    {
        if (_document == null) return;

        foreach (var m in _document.TodoLists)
        {
            if (_todoCards.TryGetValue(m.Id, out var card))
            {
                bool sel = _selectedWidget is { Kind: WidgetKind.TodoList } s && s.Id == m.Id;
                ApplyCardSelectionBorder(card, sel, m.IsPinned);
            }
        }
        foreach (var m in _document.Stopwatches)
        {
            if (_stopwatchCards.TryGetValue(m.Id, out var st))
            {
                bool sel = _selectedWidget is { Kind: WidgetKind.Stopwatch } s && s.Id == m.Id;
                ApplyCardSelectionBorder(st.Card, sel, m.IsPinned);
            }
        }
        foreach (var m in _document.StopwatchResults)
        {
            if (_resultCards.TryGetValue(m.Id, out var card))
            {
                bool sel = _selectedWidget is { Kind: WidgetKind.StopwatchResult } s && s.Id == m.Id;
                ApplyCardSelectionBorder(card, sel, m.IsPinned);
            }
        }
        foreach (var m in _document.MediaItems)
        {
            if (_mediaCards.TryGetValue(m.Id, out var card))
            {
                bool sel = _selectedWidget is { Kind: WidgetKind.MediaItem } s && s.Id == m.Id;
                ApplyCardSelectionBorder(card, sel, m.IsPinned);
            }
        }
    }

    private static void ApplyCardSelectionBorder(Border card, bool isSelected, bool isPinned)
    {
        if (isSelected)
        {
            card.BorderThickness = new Thickness(2.2);
            card.SetResourceReference(Border.BorderBrushProperty, "OneNotePurple");
        }
        else
        {
            card.BorderThickness = new Thickness(1.25);
            card.SetResourceReference(Border.BorderBrushProperty, isPinned ? "OneNotePurpleBorder" : "BorderDark");
        }
    }

    private void WireCardSelection(Border card, WidgetKind kind, string id)
    {
        card.Focusable = true;
        card.FocusVisualStyle = null;
        card.PreviewMouseLeftButtonDown += (_, e) =>
        {
            SelectWidget(kind, id);
            // Focus the card itself (NOT Keyboard.ClearFocus(), which kills Window PreviewKeyDown routing!)
            // so Ctrl+C / Ctrl+X / Ctrl+D / Delete immediately target this selected widget window.
            if (!IsTextBoxAncestor(e.OriginalSource as DependencyObject, card))
            {
                card.Focus();
                Keyboard.Focus(card);
            }
        };
    }

    private void FocusSelectedCard()
    {
        if (_selectedWidget is not { } sel) return;
        Border? card = sel.Kind switch
        {
            WidgetKind.TodoList => _todoCards.GetValueOrDefault(sel.Id),
            WidgetKind.Stopwatch => _stopwatchCards.GetValueOrDefault(sel.Id)?.Card,
            WidgetKind.StopwatchResult => _resultCards.GetValueOrDefault(sel.Id),
            WidgetKind.MediaItem => _mediaCards.GetValueOrDefault(sel.Id),
            _ => null
        };
        if (card != null)
        {
            card.Focus();
            Keyboard.Focus(card);
        }
    }

    private static bool IsTextBoxAncestor(DependencyObject? source, UIElement stopAt)
    {
        var cur = source;
        while (cur != null && cur != stopAt)
        {
            if (cur is TextBox) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    public bool CopySelectedWidgetToClipboard()
    {
        if (_document == null || _selectedWidget is not { } sel) return false;
        FlushRunningStopwatchesToModels();

        WidgetClipboardPayload? payload = null;
        string plainText = string.Empty;

        switch (sel.Kind)
        {
            case WidgetKind.TodoList:
            {
                var model = _document.TodoLists.FirstOrDefault(t => t.Id == sel.Id);
                if (model == null) return false;
                payload = new WidgetClipboardPayload(nameof(WidgetKind.TodoList), model, null, null);
                var sb = new StringBuilder();
                sb.AppendLine(string.IsNullOrWhiteSpace(model.Title) ? "To-Do List" : model.Title);
                foreach (var item in model.Items)
                {
                    sb.AppendLine($"[{(item.IsChecked ? "x" : " ")}] {item.Text}");
                }
                plainText = sb.ToString().TrimEnd();
                break;
            }
            case WidgetKind.Stopwatch:
            {
                var model = _document.Stopwatches.FirstOrDefault(s => s.Id == sel.Id);
                if (model == null) return false;
                payload = new WidgetClipboardPayload(nameof(WidgetKind.Stopwatch), null, model, null);
                var sb = new StringBuilder();
                sb.AppendLine($"{(string.IsNullOrWhiteSpace(model.Title) ? "Stopwatch" : model.Title)}: {FormatElapsed(model.GetEffectiveElapsedMs())}");
                foreach (var r in model.Rounds)
                {
                    sb.AppendLine($"- {r.Name}: +{FormatElapsed(r.LapMs)} ({FormatElapsed(r.TotalMs)})");
                }
                plainText = sb.ToString().TrimEnd();
                break;
            }
            case WidgetKind.StopwatchResult:
            {
                var model = _document.StopwatchResults.FirstOrDefault(r => r.Id == sel.Id);
                if (model == null) return false;
                payload = new WidgetClipboardPayload(nameof(WidgetKind.StopwatchResult), null, null, model);
                var sb = new StringBuilder();
                sb.AppendLine($"{(string.IsNullOrWhiteSpace(model.Title) ? "Stopwatch Result" : model.Title)}: {FormatElapsed(model.TotalElapsedMs)}");
                foreach (var r in model.Rounds)
                {
                    sb.AppendLine($"- {r.Name}: +{FormatElapsed(r.LapMs)} ({FormatElapsed(r.TotalMs)})");
                }
                plainText = sb.ToString().TrimEnd();
                break;
            }
        }

        if (payload == null) return false;

        try
        {
            string json = JsonSerializer.Serialize(payload, ClipboardJsonOptions);
            var data = new DataObject();
            data.SetData(WidgetClipboardFormat, json);
            if (!string.IsNullOrEmpty(plainText))
            {
                data.SetText(plainText);
            }
            Clipboard.SetDataObject(data, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool CutSelectedWidgetToClipboard()
    {
        if (!CopySelectedWidgetToClipboard()) return false;
        return DeleteSelectedWidget();
    }

    public bool DeleteSelectedWidget()
    {
        if (_document == null || _selectedWidget is not { } sel) return false;

        switch (sel.Kind)
        {
            case WidgetKind.TodoList:
            {
                var model = _document.TodoLists.FirstOrDefault(t => t.Id == sel.Id);
                if (model == null) return false;
                _document.TodoLists.Remove(model);
                if (_todoCards.Remove(model.Id, out var card)) Children.Remove(card);
                break;
            }
            case WidgetKind.Stopwatch:
            {
                var model = _document.Stopwatches.FirstOrDefault(s => s.Id == sel.Id);
                if (model == null) return false;
                if (_stopwatchCards.Remove(model.Id, out var st))
                {
                    st.IsRunning = false;
                    Children.Remove(st.Card);
                }
                _document.Stopwatches.Remove(model);
                UpdateTickTimerRunningState();
                break;
            }
            case WidgetKind.StopwatchResult:
            {
                var model = _document.StopwatchResults.FirstOrDefault(r => r.Id == sel.Id);
                if (model == null) return false;
                _document.StopwatchResults.Remove(model);
                if (_resultCards.Remove(model.Id, out var card)) Children.Remove(card);
                break;
            }
            case WidgetKind.MediaItem:
            {
                var model = _document.MediaItems.FirstOrDefault(m => m.Id == sel.Id);
                if (model == null) return false;
                DisposeMediaItem(model.Id);
                _document.MediaItems.Remove(model);
                if (_mediaCards.Remove(model.Id, out var card)) Children.Remove(card);
                break;
            }
            default:
                return false;
        }

        _selectedWidget = null;
        DocumentModified?.Invoke();
        return true;
    }

    public bool DuplicateSelectedWidget()
    {
        if (_document == null || _selectedWidget is not { } sel) return false;
        FlushRunningStopwatchesToModels();

        const double offset = 28.0;
        switch (sel.Kind)
        {
            case WidgetKind.TodoList:
            {
                var src = _document.TodoLists.FirstOrDefault(t => t.Id == sel.Id);
                if (src == null) return false;
                var clone = CloneTodoList(src, src.X + offset, src.Y + offset, keepPinned: src.IsPinned,
                    pinnedX: src.PinnedScreenX + offset, pinnedY: src.PinnedScreenY + offset);
                _document.TodoLists.Add(clone);
                CreateTodoCard(clone);
                SelectWidget(WidgetKind.TodoList, clone.Id);
                FocusSelectedCard();
                SyncLayout();
                DocumentModified?.Invoke();
                return true;
            }
            case WidgetKind.Stopwatch:
            {
                var src = _document.Stopwatches.FirstOrDefault(s => s.Id == sel.Id);
                if (src == null) return false;
                var clone = CloneStopwatch(src, src.X + offset, src.Y + offset, keepPinned: src.IsPinned,
                    pinnedX: src.PinnedScreenX + offset, pinnedY: src.PinnedScreenY + offset);
                _document.Stopwatches.Add(clone);
                CreateStopwatchCard(clone);
                SelectWidget(WidgetKind.Stopwatch, clone.Id);
                FocusSelectedCard();
                SyncLayout();
                DocumentModified?.Invoke();
                return true;
            }
            case WidgetKind.StopwatchResult:
            {
                var src = _document.StopwatchResults.FirstOrDefault(r => r.Id == sel.Id);
                if (src == null) return false;
                var clone = CloneStopwatchResult(src, src.X + offset, src.Y + offset, keepPinned: src.IsPinned,
                    pinnedX: src.PinnedScreenX + offset, pinnedY: src.PinnedScreenY + offset);
                _document.StopwatchResults.Add(clone);
                CreateStopwatchResultCard(clone);
                SelectWidget(WidgetKind.StopwatchResult, clone.Id);
                FocusSelectedCard();
                SyncLayout();
                DocumentModified?.Invoke();
                return true;
            }
            default:
                return false;
        }
    }

    public bool CanPasteWidgetFromClipboard()
    {
        try
        {
            return Clipboard.ContainsData(WidgetClipboardFormat);
        }
        catch
        {
            return false;
        }
    }

    public bool PasteWidgetFromClipboard(Point? targetWorldPoint = null)
    {
        if (_document == null || _camera == null) return false;

        string? json;
        try
        {
            if (!Clipboard.ContainsData(WidgetClipboardFormat)) return false;
            json = Clipboard.GetData(WidgetClipboardFormat) as string;
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(json)) return false;

        WidgetClipboardPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<WidgetClipboardPayload>(json, ClipboardJsonOptions);
        }
        catch
        {
            return false;
        }
        if (payload == null) return false;

        double targetX, targetY;
        if (targetWorldPoint is Point wp)
        {
            targetX = Math.Max(10.0, wp.X);
            targetY = Math.Max(10.0, wp.Y);
        }
        else
        {
            double sx = ActualWidth > 120 ? ActualWidth * 0.5 : 420.0;
            double sy = ActualHeight > 120 ? ActualHeight * 0.5 : 280.0;
            var (wx, wy) = _camera.ScreenToWorld(sx, sy);
            targetX = Math.Max(20.0, wx - 120.0);
            targetY = Math.Max(20.0, wy - 80.0);
        }

        if (payload.Kind == nameof(WidgetKind.TodoList) && payload.TodoList != null)
        {
            var clone = CloneTodoList(payload.TodoList, targetX, targetY, keepPinned: false, 0, 0);
            _document.TodoLists.Add(clone);
            CreateTodoCard(clone);
            SelectWidget(WidgetKind.TodoList, clone.Id);
            FocusSelectedCard();
            SyncLayout();
            DocumentModified?.Invoke();
            return true;
        }

        if (payload.Kind == nameof(WidgetKind.Stopwatch) && payload.Stopwatch != null)
        {
            var clone = CloneStopwatch(payload.Stopwatch, targetX, targetY, keepPinned: false, 0, 0);
            _document.Stopwatches.Add(clone);
            CreateStopwatchCard(clone);
            SelectWidget(WidgetKind.Stopwatch, clone.Id);
            FocusSelectedCard();
            SyncLayout();
            DocumentModified?.Invoke();
            return true;
        }

        if (payload.Kind == nameof(WidgetKind.StopwatchResult) && payload.StopwatchResult != null)
        {
            var clone = CloneStopwatchResult(payload.StopwatchResult, targetX, targetY, keepPinned: false, 0, 0);
            _document.StopwatchResults.Add(clone);
            CreateStopwatchResultCard(clone);
            SelectWidget(WidgetKind.StopwatchResult, clone.Id);
            FocusSelectedCard();
            SyncLayout();
            DocumentModified?.Invoke();
            return true;
        }

        return false;
    }

    private static CanvasTodoList CloneTodoList(CanvasTodoList src, double x, double y, bool keepPinned, double pinnedX, double pinnedY)
    {
        return new CanvasTodoList
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = src.Title,
            X = Math.Max(0.0, x),
            Y = Math.Max(0.0, y),
            Width = src.Width,
            Height = src.Height,
            IsPinned = keepPinned,
            PinnedScreenX = Math.Max(4.0, pinnedX),
            PinnedScreenY = Math.Max(4.0, pinnedY),
            PinnedScale = src.PinnedScale,
            ContentScale = src.ContentScale,
            Items = src.Items.Select(i => new TodoListItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Text = i.Text,
                IsChecked = i.IsChecked
            }).ToList()
        };
    }

    private static CanvasStopwatch CloneStopwatch(CanvasStopwatch src, double x, double y, bool keepPinned, double pinnedX, double pinnedY)
    {
        return new CanvasStopwatch
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = src.Title,
            X = Math.Max(0.0, x),
            Y = Math.Max(0.0, y),
            Width = src.Width,
            Height = src.Height,
            IsPinned = keepPinned,
            PinnedScreenX = Math.Max(4.0, pinnedX),
            PinnedScreenY = Math.Max(4.0, pinnedY),
            PinnedScale = src.PinnedScale,
            ContentScale = src.ContentScale,
            ElapsedMs = src.GetEffectiveElapsedMs(),
            IsRunning = false,
            RunStartUtcTicks = 0,
            Rounds = src.Rounds.Select(r => new StopwatchRound
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = r.Name,
                LapMs = r.LapMs,
                TotalMs = r.TotalMs
            }).ToList()
        };
    }

    private static CanvasStopwatchResult CloneStopwatchResult(CanvasStopwatchResult src, double x, double y, bool keepPinned, double pinnedX, double pinnedY)
    {
        return new CanvasStopwatchResult
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = src.Title,
            X = Math.Max(0.0, x),
            Y = Math.Max(0.0, y),
            Width = src.Width,
            Height = src.Height,
            IsPinned = keepPinned,
            PinnedScreenX = Math.Max(4.0, pinnedX),
            PinnedScreenY = Math.Max(4.0, pinnedY),
            PinnedScale = src.PinnedScale,
            ContentScale = src.ContentScale,
            TotalElapsedMs = src.TotalElapsedMs,
            RecordedAtUtc = src.RecordedAtUtc,
            Rounds = src.Rounds.Select(r => new StopwatchRound
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = r.Name,
                LapMs = r.LapMs,
                TotalMs = r.TotalMs
            }).ToList()
        };
    }

    public bool FlushRunningStopwatchesToModels()
    {
        bool mutatedLegacy = false;
        foreach (var st in _stopwatchCards.Values)
        {
            // While running, Model.ElapsedMs MUST remain the frozen base accumulated before Model.RunStartUtcTicks
            // so auto-save, page switching, and multi-device sync NEVER double-count elapsed time!
            // Only repair legacy running stopwatches that somehow lack RunStartUtcTicks.
            if (st.IsRunning && st.Model.RunStartUtcTicks <= 0)
            {
                st.Model.ElapsedMs = st.CurrentElapsedMs;
                st.Model.RunStartUtcTicks = DateTime.UtcNow.Ticks;
                st.BaseElapsedMs = st.Model.ElapsedMs;
                st.RunStartTimestamp = Stopwatch.GetTimestamp();
                mutatedLegacy = true;
            }
        }
        return mutatedLegacy;
    }

    public void AddTodoListAtViewportCenter()
    {
        if (_document == null || _camera == null) return;

        double sx = ActualWidth > 120 ? ActualWidth * 0.5 : 420.0;
        double sy = ActualHeight > 120 ? ActualHeight * 0.5 : 280.0;
        var (wx, wy) = _camera.ScreenToWorld(sx, sy);

        double w = Math.Clamp(SafePositive(DefaultTodoWidth, 280.0), 210.0, 760.0);
        double h = Math.Clamp(SafePositive(DefaultTodoHeight, 240.0), 155.0, 760.0);
        double scale = Math.Clamp(SafeScale(DefaultTodoContentScale), MinContentScale, MaxContentScale);
        double visualW = w * scale;
        double visualH = h * scale;
        double zoom = Math.Max(0.15, _camera.Zoom);

        var model = new CanvasTodoList
        {
            Title = "To-Do List",
            X = Math.Max(20.0, wx - (visualW * 0.5)),
            Y = Math.Max(20.0, wy - (visualH * 0.5)),
            Width = w,
            Height = h,
            IsPinned = false,
            PinnedScreenX = Math.Max(16.0, sx - (visualW * zoom * 0.5)),
            PinnedScreenY = Math.Max(16.0, sy - (visualH * zoom * 0.5)),
            PinnedScale = zoom * scale,
            ContentScale = scale,
            Items =
            [
                new TodoListItem { Text = "First task", IsChecked = false }
            ]
        };
        _document.TodoLists.Add(model);
        CreateTodoCard(model);
        SyncLayout();
        DocumentModified?.Invoke();
    }

    public void AddStopwatchAtViewportCenter()
    {
        if (_document == null || _camera == null) return;

        double sx = ActualWidth > 120 ? ActualWidth * 0.5 : 420.0;
        double sy = ActualHeight > 120 ? ActualHeight * 0.5 : 280.0;
        var (wx, wy) = _camera.ScreenToWorld(sx, sy);

        double w = Math.Clamp(SafePositive(DefaultStopwatchWidth, 236.0), 180.0, 760.0);
        double h = Math.Clamp(SafePositive(DefaultStopwatchHeight, 126.0), 104.0, 760.0);
        double scale = Math.Clamp(SafeScale(DefaultStopwatchContentScale), MinContentScale, MaxContentScale);
        double visualW = w * scale;
        double visualH = h * scale;
        double zoom = Math.Max(0.15, _camera.Zoom);

        var model = new CanvasStopwatch
        {
            Title = "Stopwatch",
            X = Math.Max(20.0, wx - (visualW * 0.5)),
            Y = Math.Max(20.0, wy - (visualH * 0.5)),
            Width = w,
            Height = h,
            IsPinned = false,
            PinnedScreenX = Math.Max(16.0, sx - (visualW * zoom * 0.5)),
            PinnedScreenY = Math.Max(16.0, sy - (visualH * zoom * 0.5)),
            PinnedScale = zoom * scale,
            ContentScale = scale,
            ElapsedMs = 0
        };
        _document.Stopwatches.Add(model);
        CreateStopwatchCard(model);
        SyncLayout();
        DocumentModified?.Invoke();
    }

    private static double SafeScale(double v) => v <= 0.05 || double.IsNaN(v) || double.IsInfinity(v) ? 1.0 : v;
    private static double SafePositive(double v, double fallback) => v <= 0.0 || double.IsNaN(v) || double.IsInfinity(v) ? fallback : v;

    public void OffsetPinnedWidgetsBy(double dx, double dy)
    {
        if (_document == null || (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)) return;

        bool anyPinned = false;
        foreach (var model in _document.TodoLists)
        {
            if (!model.IsPinned) continue;
            model.PinnedScreenX = Math.Max(4.0, model.PinnedScreenX + dx);
            model.PinnedScreenY = Math.Max(4.0, model.PinnedScreenY + dy);
            anyPinned = true;
        }
        foreach (var model in _document.Stopwatches)
        {
            if (!model.IsPinned) continue;
            model.PinnedScreenX = Math.Max(4.0, model.PinnedScreenX + dx);
            model.PinnedScreenY = Math.Max(4.0, model.PinnedScreenY + dy);
            anyPinned = true;
        }
        foreach (var model in _document.StopwatchResults)
        {
            if (!model.IsPinned) continue;
            model.PinnedScreenX = Math.Max(4.0, model.PinnedScreenX + dx);
            model.PinnedScreenY = Math.Max(4.0, model.PinnedScreenY + dy);
            anyPinned = true;
        }

        if (anyPinned)
        {
            SyncLayout();
        }
    }

    public void SyncLayout()
    {
        if (_document == null || _camera == null) return;

        double zoom = Math.Max(0.15, _camera.Zoom);

        foreach (var model in _document.TodoLists)
        {
            if (!_todoCards.TryGetValue(model.Id, out var card)) continue;
            card.Width = Math.Max(210.0, model.Width);
            card.Height = Math.Max(155.0, model.Height);

            if (model.IsPinned)
            {
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                double clampedX = ActualWidth > 40
                    ? Math.Clamp(model.PinnedScreenX, 4.0, Math.Max(4.0, ActualWidth - 48.0))
                    : Math.Max(4.0, model.PinnedScreenX);
                double clampedY = ActualHeight > 40
                    ? Math.Clamp(model.PinnedScreenY, 4.0, Math.Max(4.0, ActualHeight - 40.0))
                    : Math.Max(4.0, model.PinnedScreenY);
                SetLeft(card, clampedX);
                SetTop(card, clampedY);
                card.RenderTransform = new ScaleTransform(pinnedScale, pinnedScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 200);
            }
            else
            {
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                double effScale = zoom * contentScale;
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                SetLeft(card, sx);
                SetTop(card, sy);
                card.RenderTransform = new ScaleTransform(effScale, effScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 100);
            }
        }

        foreach (var model in _document.Stopwatches)
        {
            if (!_stopwatchCards.TryGetValue(model.Id, out var st)) continue;
            var card = st.Card;
            card.Width = Math.Max(180.0, model.Width);
            card.Height = Math.Max(104.0, model.Height);
            UpdateStopwatchControlsScale(st, card.Width, card.Height);

            if (model.IsPinned)
            {
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                double clampedX = ActualWidth > 40
                    ? Math.Clamp(model.PinnedScreenX, 4.0, Math.Max(4.0, ActualWidth - 48.0))
                    : Math.Max(4.0, model.PinnedScreenX);
                double clampedY = ActualHeight > 40
                    ? Math.Clamp(model.PinnedScreenY, 4.0, Math.Max(4.0, ActualHeight - 40.0))
                    : Math.Max(4.0, model.PinnedScreenY);
                SetLeft(card, clampedX);
                SetTop(card, clampedY);
                card.RenderTransform = new ScaleTransform(pinnedScale, pinnedScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 200);
            }
            else
            {
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                double effScale = zoom * contentScale;
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                SetLeft(card, sx);
                SetTop(card, sy);
                card.RenderTransform = new ScaleTransform(effScale, effScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 100);
            }
        }

        foreach (var model in _document.StopwatchResults)
        {
            if (!_resultCards.TryGetValue(model.Id, out var card)) continue;
            card.Width = Math.Max(210.0, model.Width);
            card.Height = Math.Max(130.0, model.Height);

            if (model.IsPinned)
            {
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                double clampedX = ActualWidth > 40
                    ? Math.Clamp(model.PinnedScreenX, 4.0, Math.Max(4.0, ActualWidth - 48.0))
                    : Math.Max(4.0, model.PinnedScreenX);
                double clampedY = ActualHeight > 40
                    ? Math.Clamp(model.PinnedScreenY, 4.0, Math.Max(4.0, ActualHeight - 40.0))
                    : Math.Max(4.0, model.PinnedScreenY);
                SetLeft(card, clampedX);
                SetTop(card, clampedY);
                card.RenderTransform = new ScaleTransform(pinnedScale, pinnedScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 200);
            }
            else
            {
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                double effScale = zoom * contentScale;
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                SetLeft(card, sx);
                SetTop(card, sy);
                card.RenderTransform = new ScaleTransform(effScale, effScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 100);
            }
        }

        foreach (var model in _document.MediaItems)
        {
            if (!_mediaCards.TryGetValue(model.Id, out var card)) continue;
            card.Width = Math.Max(260.0, model.Width);
            card.Height = Math.Max(model.Kind == MediaItemKind.Audio ? 110.0 : 200.0, model.Height);

            if (model.IsPinned)
            {
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                double clampedX = ActualWidth > 40
                    ? Math.Clamp(model.PinnedScreenX, 4.0, Math.Max(4.0, ActualWidth - 48.0))
                    : Math.Max(4.0, model.PinnedScreenX);
                double clampedY = ActualHeight > 40
                    ? Math.Clamp(model.PinnedScreenY, 4.0, Math.Max(4.0, ActualHeight - 40.0))
                    : Math.Max(4.0, model.PinnedScreenY);
                SetLeft(card, clampedX);
                SetTop(card, clampedY);
                card.RenderTransform = new ScaleTransform(pinnedScale, pinnedScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 200);
            }
            else
            {
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                double effScale = zoom * contentScale;
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                SetLeft(card, sx);
                SetTop(card, sy);
                card.RenderTransform = new ScaleTransform(effScale, effScale);
                card.RenderTransformOrigin = new Point(0, 0);
                Panel.SetZIndex(card, 100);
            }
        }
    }

    /// <summary>
    /// Returns true if <paramref name="canvasLocalPt"/> lies inside any interactive widget card
    /// (used by InfiniteCanvasControl so pen/touch/mouse interactions go to the widget instead of drawing).
    /// </summary>
    public bool HitTestPoint(Visual referenceVisual, Point canvasLocalPt)
    {
        if (Children.Count == 0) return false;

        foreach (UIElement child in Children)
        {
            if (child is not FrameworkElement fe || fe.Visibility != Visibility.Visible || fe.ActualWidth <= 0 || fe.ActualHeight <= 0)
            {
                continue;
            }
            try
            {
                var pt = referenceVisual.TransformToVisual(fe).Transform(canvasLocalPt);
                if (pt.X >= -4 && pt.Y >= -4 && pt.X <= fe.ActualWidth + 4 && pt.Y <= fe.ActualHeight + 4)
                {
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private void DisposeMediaItem(string id)
    {
        if (_mediaDisposersById.Remove(id, out var dispose))
        {
            try { dispose(); } catch { }
        }
    }

    private void RebuildAllWidgets()
    {
        foreach (var dispose in _mediaDisposersById.Values)
        {
            try { dispose(); } catch { }
        }
        _mediaDisposersById.Clear();
        Children.Clear();
        _todoCards.Clear();
        _stopwatchCards.Clear();
        _resultCards.Clear();
        _mediaCards.Clear();

        if (_document == null) return;

        foreach (var todo in _document.TodoLists)
        {
            CreateTodoCard(todo);
        }

        foreach (var sw in _document.Stopwatches)
        {
            CreateStopwatchCard(sw);
        }

        foreach (var res in _document.StopwatchResults)
        {
            CreateStopwatchResultCard(res);
        }

        foreach (var media in _document.MediaItems)
        {
            CreateMediaCard(media);
        }
    }

    public void AddMediaItemAtViewportCenter(CanvasMediaItem item)
    {
        if (_document == null || _camera == null) return;
        var (cx, cy) = _camera.ScreenToWorld(Math.Max(140, ActualWidth * 0.5), Math.Max(120, ActualHeight * 0.45));
        item.X = Math.Max(20, cx - (item.Width * 0.5));
        item.Y = Math.Max(20, cy - (item.Height * 0.5));
        _document.MediaItems.Add(item);
        CreateMediaCard(item);
        SelectWidget(WidgetKind.MediaItem, item.Id);
        SyncLayout();
        DocumentModified?.Invoke();
    }

    private void CreateMediaCard(CanvasMediaItem model)
    {
        var card = new Border
        {
            Width = Math.Max(260.0, model.Width),
            Height = Math.Max(model.Kind == MediaItemKind.Audio ? 110.0 : 200.0, model.Height),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.25),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.24
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, model.IsPinned ? "OneNotePurpleBorder" : "BorderDark");
        WireCardSelection(card, WidgetKind.MediaItem, model.Id);

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header bar (draggable)
        var headerBorder = new Border
        {
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            Padding = new Thickness(10, 6, 8, 6),
            Cursor = Cursors.SizeAll
        };
        headerBorder.SetResourceReference(Border.BackgroundProperty, "BgRibbon");

        var headerDock = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnClose = new Button
        {
            Content = "✕",
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            FontSize = 11,
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            ToolTip = "Remove"
        };
        btnClose.Click += (_, _) =>
        {
            if (_document != null)
            {
                DisposeMediaItem(model.Id);
                _document.MediaItems.Remove(model);
                if (_mediaCards.Remove(model.Id, out var c)) Children.Remove(c);
                DocumentModified?.Invoke();
            }
        };
        rightBtns.Children.Add(btnClose);
        DockPanel.SetDock(rightBtns, Dock.Right);
        headerDock.Children.Add(rightBtns);

        string icon = model.Kind switch
        {
            MediaItemKind.YouTube => "▶",
            MediaItemKind.Audio => "🎵",
            _ => "🎬"
        };
        var titleLbl = new TextBlock
        {
            Text = $"{icon}  {(string.IsNullOrWhiteSpace(model.Title) ? model.FileName : model.Title)}",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        headerDock.Children.Add(titleLbl);
        headerBorder.Child = headerDock;
        Grid.SetRow(headerBorder, 0);
        rootGrid.Children.Add(headerBorder);

        // Drag support on header
        bool dragging = false;
        Point dragStartScreen = default;
        double startX = 0, startY = 0;
        headerBorder.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Button) return;
            dragging = true;
            dragStartScreen = e.GetPosition(this);
            startX = model.IsPinned ? model.PinnedScreenX : model.X;
            startY = model.IsPinned ? model.PinnedScreenY : model.Y;
            headerBorder.CaptureMouse();
            e.Handled = true;
        };
        headerBorder.MouseMove += (_, e) =>
        {
            if (!dragging || _camera == null) return;
            var cur = e.GetPosition(this);
            double dx = cur.X - dragStartScreen.X;
            double dy = cur.Y - dragStartScreen.Y;
            if (model.IsPinned)
            {
                model.PinnedScreenX = startX + dx;
                model.PinnedScreenY = startY + dy;
            }
            else
            {
                model.X = startX + dx / Math.Max(0.15, _camera.Zoom);
                model.Y = startY + dy / Math.Max(0.15, _camera.Zoom);
            }
            SyncLayout();
        };
        headerBorder.MouseLeftButtonUp += (_, _) =>
        {
            if (!dragging) return;
            dragging = false;
            headerBorder.ReleaseMouseCapture();
            DocumentModified?.Invoke();
        };

        // Body content by media kind
        var bodyHost = new Grid { Margin = new Thickness(8, 6, 8, 8) };
        Grid.SetRow(bodyHost, 1);

        if (model.Kind == MediaItemKind.YouTube)
        {
            // Inline embedded WebView2 YouTube player (views directly like an inserted video!)
            var ytDock = new DockPanel();
            var footerBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };

            var btnBrowser = new Button
            {
                Content = "🌐 Browser",
                Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
                Padding = new Thickness(8, 2, 8, 2),
                Height = 24,
                FontSize = 11
            };
            btnBrowser.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(model.SourceUrl) { UseShellExecute = true }); } catch { }
            };

            DockPanel.SetDock(btnBrowser, Dock.Right);
            footerBar.Children.Add(btnBrowser);

            var urlTxt = new TextBlock
            {
                Text = model.SourceUrl,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            urlTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            footerBar.Children.Add(urlTxt);

            DockPanel.SetDock(footerBar, Dock.Bottom);
            ytDock.Children.Add(footerBar);

            var webView = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.Black
            };
            var videoFrame = new Border
            {
                Background = Brushes.Black,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Child = webView
            };
            ytDock.Children.Add(videoFrame);

            // Right-click menu on the YouTube card header/footer: Change Link, Open in Browser, Remove
            var ytCtx = new ContextMenu();
            if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style dmStyle) ytCtx.Style = dmStyle;
            var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;
            var miChangeLink = new MenuItem { Header = "🔗 Change YouTube Link...", Style = itemStyle };
            miChangeLink.Click += async (_, _) =>
            {
                var ownerWin = Window.GetWindow(this);
                string? nextUrl = AppDialog.PromptText(
                    ownerWin,
                    "Change YouTube Link",
                    "Paste a YouTube video link (youtube.com or youtu.be):",
                    model.SourceUrl);
                if (string.IsNullOrWhiteSpace(nextUrl)) return;
                nextUrl = nextUrl.Trim();
                model.SourceUrl = nextUrl;
                model.Title = YouTubeUrlHelper.TryExtractVideoId(nextUrl, out string newVidId)
                    ? $"YouTube ({newVidId})"
                    : "YouTube";
                urlTxt.Text = nextUrl;
                titleLbl.Text = $"▶  {model.Title}";
                DocumentModified?.Invoke();
                try { await YouTubeUrlHelper.NavigateYouTubeAsync(webView, nextUrl); } catch { }
            };
            var miOpenBrowser = new MenuItem { Header = "🌐 Open in Browser", Style = itemStyle };
            miOpenBrowser.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(model.SourceUrl) { UseShellExecute = true }); } catch { }
            };
            var miRemove = new MenuItem { Header = "Delete", Style = itemStyle };
            miRemove.Click += (_, _) =>
            {
                if (_document != null)
                {
                    DisposeMediaItem(model.Id);
                    _document.MediaItems.Remove(model);
                    if (_mediaCards.Remove(model.Id, out var c)) Children.Remove(c);
                    DocumentModified?.Invoke();
                }
            };
            ytCtx.Items.Add(miChangeLink);
            ytCtx.Items.Add(miOpenBrowser);
            ytCtx.Items.Add(new Separator());
            ytCtx.Items.Add(miRemove);
            AppLocalization.TranslateVisualTree(ytCtx);
            card.ContextMenu = ytCtx;

            bool webViewInitialized = false;
            Window? fullscreenWin = null;

            void RestoreFromFullscreen()
            {
                if (fullscreenWin == null) return;
                var win = fullscreenWin;
                fullscreenWin = null;
                win.Content = null;
                if (videoFrame.Child == null)
                {
                    videoFrame.Child = webView;
                }
                try { win.Close(); } catch { }
            }

            webView.Loaded += async (_, _) =>
            {
                if (webViewInitialized) return;
                webViewInitialized = true;
                try
                {
                    await YouTubeUrlHelper.NavigateYouTubeAsync(webView, model.SourceUrl);
                    if (webView.CoreWebView2 != null)
                    {
                        webView.CoreWebView2.ContainsFullScreenElementChanged += (_, _) =>
                        {
                            if (webView.CoreWebView2.ContainsFullScreenElement)
                            {
                                if (fullscreenWin != null) return;
                                videoFrame.Child = null;
                                fullscreenWin = new Window
                                {
                                    WindowStyle = WindowStyle.None,
                                    ResizeMode = ResizeMode.NoResize,
                                    WindowState = WindowState.Maximized,
                                    Topmost = true,
                                    Background = Brushes.Black,
                                    Content = webView
                                };
                                fullscreenWin.PreviewKeyDown += (_, ke) =>
                                {
                                    if (ke.Key == Key.Escape)
                                    {
                                        RestoreFromFullscreen();
                                    }
                                };
                                fullscreenWin.Closed += (_, _) => RestoreFromFullscreen();
                                fullscreenWin.Show();
                            }
                            else
                            {
                                RestoreFromFullscreen();
                            }
                        };
                    }
                }
                catch { }
            };

            _mediaDisposersById[model.Id] = () =>
            {
                RestoreFromFullscreen();
                try { webView.CoreWebView2?.Navigate("about:blank"); } catch { }
                try { webView.Dispose(); } catch { }
            };

            bodyHost.Children.Add(ytDock);
        }
        else
        {
            // Local Video or Audio file embedded in .notes
            string? cachedPath = !string.IsNullOrWhiteSpace(model.EmbeddedAssetId)
                ? ResolveEmbeddedMediaPath?.Invoke(model.EmbeddedAssetId, model.FileName)
                : null;

            var playerGrid = new DockPanel();
            var controlsBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var btnPlay = new Button
            {
                Content = "▶",
                Width = 30,
                Height = 26,
                Padding = new Thickness(0),
                Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
                Margin = new Thickness(0, 0, 6, 0)
            };
            var lblTime = new TextBlock
            {
                Text = "00:00",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0)
            };
            lblTime.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            var slider = new Slider { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };

            DockPanel.SetDock(btnPlay, Dock.Left);
            if (model.Kind == MediaItemKind.Video && !string.IsNullOrWhiteSpace(cachedPath))
            {
                var btnPopOut = new Button
                {
                    Content = "⤢",
                    Width = 26,
                    Height = 26,
                    Padding = new Thickness(0),
                    Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
                    ToolTip = "Open in External Video Viewer"
                };
                btnPopOut.Click += (_, _) =>
                {
                    var viewer = new ExternalVideoViewerWindow(model.Title, cachedPath, isLocalFile: true);
                    viewer.Show();
                };
                DockPanel.SetDock(btnPopOut, Dock.Right);
                controlsBar.Children.Add(btnPopOut);
            }
            DockPanel.SetDock(lblTime, Dock.Right);
            controlsBar.Children.Add(btnPlay);
            controlsBar.Children.Add(lblTime);
            controlsBar.Children.Add(slider);

            DockPanel.SetDock(controlsBar, Dock.Bottom);
            playerGrid.Children.Add(controlsBar);

            var mediaEl = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop,
                Stretch = Stretch.Uniform,
                ScrubbingEnabled = true
            };
            if (!string.IsNullOrWhiteSpace(cachedPath) && System.IO.File.Exists(cachedPath))
            {
                mediaEl.Source = new Uri(cachedPath, UriKind.Absolute);
            }

            if (model.Kind == MediaItemKind.Video)
            {
                var videoFrame = new Border
                {
                    Background = Brushes.Black,
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    Child = mediaEl
                };
                playerGrid.Children.Add(videoFrame);
            }
            else
            {
                // Audio card keeps hidden MediaElement for playback + clean audio label
                mediaEl.Width = 1;
                mediaEl.Height = 1;
                var audioPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                audioPanel.Children.Add(mediaEl);
                var audioName = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cachedPath) ? "Audio file not found" : model.FileName,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                audioName.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
                audioPanel.Children.Add(audioName);
                playerGrid.Children.Add(audioPanel);
            }

            bool isPlaying = false;
            bool scrubbing = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (_, _) =>
            {
                if (mediaEl.NaturalDuration.HasTimeSpan)
                {
                    slider.Maximum = Math.Max(1.0, mediaEl.NaturalDuration.TimeSpan.TotalSeconds);
                    if (!scrubbing) slider.Value = mediaEl.Position.TotalSeconds;
                    lblTime.Text = $"{mediaEl.Position:mm\\:ss} / {mediaEl.NaturalDuration.TimeSpan:mm\\:ss}";
                }
            };
            mediaEl.MediaEnded += (_, _) =>
            {
                isPlaying = false;
                btnPlay.Content = "▶";
                timer.Stop();
                mediaEl.Position = TimeSpan.Zero;
                slider.Value = 0;
            };
            slider.PreviewMouseLeftButtonDown += (_, _) => scrubbing = true;
            slider.PreviewMouseLeftButtonUp += (_, _) =>
            {
                scrubbing = false;
                if (mediaEl.NaturalDuration.HasTimeSpan)
                {
                    mediaEl.Position = TimeSpan.FromSeconds(slider.Value);
                }
            };
            btnPlay.Click += (_, _) =>
            {
                if (mediaEl.Source == null) return;
                if (isPlaying)
                {
                    mediaEl.Pause();
                    isPlaying = false;
                    btnPlay.Content = "▶";
                    timer.Stop();
                }
                else
                {
                    mediaEl.Play();
                    isPlaying = true;
                    btnPlay.Content = "⏸";
                    timer.Start();
                }
            };

            _mediaDisposersById[model.Id] = () =>
            {
                timer.Stop();
                try { mediaEl.Stop(); mediaEl.Close(); mediaEl.Source = null; } catch { }
            };

            bodyHost.Children.Add(playerGrid);
        }

        // Bottom-right resize grip
        var grip = new Border
        {
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            Background = Brushes.Transparent
        };
        bool resizing = false;
        Point resizeStart = default;
        double startW = 0, startH = 0;
        grip.MouseLeftButtonDown += (_, e) =>
        {
            resizing = true;
            resizeStart = e.GetPosition(this);
            startW = model.Width;
            startH = model.Height;
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (_, e) =>
        {
            if (!resizing || _camera == null) return;
            var cur = e.GetPosition(this);
            double scale = model.IsPinned ? SafeScale(model.PinnedScale) : Math.Max(0.15, _camera.Zoom * SafeScale(model.ContentScale));
            model.Width = Math.Clamp(startW + (cur.X - resizeStart.X) / scale, 260, 1200);
            model.Height = Math.Clamp(startH + (cur.Y - resizeStart.Y) / scale, model.Kind == MediaItemKind.Audio ? 110 : 200, 900);
            SyncLayout();
        };
        grip.MouseLeftButtonUp += (_, _) =>
        {
            if (!resizing) return;
            resizing = false;
            grip.ReleaseMouseCapture();
            DocumentModified?.Invoke();
        };

        rootGrid.Children.Add(bodyHost);
        Grid.SetRow(grip, 1);
        rootGrid.Children.Add(grip);

        card.Child = rootGrid;
        _mediaCards[model.Id] = card;
        Children.Add(card);
    }

    // ==================== TO-DO LIST WIDGET ====================

    private void CreateTodoCard(CanvasTodoList model)
    {
        var card = new Border
        {
            Width = Math.Max(210.0, model.Width),
            Height = Math.Max(155.0, model.Height),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.25),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.24
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, model.IsPinned ? "OneNotePurpleBorder" : "BorderDark");
        WireCardSelection(card, WidgetKind.TodoList, model.Id);

        // Ctrl + MouseWheel over the To-Do card scales content size smoothly!
        card.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
            AdjustTodoScale(model, factor);
            e.Handled = true;
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });

        // Header bar (draggable)
        var header = new Border
        {
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 6, 0),
            Cursor = Cursors.SizeAll
        };
        header.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(header, 0);

        var headerDock = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };

        var btnDelete = CreateThemedIconButton("✕", "Delete To-Do List", foregroundBrush: new SolidColorBrush(Color.FromRgb(239, 68, 68)));
        DockPanel.SetDock(btnDelete, Dock.Right);
        btnDelete.Click += (_, _) =>
        {
            if (_document == null) return;
            if (_selectedWidget is { Kind: WidgetKind.TodoList } s && s.Id == model.Id) _selectedWidget = null;
            _document.TodoLists.Remove(model);
            _todoCards.Remove(model.Id);
            Children.Remove(card);
            DocumentModified?.Invoke();
        };

        var btnPin = CreateThemedIconButton("📌", "Pin to screen (stays in place when scrolling)");
        btnPin.Margin = new Thickness(0, 0, 2, 0);
        DockPanel.SetDock(btnPin, Dock.Right);

        var btnScaleUp = CreateThemedIconButton("A+", "Larger content size", width: 24, fontSize: 10.5);
        btnScaleUp.Margin = new Thickness(0, 0, 2, 0);
        DockPanel.SetDock(btnScaleUp, Dock.Right);
        btnScaleUp.Click += (_, _) => AdjustTodoScale(model, 1.14);

        var btnScaleDown = CreateThemedIconButton("A−", "Smaller content size", width: 24, fontSize: 10.5);
        btnScaleDown.Margin = new Thickness(2, 0, 1, 0);
        DockPanel.SetDock(btnScaleDown, Dock.Right);
        btnScaleDown.Click += (_, _) => AdjustTodoScale(model, 1.0 / 1.14);

        // Progress badge pill
        var txtProgress = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        txtProgress.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");

        var progressPill = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = txtProgress
        };
        progressPill.SetResourceReference(Border.BackgroundProperty, "AccentOutlineBg");
        DockPanel.SetDock(progressPill, Dock.Right);

        var gripIcon = new TextBlock
        {
            Text = "⋮⋮",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Opacity = 0.65
        };
        gripIcon.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        DockPanel.SetDock(gripIcon, Dock.Left);

        var txtTitle = new TextBox
        {
            Text = model.Title,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = true,
            IsHitTestVisible = false,
            ToolTip = "Double-click header to rename"
        };
        txtTitle.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        txtTitle.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        txtTitle.TextChanged += (_, _) =>
        {
            model.Title = txtTitle.Text;
            DocumentModified?.Invoke();
        };
        txtTitle.KeyDown += (_, ke) =>
        {
            if (ke.Key is Key.Enter or Key.Escape)
            {
                txtTitle.IsReadOnly = true;
                txtTitle.IsHitTestVisible = false;
                card.Focus();
                Keyboard.Focus(card);
                ke.Handled = true;
            }
        };
        txtTitle.LostKeyboardFocus += (_, _) =>
        {
            txtTitle.IsReadOnly = true;
            txtTitle.IsHitTestVisible = false;
        };
        header.MouseLeftButtonDown += (_, me) =>
        {
            if (me.ClickCount == 2 && !IsInteractiveChild(me.OriginalSource as DependencyObject, header))
            {
                txtTitle.IsHitTestVisible = true;
                txtTitle.IsReadOnly = false;
                txtTitle.Focus();
                txtTitle.SelectAll();
                me.Handled = true;
            }
        };

        void UpdatePinVisual()
        {
            if (model.IsPinned)
            {
                btnPin.SetResourceReference(Button.BackgroundProperty, "AccentOutlineBg");
                btnPin.SetResourceReference(Button.ForegroundProperty, "OneNotePurple");
                btnPin.ToolTip = "Pinned to screen (stays in place when scrolling) — click to unpin";
                card.SetResourceReference(Border.BorderBrushProperty, "OneNotePurpleBorder");
            }
            else
            {
                btnPin.Background = Brushes.Transparent;
                btnPin.SetResourceReference(Button.ForegroundProperty, "TextMutedDark");
                btnPin.ToolTip = "Pin to screen (stays in place when scrolling)";
                card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
            }
        }

        UpdatePinVisual();

        btnPin.Click += (_, _) =>
        {
            if (_camera == null) return;
            double z = Math.Max(0.15, _camera.Zoom);
            if (!model.IsPinned)
            {
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                model.PinnedScreenX = Math.Max(4.0, sx);
                model.PinnedScreenY = Math.Max(4.0, sy);
                model.PinnedScale = z * contentScale;
                model.IsPinned = true;
            }
            else
            {
                var (wx, wy) = _camera.ScreenToWorld(model.PinnedScreenX, model.PinnedScreenY);
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                model.X = Math.Max(0.0, wx);
                model.Y = Math.Max(0.0, wy);
                model.ContentScale = Math.Clamp(pinnedScale / z, MinContentScale, MaxContentScale);
                model.IsPinned = false;
            }
            UpdatePinVisual();
            SyncLayout();
            DocumentModified?.Invoke();
        };

        headerDock.Children.Add(btnDelete);
        headerDock.Children.Add(btnPin);
        headerDock.Children.Add(btnScaleUp);
        headerDock.Children.Add(btnScaleDown);
        headerDock.Children.Add(progressPill);
        headerDock.Children.Add(gripIcon);
        headerDock.Children.Add(txtTitle);
        header.Child = headerDock;

        AttachWorldDragBehavior(
            header,
            getPos: () => (model.X, model.Y),
            setPos: (x, y) => { model.X = x; model.Y = y; },
            isPinned: () => model.IsPinned,
            getPinnedPos: () => (model.PinnedScreenX, model.PinnedScreenY),
            setPinnedPos: (sx, sy) => { model.PinnedScreenX = sx; model.PinnedScreenY = sy; },
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale));

        // Scrollable items list
        var itemsPanel = new StackPanel { Margin = new Thickness(10, 7, 10, 5) };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Content = itemsPanel
        };
        Grid.SetRow(scroll, 1);

        void UpdateProgress()
        {
            int done = model.Items.Count(i => i.IsChecked);
            txtProgress.Text = $"{done}/{model.Items.Count}";
        }

        void RebuildItems()
        {
            itemsPanel.Children.Clear();
            foreach (var item in model.Items)
            {
                var captured = item;
                var rowBorder = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(4, 3, 2, 3),
                    Margin = new Thickness(0, 1, 0, 1),
                    Background = Brushes.Transparent
                };

                var row = new DockPanel { LastChildFill = true };

                var cb = new CheckBox
                {
                    IsChecked = captured.IsChecked,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                    Cursor = Cursors.Hand
                };
                DockPanel.SetDock(cb, Dock.Left);

                var btnRemove = CreateThemedIconButton("✕", "Remove item", width: 20, height: 20, fontSize: 9.5);
                btnRemove.Opacity = 0.65;
                DockPanel.SetDock(btnRemove, Dock.Right);

                var tb = new TextBox
                {
                    Text = captured.Text,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = false,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    TextDecorations = captured.IsChecked ? TextDecorations.Strikethrough : null,
                    Opacity = captured.IsChecked ? 0.65 : 1.0
                };
                tb.SetResourceReference(TextBox.ForegroundProperty, captured.IsChecked ? "TextMutedDark" : "TextPrimaryDark");
                tb.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");

                cb.Checked += (_, _) =>
                {
                    captured.IsChecked = true;
                    tb.SetResourceReference(TextBox.ForegroundProperty, "TextMutedDark");
                    tb.TextDecorations = TextDecorations.Strikethrough;
                    tb.Opacity = 0.65;
                    UpdateProgress();
                    DocumentModified?.Invoke();
                };
                cb.Unchecked += (_, _) =>
                {
                    captured.IsChecked = false;
                    tb.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
                    tb.TextDecorations = null;
                    tb.Opacity = 1.0;
                    UpdateProgress();
                    DocumentModified?.Invoke();
                };
                tb.TextChanged += (_, _) =>
                {
                    captured.Text = tb.Text;
                    DocumentModified?.Invoke();
                };
                btnRemove.Click += (_, _) =>
                {
                    model.Items.Remove(captured);
                    RebuildItems();
                    DocumentModified?.Invoke();
                };

                row.Children.Add(cb);
                row.Children.Add(btnRemove);
                row.Children.Add(tb);
                rowBorder.Child = row;
                itemsPanel.Children.Add(rowBorder);
            }
            UpdateProgress();
        }

        RebuildItems();

        // Footer: Add new item input with placeholder + Accent Add button + resize grip
        var footerBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 6, 18, 7)
        };
        footerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(footerBorder, 2);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var inputContainer = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2)
        };
        inputContainer.SetResourceReference(Border.BackgroundProperty, "BgInputDark");
        inputContainer.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetColumn(inputContainer, 0);

        var inputGrid = new Grid();
        var placeholder = new TextBlock
        {
            Text = "Add a task...",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.55
        };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        var txtNewItem = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Type a task and press Enter"
        };
        txtNewItem.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        txtNewItem.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        txtNewItem.TextChanged += (_, _) =>
        {
            placeholder.Visibility = string.IsNullOrEmpty(txtNewItem.Text) ? Visibility.Visible : Visibility.Collapsed;
        };

        inputGrid.Children.Add(placeholder);
        inputGrid.Children.Add(txtNewItem);
        inputContainer.Child = inputGrid;

        var btnAdd = CreateRoundedActionButton("+", "Add task", minWidth: 28, height: 26, cornerRadius: 7, fontSize: 15);
        btnAdd.Margin = new Thickness(6, 0, 0, 0);
        btnAdd.SetResourceReference(Button.BackgroundProperty, "OneNotePurpleBorder");
        btnAdd.Foreground = Brushes.White;
        Grid.SetColumn(btnAdd, 1);

        void CommitNewItem()
        {
            string text = txtNewItem.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(text)) return;
            model.Items.Add(new TodoListItem { Text = text, IsChecked = false });
            txtNewItem.Text = string.Empty;
            RebuildItems();
            scroll.ScrollToEnd();
            DocumentModified?.Invoke();
        }

        btnAdd.Click += (_, _) => CommitNewItem();
        txtNewItem.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                CommitNewItem();
                ke.Handled = true;
            }
        };

        footer.Children.Add(inputContainer);
        footer.Children.Add(btnAdd);
        footerBorder.Child = footer;

        var resizeGrip = CreateResizeGrip();
        Grid.SetRow(resizeGrip, 2);
        AttachResizeBehavior(
            resizeGrip,
            getSize: () => (model.Width, model.Height),
            setSize: (w, h) => { model.Width = w; model.Height = h; },
            minW: 210,
            minH: 155,
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale),
            onResizeCompleted: (w, h) => RecordTodoDefaultSize(model, w, h));

        rootGrid.Children.Add(header);
        rootGrid.Children.Add(scroll);
        rootGrid.Children.Add(footerBorder);
        rootGrid.Children.Add(resizeGrip);

        card.Child = rootGrid;
        _todoCards[model.Id] = card;
        Children.Add(card);
    }

    private void AdjustTodoScale(CanvasTodoList model, double factor)
    {
        if (model.IsPinned)
        {
            double cur = Math.Clamp(SafeScale(model.PinnedScale), MinContentScale, MaxContentScale);
            model.PinnedScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        else
        {
            double cur = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
            model.ContentScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        RecordTodoDefaultSize(model, model.Width, model.Height);
        SyncLayout();
        DocumentModified?.Invoke();
    }

    private void RecordTodoDefaultSize(CanvasTodoList model, double width, double height)
    {
        double zoom = _camera != null ? Math.Max(0.15, _camera.Zoom) : 1.0;
        double contentScale = model.IsPinned
            ? Math.Clamp(SafeScale(model.PinnedScale) / zoom, MinContentScale, MaxContentScale)
            : Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);

        DefaultTodoWidth = Math.Clamp(width, 210.0, 760.0);
        DefaultTodoHeight = Math.Clamp(height, 155.0, 760.0);
        DefaultTodoContentScale = contentScale;
        TodoDefaultSizeChanged?.Invoke(DefaultTodoWidth, DefaultTodoHeight, DefaultTodoContentScale);
    }

    private void RecordStopwatchDefaultSize(CanvasStopwatch model, double width, double height)
    {
        double zoom = _camera != null ? Math.Max(0.15, _camera.Zoom) : 1.0;
        double contentScale = model.IsPinned
            ? Math.Clamp(SafeScale(model.PinnedScale) / zoom, MinContentScale, MaxContentScale)
            : Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);

        DefaultStopwatchWidth = Math.Clamp(width, 180.0, 760.0);
        DefaultStopwatchHeight = Math.Clamp(height, 104.0, 760.0);
        DefaultStopwatchContentScale = contentScale;
        StopwatchDefaultSizeChanged?.Invoke(DefaultStopwatchWidth, DefaultStopwatchHeight, DefaultStopwatchContentScale);
    }

    // ==================== STOPWATCH WIDGET ====================

    private void CreateStopwatchCard(CanvasStopwatch model)
    {
        var card = new Border
        {
            Width = Math.Max(180.0, model.Width),
            Height = Math.Max(104.0, model.Height),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.25),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.24
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, model.IsPinned ? "OneNotePurpleBorder" : "BorderDark");

        // Ctrl + MouseWheel over the Stopwatch card scales content size smoothly (down to same min size as To-Do List!)
        card.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
            AdjustStopwatchScale(model, factor);
            e.Handled = true;
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
        var timerRow = new RowDefinition { Height = model.Rounds.Count > 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) };
        rootGrid.RowDefinitions.Add(timerRow);
        var roundsRow = new RowDefinition { Height = model.Rounds.Count > 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0) };
        rootGrid.RowDefinitions.Add(roundsRow);
        var controlsRow = new RowDefinition { Height = new GridLength(40) };
        rootGrid.RowDefinitions.Add(controlsRow);

        // Header bar (draggable)
        var header = new Border
        {
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 6, 0),
            Cursor = Cursors.SizeAll
        };
        header.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(header, 0);

        var headerDock = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };

        var btnDelete = CreateThemedIconButton("✕", "Delete Stopwatch", foregroundBrush: new SolidColorBrush(Color.FromRgb(239, 68, 68)));
        DockPanel.SetDock(btnDelete, Dock.Right);

        var btnPin = CreateThemedIconButton("📌", "Pin to screen (stays in place when scrolling)");
        btnPin.Margin = new Thickness(0, 0, 2, 0);
        DockPanel.SetDock(btnPin, Dock.Right);

        var btnScaleUp = CreateThemedIconButton("A+", "Larger content size", width: 24, fontSize: 10.5);
        btnScaleUp.Margin = new Thickness(0, 0, 2, 0);
        DockPanel.SetDock(btnScaleUp, Dock.Right);
        btnScaleUp.Click += (_, _) => AdjustStopwatchScale(model, 1.14);

        var btnScaleDown = CreateThemedIconButton("A−", "Smaller content size", width: 24, fontSize: 10.5);
        btnScaleDown.Margin = new Thickness(2, 0, 1, 0);
        DockPanel.SetDock(btnScaleDown, Dock.Right);
        btnScaleDown.Click += (_, _) => AdjustStopwatchScale(model, 1.0 / 1.14);

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var statusDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184))
        };

        var txtHeader = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(model.Title) ? "Stopwatch" : model.Title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        txtHeader.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

        titleStack.Children.Add(statusDot);
        titleStack.Children.Add(txtHeader);

        headerDock.Children.Add(btnDelete);
        headerDock.Children.Add(btnPin);
        headerDock.Children.Add(btnScaleUp);
        headerDock.Children.Add(btnScaleDown);
        headerDock.Children.Add(titleStack);
        header.Child = headerDock;

        // Scalable timer readout (click to edit time when paused!)
        long initialElapsed = model.GetEffectiveElapsedMs();

        var timeText = new TextBlock
        {
            Text = FormatElapsed(initialElapsed),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontWeight = FontWeights.Bold,
            FontSize = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        timeText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

        var timeViewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(14, 5, 14, 2),
            Child = timeText,
            Cursor = model.IsRunning ? Cursors.Arrow : Cursors.IBeam,
            ToolTip = model.IsRunning ? null : "Click to edit time (e.g. 05:30, 1:02:15, or 90s)"
        };

        var timeEditBox = new TextBox
        {
            Text = FormatElapsed(initialElapsed),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontWeight = FontWeights.Bold,
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 4, 14, 4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(1.2),
            Visibility = Visibility.Collapsed
        };
        timeEditBox.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        timeEditBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        timeEditBox.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        timeEditBox.SetResourceReference(TextBox.BorderBrushProperty, "OneNotePurple");

        var timerHost = new Grid();
        timerHost.Children.Add(timeViewbox);
        timerHost.Children.Add(timeEditBox);
        Grid.SetRow(timerHost, 1);

        // Scrollable rounds/sections list (editable round names!)
        var roundsPanel = new StackPanel { Margin = new Thickness(10, 3, 10, 3) };
        var roundsBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Visibility = model.Rounds.Count > 0 ? Visibility.Visible : Visibility.Collapsed,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                PanningMode = PanningMode.VerticalOnly,
                Content = roundsPanel
            }
        };
        roundsBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(roundsBorder, 2);

        void RebuildRoundsUi()
        {
            roundsPanel.Children.Clear();
            bool hasRounds = model.Rounds.Count > 0;
            roundsBorder.Visibility = hasRounds ? Visibility.Visible : Visibility.Collapsed;
            timerRow.Height = hasRounds ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            roundsRow.Height = hasRounds ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            timeViewbox.MaxHeight = hasRounds
                ? Math.Clamp(card.Width * 0.22, 42.0, 92.0)
                : double.PositiveInfinity;
            timeViewbox.Margin = hasRounds
                ? new Thickness(14, 6, 14, 6)
                : new Thickness(14, 5, 14, 2);

            foreach (var round in model.Rounds)
            {
                var captured = round;
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 1.5, 0, 1.5) };

                var btnRemove = CreateThemedIconButton("✕", "Remove round", width: 18, height: 18, fontSize: 9);
                btnRemove.Opacity = 0.6;
                DockPanel.SetDock(btnRemove, Dock.Right);

                var timeBadge = new TextBlock
                {
                    Text = $"+{FormatElapsed(captured.LapMs)}  ({FormatElapsed(captured.TotalMs)})",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 4, 0)
                };
                timeBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
                DockPanel.SetDock(timeBadge, Dock.Right);

                var tbName = new TextBox
                {
                    Text = captured.Name,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    FontSize = 11.5,
                    FontWeight = FontWeights.Medium,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                tbName.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
                tbName.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
                tbName.TextChanged += (_, _) =>
                {
                    captured.Name = tbName.Text;
                    DocumentModified?.Invoke();
                };

                btnRemove.Click += (_, _) =>
                {
                    model.Rounds.Remove(captured);
                    RebuildRoundsUi();
                    DocumentModified?.Invoke();
                };

                row.Children.Add(btnRemove);
                row.Children.Add(timeBadge);
                row.Children.Add(tbName);
                roundsPanel.Children.Add(row);
            }
        }

        RebuildRoundsUi();

        // Controls row: Start/Pause + Round + Reset + Save Result
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 6)
        };
        Grid.SetRow(controls, 3);

        var btnStartPause = CreateRoundedActionButton(
            model.IsRunning ? AppLocalization.T("widget.pause") : AppLocalization.T("widget.start"),
            "Start or pause stopwatch",
            minWidth: 70, height: 27, cornerRadius: 13.5, fontSize: 11.5);
        btnStartPause.Margin = new Thickness(0, 0, 5, 0);
        btnStartPause.Background = model.IsRunning
            ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
            : new SolidColorBrush(Color.FromRgb(16, 185, 129));
        btnStartPause.Foreground = Brushes.White;

        var btnRound = CreateRoundedActionButton(AppLocalization.T("widget.round"), "Record a new round / section", minWidth: 64, height: 27, cornerRadius: 13.5, fontSize: 11.5);
        btnRound.Margin = new Thickness(0, 0, 5, 0);
        btnRound.SetResourceReference(Button.BackgroundProperty, "AccentOutlineBg");
        btnRound.SetResourceReference(Button.ForegroundProperty, "OneNotePurple");
        btnRound.Visibility = model.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        var btnReset = CreateRoundedActionButton(AppLocalization.T("widget.reset"), "Reset stopwatch and rounds to zero", minWidth: 62, height: 27, cornerRadius: 13.5, fontSize: 11.5);
        btnReset.Margin = new Thickness(0, 0, 5, 0);
        btnReset.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        btnReset.Foreground = Brushes.White;

        var btnSaveResult = CreateRoundedActionButton(AppLocalization.T("widget.save"), "Paste total time & rounds as an editable result card on the page", minWidth: 60, height: 27, cornerRadius: 13.5, fontSize: 11.5);
        btnSaveResult.SetResourceReference(Button.BackgroundProperty, "OneNotePurpleBorder");
        btnSaveResult.Foreground = Brushes.White;

        controls.Children.Add(btnStartPause);
        controls.Children.Add(btnRound);
        controls.Children.Add(btnReset);
        controls.Children.Add(btnSaveResult);

        var resizeGrip = CreateResizeGrip();
        Grid.SetRow(resizeGrip, 3);

        var state = new StopwatchCardState
        {
            Model = model,
            Card = card,
            TimeText = timeText,
            TimeEditBox = timeEditBox,
            StartPauseButton = btnStartPause,
            RoundButton = btnRound,
            ResetButton = btnReset,
            SaveResultButton = btnSaveResult,
            TimerRow = timerRow,
            TimeViewbox = timeViewbox,
            ControlsRow = controlsRow,
            ControlsPanel = controls,
            PinButton = btnPin,
            StatusDot = statusDot,
            BaseElapsedMs = initialElapsed,
            IsRunning = model.IsRunning,
            RunStartTimestamp = Stopwatch.GetTimestamp()
        };
        if (model.IsRunning)
        {
            statusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            if (!_tickTimer.IsEnabled) _tickTimer.Start();
        }
        UpdateStopwatchControlsScale(state, card.Width, card.Height);

        void UpdatePinVisual()
        {
            if (model.IsPinned)
            {
                btnPin.SetResourceReference(Button.BackgroundProperty, "AccentOutlineBg");
                btnPin.SetResourceReference(Button.ForegroundProperty, "OneNotePurple");
                btnPin.ToolTip = "Pinned to screen (stays in place when scrolling) — click to unpin";
                card.SetResourceReference(Border.BorderBrushProperty, "OneNotePurpleBorder");
            }
            else
            {
                btnPin.Background = Brushes.Transparent;
                btnPin.SetResourceReference(Button.ForegroundProperty, "TextMutedDark");
                btnPin.ToolTip = "Pin to screen (stays in place when scrolling)";
                card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
            }
        }

        UpdatePinVisual();

        btnPin.Click += (_, _) =>
        {
            if (_camera == null) return;
            double z = Math.Max(0.15, _camera.Zoom);
            if (!model.IsPinned)
            {
                var (sx, sy) = _camera.WorldToScreen(model.X, model.Y);
                double contentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                model.PinnedScreenX = Math.Max(4.0, sx);
                model.PinnedScreenY = Math.Max(4.0, sy);
                model.PinnedScale = z * contentScale;
                model.IsPinned = true;
            }
            else
            {
                var (wx, wy) = _camera.ScreenToWorld(model.PinnedScreenX, model.PinnedScreenY);
                double pinnedScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                model.X = Math.Max(0.0, wx);
                model.Y = Math.Max(0.0, wy);
                model.ContentScale = Math.Clamp(pinnedScale / z, MinContentScale, MaxContentScale);
                model.IsPinned = false;
            }
            UpdatePinVisual();
            SyncLayout();
            DocumentModified?.Invoke();
        };

        void UpdateTimerEditableVisual()
        {
            timeViewbox.Cursor = state.IsRunning ? Cursors.Arrow : Cursors.IBeam;
            timeViewbox.ToolTip = state.IsRunning ? null : "Click to edit time (e.g. 05:30, 1:02:15, or 90s)";
        }

        void CommitTimeEdit(bool applyValue)
        {
            if (timeEditBox.Visibility != Visibility.Visible) return;
            if (applyValue && StopwatchTimeParser.TryParse(timeEditBox.Text, out long parsedMs))
            {
                model.ElapsedMs = parsedMs;
                state.BaseElapsedMs = parsedMs;
                timeText.Text = FormatElapsed(parsedMs);
                DocumentModified?.Invoke();
            }
            timeEditBox.Visibility = Visibility.Collapsed;
            timeViewbox.Visibility = Visibility.Visible;
        }

        timeViewbox.MouseLeftButtonDown += (_, e) =>
        {
            if (state.IsRunning) return;
            SelectWidget(WidgetKind.Stopwatch, model.Id);
            timeEditBox.Text = FormatElapsed(model.ElapsedMs);
            timeViewbox.Visibility = Visibility.Collapsed;
            timeEditBox.Visibility = Visibility.Visible;
            timeEditBox.Focus();
            timeEditBox.SelectAll();
            e.Handled = true;
        };

        timeEditBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                CommitTimeEdit(applyValue: true);
                ke.Handled = true;
            }
            else if (ke.Key == Key.Escape)
            {
                CommitTimeEdit(applyValue: false);
                ke.Handled = true;
            }
        };

        timeEditBox.LostKeyboardFocus += (_, _) => CommitTimeEdit(applyValue: true);

        btnStartPause.Click += (_, _) =>
        {
            if (!state.IsRunning)
            {
                CommitTimeEdit(applyValue: true);
                state.BaseElapsedMs = model.ElapsedMs;
                state.RunStartTimestamp = Stopwatch.GetTimestamp();
                state.IsRunning = true;
                model.IsRunning = true;
                model.RunStartUtcTicks = DateTime.UtcNow.Ticks;
                btnStartPause.Content = AppLocalization.T("widget.pause");
                btnStartPause.Background = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                btnRound.Visibility = Visibility.Visible;
                statusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                UpdateTimerEditableVisual();
                UpdateStopwatchControlsScale(state, card.Width, card.Height);
                if (!_tickTimer.IsEnabled) _tickTimer.Start();
                DocumentModified?.Invoke();
            }
            else
            {
                model.ElapsedMs = state.CurrentElapsedMs;
                state.BaseElapsedMs = model.ElapsedMs;
                state.IsRunning = false;
                model.IsRunning = false;
                model.RunStartUtcTicks = 0;
                btnStartPause.Content = AppLocalization.T("widget.start");
                btnStartPause.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                btnRound.Visibility = Visibility.Collapsed;
                statusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                timeText.Text = FormatElapsed(model.ElapsedMs);
                UpdateTimerEditableVisual();
                UpdateStopwatchControlsScale(state, card.Width, card.Height);
                UpdateTickTimerRunningState();
                DocumentModified?.Invoke();
            }
        };

        btnRound.Click += (_, _) =>
        {
            long totalMs = state.CurrentElapsedMs;
            long prevTotalMs = model.Rounds.Count > 0 ? model.Rounds[^1].TotalMs : 0;
            long lapMs = Math.Max(0, totalMs - prevTotalMs);
            model.Rounds.Add(new StopwatchRound
            {
                Name = $"Round {model.Rounds.Count + 1}",
                LapMs = lapMs,
                TotalMs = totalMs
            });

            // Auto-expand widget height to fit up to 10 rounds without scrolling; beyond 10 rounds, ScrollViewer handles overflow
            const int maxAutoFitRounds = 10;
            int visibleRounds = Math.Min(model.Rounds.Count, maxAutoFitRounds);
            double timerH = Math.Clamp(model.Width * 0.22, 42.0, 92.0) + 12.0;
            double controlsH = Math.Max(40.0, controlsRow.Height.Value);
            double neededHeight = 34.0 + timerH + controlsH + (visibleRounds * 27.0) + 14.0;
            if (model.Height < neededHeight)
            {
                model.Height = Math.Clamp(neededHeight, 104.0, 760.0);
            }

            RebuildRoundsUi();
            SyncLayout();
            DocumentModified?.Invoke();
        };

        btnReset.Click += (_, _) =>
        {
            CommitTimeEdit(applyValue: false);
            state.IsRunning = false;
            state.BaseElapsedMs = 0;
            model.ElapsedMs = 0;
            model.IsRunning = false;
            model.RunStartUtcTicks = 0;
            model.Rounds.Clear();
            btnStartPause.Content = AppLocalization.T("widget.start");
            btnStartPause.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            btnRound.Visibility = Visibility.Collapsed;
            statusDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            timeText.Text = FormatElapsed(0);
            UpdateTimerEditableVisual();
            RebuildRoundsUi();
            UpdateStopwatchControlsScale(state, card.Width, card.Height);
            UpdateTickTimerRunningState();
            SyncLayout();
            DocumentModified?.Invoke();
        };

        btnSaveResult.Click += (_, _) =>
        {
            if (_document == null || _camera == null) return;
            long totalMs = state.CurrentElapsedMs;
            double zoom = Math.Max(0.15, _camera.Zoom);
            double swWidth = Math.Max(180.0, model.Width);
            double swHeight = Math.Max(104.0, model.Height);

            var savedRounds = model.Rounds
                .Select(r => new StopwatchRound
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = r.Name,
                    LapMs = r.LapMs,
                    TotalMs = r.TotalMs
                })
                .ToList();

            double swScreenX;
            double swScreenY;
            double swScreenScale;
            double resContentScale;

            if (model.IsPinned)
            {
                swScreenScale = Math.Clamp(SafeScale(model.PinnedScale), 0.2, 4.0);
                swScreenX = ActualWidth > 40.0
                    ? Math.Clamp(model.PinnedScreenX, 4.0, Math.Max(4.0, ActualWidth - 48.0))
                    : Math.Max(4.0, model.PinnedScreenX);
                swScreenY = ActualHeight > 40.0
                    ? Math.Clamp(model.PinnedScreenY, 4.0, Math.Max(4.0, ActualHeight - 40.0))
                    : Math.Max(4.0, model.PinnedScreenY);
                resContentScale = Math.Clamp(swScreenScale / zoom, MinContentScale, MaxContentScale);
            }
            else
            {
                double swContentScale = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
                swScreenScale = zoom * swContentScale;
                (swScreenX, swScreenY) = _camera.WorldToScreen(model.X, model.Y);
                resContentScale = swContentScale;
            }

            double resWidth = Math.Max(210.0, swWidth);
            double naturalRoundsHeight = Math.Clamp(120.0 + (savedRounds.Count * 28.0), 130.0, 380.0);
            double resHeight = Math.Max(Math.Max(130.0, swHeight), naturalRoundsHeight);

            double swVisualScreenW = swWidth * swScreenScale;
            double swCenterScreenX = swScreenX + (swVisualScreenW * 0.5);
            bool onRightHalf = ActualWidth > 40.0 && swCenterScreenX >= (ActualWidth * 0.5);

            double targetX;
            double targetY;
            if (model.IsPinned)
            {
                const double gapScreenPx = 16.0;
                double resVisualScreenW = resWidth * (zoom * resContentScale);
                double resScreenX = onRightHalf
                    ? (swScreenX - gapScreenPx - resVisualScreenW)
                    : (swScreenX + swVisualScreenW + gapScreenPx);
                var (wx, wy) = _camera.ScreenToWorld(resScreenX, swScreenY);
                if (onRightHalf && wx < 20.0)
                {
                    (wx, wy) = _camera.ScreenToWorld(swScreenX + swVisualScreenW + gapScreenPx, swScreenY);
                }
                targetX = wx;
                targetY = wy;
            }
            else
            {
                double swWorldW = swWidth * resContentScale;
                double resWorldW = resWidth * resContentScale;
                double gapWorld = 16.0 * resContentScale;
                targetX = onRightHalf
                    ? (model.X - gapWorld - resWorldW)
                    : (model.X + swWorldW + gapWorld);
                if (onRightHalf && targetX < 20.0)
                {
                    targetX = model.X + swWorldW + gapWorld;
                }
                targetY = model.Y;
            }

            var resultModel = new CanvasStopwatchResult
            {
                Title = "Stopwatch Result",
                X = Math.Max(20.0, targetX),
                Y = Math.Max(20.0, targetY),
                Width = resWidth,
                Height = resHeight,
                ContentScale = resContentScale,
                TotalElapsedMs = totalMs,
                RecordedAtUtc = DateTime.UtcNow,
                Rounds = savedRounds
            };

            _document.StopwatchResults.Add(resultModel);
            CreateStopwatchResultCard(resultModel);
            SyncLayout();
            DocumentModified?.Invoke();
        };

        btnDelete.Click += (_, _) =>
        {
            if (_document == null) return;
            if (_selectedWidget is { Kind: WidgetKind.Stopwatch } s && s.Id == model.Id) _selectedWidget = null;
            state.IsRunning = false;
            _document.Stopwatches.Remove(model);
            _stopwatchCards.Remove(model.Id);
            Children.Remove(card);
            UpdateTickTimerRunningState();
            DocumentModified?.Invoke();
        };

        AttachWorldDragBehavior(
            header,
            getPos: () => (model.X, model.Y),
            setPos: (x, y) => { model.X = x; model.Y = y; },
            isPinned: () => model.IsPinned,
            getPinnedPos: () => (model.PinnedScreenX, model.PinnedScreenY),
            setPinnedPos: (sx, sy) => { model.PinnedScreenX = sx; model.PinnedScreenY = sy; },
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale));

        AttachResizeBehavior(
            resizeGrip,
            getSize: () => (model.Width, model.Height),
            setSize: (w, h) => { model.Width = w; model.Height = h; },
            minW: 180,
            minH: 104,
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale),
            onResizeCompleted: (w, h) => RecordStopwatchDefaultSize(model, w, h));

        rootGrid.Children.Add(header);
        rootGrid.Children.Add(timerHost);
        rootGrid.Children.Add(roundsBorder);
        rootGrid.Children.Add(controls);
        rootGrid.Children.Add(resizeGrip);

        card.Child = rootGrid;
        WireCardSelection(card, WidgetKind.Stopwatch, model.Id);
        _stopwatchCards[model.Id] = state;
        Children.Add(card);
    }

    private void AdjustStopwatchScale(CanvasStopwatch model, double factor)
    {
        if (model.IsPinned)
        {
            double cur = Math.Clamp(SafeScale(model.PinnedScale), MinContentScale, MaxContentScale);
            model.PinnedScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        else
        {
            double cur = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
            model.ContentScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        RecordStopwatchDefaultSize(model, model.Width, model.Height);
        SyncLayout();
        DocumentModified?.Invoke();
    }

    // ==================== STOPWATCH RESULT CARD (THEMED & EDITABLE) ====================

    private void CreateStopwatchResultCard(CanvasStopwatchResult model)
    {
        var card = new Border
        {
            Width = Math.Max(210.0, model.Width),
            Height = Math.Max(130.0, model.Height),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.25),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.24
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, model.IsPinned ? "OneNotePurpleBorder" : "BorderDark");

        card.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
            AdjustStopwatchResultScale(model, factor);
            e.Handled = true;
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header bar
        var header = new Border
        {
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 6, 0),
            Cursor = Cursors.SizeAll
        };
        header.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(header, 0);

        var headerDock = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };

        var btnDelete = CreateThemedIconButton("✕", "Delete Result", foregroundBrush: new SolidColorBrush(Color.FromRgb(239, 68, 68)));
        DockPanel.SetDock(btnDelete, Dock.Right);
        btnDelete.Click += (_, _) =>
        {
            if (_document == null) return;
            if (_selectedWidget is { Kind: WidgetKind.StopwatchResult } s && s.Id == model.Id) _selectedWidget = null;
            _document.StopwatchResults.Remove(model);
            _resultCards.Remove(model.Id);
            Children.Remove(card);
            DocumentModified?.Invoke();
        };

        var btnScaleUp = CreateThemedIconButton("A+", "Larger content size", width: 24, fontSize: 10.5);
        btnScaleUp.Margin = new Thickness(0, 0, 2, 0);
        DockPanel.SetDock(btnScaleUp, Dock.Right);
        btnScaleUp.Click += (_, _) => AdjustStopwatchResultScale(model, 1.14);

        var btnScaleDown = CreateThemedIconButton("A−", "Smaller content size", width: 24, fontSize: 10.5);
        btnScaleDown.Margin = new Thickness(2, 0, 1, 0);
        DockPanel.SetDock(btnScaleDown, Dock.Right);
        btnScaleDown.Click += (_, _) => AdjustStopwatchResultScale(model, 1.0 / 1.14);

        var txtTitle = new TextBox
        {
            Text = model.Title,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = true,
            IsHitTestVisible = false,
            ToolTip = "Double-click header to rename"
        };
        txtTitle.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        txtTitle.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        txtTitle.TextChanged += (_, _) =>
        {
            model.Title = txtTitle.Text;
            DocumentModified?.Invoke();
        };
        txtTitle.KeyDown += (_, ke) =>
        {
            if (ke.Key is Key.Enter or Key.Escape)
            {
                txtTitle.IsReadOnly = true;
                txtTitle.IsHitTestVisible = false;
                card.Focus();
                Keyboard.Focus(card);
                ke.Handled = true;
            }
        };
        txtTitle.LostKeyboardFocus += (_, _) =>
        {
            txtTitle.IsReadOnly = true;
            txtTitle.IsHitTestVisible = false;
        };
        header.MouseLeftButtonDown += (_, me) =>
        {
            if (me.ClickCount == 2 && !IsInteractiveChild(me.OriginalSource as DependencyObject, header))
            {
                txtTitle.IsHitTestVisible = true;
                txtTitle.IsReadOnly = false;
                txtTitle.Focus();
                txtTitle.SelectAll();
                me.Handled = true;
            }
        };

        headerDock.Children.Add(btnDelete);
        headerDock.Children.Add(btnScaleUp);
        headerDock.Children.Add(btnScaleDown);
        headerDock.Children.Add(txtTitle);
        header.Child = headerDock;

        // Total time summary row
        var totalBanner = new Border
        {
            Padding = new Thickness(12, 4, 12, 4),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        totalBanner.SetResourceReference(Border.BackgroundProperty, "AccentOutlineBg");
        totalBanner.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(totalBanner, 1);

        var totalDock = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
        var lblTotal = new TextBlock
        {
            Text = "Total Time",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblTotal.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        DockPanel.SetDock(lblTotal, Dock.Left);

        var valTotal = new TextBlock
        {
            Text = FormatElapsed(model.TotalElapsedMs),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        valTotal.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");

        totalDock.Children.Add(lblTotal);
        totalDock.Children.Add(valTotal);
        totalBanner.Child = totalDock;

        // Editable rounds / sections list
        var roundsPanel = new StackPanel { Margin = new Thickness(10, 6, 14, 10) };
        if (model.Rounds.Count == 0)
        {
            var emptyTxt = new TextBlock
            {
                Text = "No rounds recorded",
                FontSize = 11.5,
                Opacity = 0.65,
                Margin = new Thickness(2, 4, 0, 0)
            };
            emptyTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            roundsPanel.Children.Add(emptyTxt);
        }
        else
        {
            foreach (var round in model.Rounds)
            {
                var captured = round;
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 2) };

                var timeTxt = new TextBlock
                {
                    Text = $"+{FormatElapsed(captured.LapMs)}  ({FormatElapsed(captured.TotalMs)})",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                timeTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
                DockPanel.SetDock(timeTxt, Dock.Right);

                var nameBox = new TextBox
                {
                    Text = captured.Name,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    FontSize = 12,
                    FontWeight = FontWeights.Medium,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    ToolTip = "Click to rename this section/round"
                };
                nameBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
                nameBox.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
                nameBox.TextChanged += (_, _) =>
                {
                    captured.Name = nameBox.Text;
                    DocumentModified?.Invoke();
                };

                row.Children.Add(timeTxt);
                row.Children.Add(nameBox);
                roundsPanel.Children.Add(row);
            }
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Content = roundsPanel
        };
        Grid.SetRow(scroll, 2);

        var resizeGrip = CreateResizeGrip();
        Grid.SetRow(resizeGrip, 2);

        AttachWorldDragBehavior(
            header,
            getPos: () => (model.X, model.Y),
            setPos: (x, y) => { model.X = x; model.Y = y; },
            isPinned: () => model.IsPinned,
            getPinnedPos: () => (model.PinnedScreenX, model.PinnedScreenY),
            setPinnedPos: (sx, sy) => { model.PinnedScreenX = sx; model.PinnedScreenY = sy; },
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale));

        AttachResizeBehavior(
            resizeGrip,
            getSize: () => (model.Width, model.Height),
            setSize: (w, h) => { model.Width = w; model.Height = h; },
            minW: 210,
            minH: 130,
            getEffectiveScale: () => GetEffectiveScale(model.IsPinned, model.PinnedScale, model.ContentScale));

        rootGrid.Children.Add(header);
        rootGrid.Children.Add(totalBanner);
        rootGrid.Children.Add(scroll);
        rootGrid.Children.Add(resizeGrip);

        card.Child = rootGrid;
        WireCardSelection(card, WidgetKind.StopwatchResult, model.Id);
        _resultCards[model.Id] = card;
        Children.Add(card);
    }

    private void AdjustStopwatchResultScale(CanvasStopwatchResult model, double factor)
    {
        if (model.IsPinned)
        {
            double cur = Math.Clamp(SafeScale(model.PinnedScale), MinContentScale, MaxContentScale);
            model.PinnedScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        else
        {
            double cur = Math.Clamp(SafeScale(model.ContentScale), MinContentScale, MaxContentScale);
            model.ContentScale = Math.Clamp(cur * factor, MinContentScale, MaxContentScale);
        }
        SyncLayout();
        DocumentModified?.Invoke();
    }

    private static void UpdateStopwatchControlsScale(StopwatchCardState st, double cardW, double cardH)
    {
        bool hasRounds = st.Model.Rounds.Count > 0;
        st.TimerRow.Height = hasRounds ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        st.TimeViewbox.MaxHeight = hasRounds
            ? Math.Clamp(cardW * 0.22, 42.0, 92.0)
            : double.PositiveInfinity;

        bool roundVisible = st.RoundButton.Visibility == Visibility.Visible;
        double baseButtonsWidth = roundVisible ? 268.0 : 202.0;

        double scaleW = cardW / 260.0;
        double scaleH = cardH / 126.0;
        double maxScaleByW = Math.Max(0.55, (cardW - 24.0) / baseButtonsWidth);
        double maxScaleByH = Math.Max(0.55, ((cardH - 34.0) * 0.42) / 36.0);
        double s = Math.Clamp(Math.Min(Math.Min(scaleW, scaleH), Math.Min(maxScaleByW, maxScaleByH)), 0.58, 2.6);

        double btnH = Math.Round(27.0 * s);
        double fontSize = Math.Clamp(11.5 * s, 9.0, 30.0);
        double padX = Math.Max(5.0, Math.Round(9.0 * s));
        double gap = Math.Max(3.0, Math.Round(5.0 * s));
        double rowH = Math.Max(30.0, btnH + Math.Round(12.0 * s));
        var radius = new CornerRadius(btnH * 0.5);

        st.ControlsRow.Height = new GridLength(rowH);
        st.ControlsPanel.Margin = new Thickness(6, 0, Math.Max(14.0, Math.Round(12.0 * s)), Math.Round(6.0 * s));

        void StyleBtn(Button b, double baseMinW, double rightMargin)
        {
            b.Height = btnH;
            b.MinWidth = Math.Round(baseMinW * s);
            b.FontSize = fontSize;
            b.Padding = new Thickness(padX, 0, padX, 0);
            b.Margin = new Thickness(0, 0, rightMargin, 0);
            b.Tag = radius;
        }

        StyleBtn(st.StartPauseButton, 68.0, gap);
        StyleBtn(st.RoundButton, 62.0, gap);
        StyleBtn(st.ResetButton, 60.0, gap);
        StyleBtn(st.SaveResultButton, 58.0, 0);
    }

    private double GetEffectiveScale(bool isPinned, double pinnedScale, double contentScale)
    {
        if (isPinned)
        {
            return Math.Clamp(SafeScale(pinnedScale), 0.2, 4.0);
        }
        double zoom = _camera != null ? Math.Max(0.15, _camera.Zoom) : 1.0;
        return zoom * Math.Clamp(SafeScale(contentScale), MinContentScale, MaxContentScale);
    }

    private void OnStopwatchTick(object? sender, EventArgs e)
    {
        bool anyRunning = false;
        foreach (var st in _stopwatchCards.Values)
        {
            if (!st.IsRunning) continue;
            anyRunning = true;
            // Only update the visual readout — keep Model.ElapsedMs as the frozen base before RunStartUtcTicks
            // so syncing/reloading never double-counts elapsed time!
            st.TimeText.Text = FormatElapsed(st.CurrentElapsedMs);
        }
        if (!anyRunning)
        {
            _tickTimer.Stop();
        }
    }

    private void UpdateTickTimerRunningState()
    {
        if (!_stopwatchCards.Values.Any(s => s.IsRunning))
        {
            _tickTimer.Stop();
        }
    }

    private static string FormatElapsed(long totalMs) => StopwatchTimeParser.FormatElapsed(totalMs);

    // ==================== SHARED DRAG & RESIZE HELPERS ====================

    private void AttachWorldDragBehavior(
        UIElement handle,
        Func<(double X, double Y)> getPos,
        Action<double, double> setPos,
        Func<bool> isPinned,
        Func<(double X, double Y)> getPinnedPos,
        Action<double, double> setPinnedPos,
        Func<double> getEffectiveScale)
    {
        bool dragging = false;
        Point startScreen = default;
        (double X, double Y) startOrigin = default;

        handle.MouseLeftButtonDown += (_, e) =>
        {
            if (IsInteractiveChild(e.OriginalSource as DependencyObject, handle)) return;
            dragging = true;
            startScreen = e.GetPosition(this);
            startOrigin = isPinned() ? getPinnedPos() : getPos();
            handle.CaptureMouse();
            e.Handled = true;
        };

        handle.MouseMove += (_, e) =>
        {
            if (!dragging || _camera == null) return;
            var cur = e.GetPosition(this);
            double dx = cur.X - startScreen.X;
            double dy = cur.Y - startScreen.Y;
            if (isPinned())
            {
                setPinnedPos(Math.Max(4.0, startOrigin.X + dx), Math.Max(4.0, startOrigin.Y + dy));
            }
            else
            {
                double z = Math.Max(0.15, _camera.Zoom);
                setPos(Math.Max(0.0, startOrigin.X + (dx / z)), Math.Max(0.0, startOrigin.Y + (dy / z)));
            }
            SyncLayout();
            e.Handled = true;
        };

        handle.MouseLeftButtonUp += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            handle.ReleaseMouseCapture();
            DocumentModified?.Invoke();
            e.Handled = true;
        };
    }

    private static bool IsInteractiveChild(DependencyObject? source, UIElement stopAt)
    {
        var cur = source;
        while (cur != null && cur != stopAt)
        {
            if (cur is TextBox or Button or CheckBox) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void AttachResizeBehavior(
        UIElement grip,
        Func<(double W, double H)> getSize,
        Action<double, double> setSize,
        double minW,
        double minH,
        Func<double> getEffectiveScale,
        Action<double, double>? onResizeCompleted = null)
    {
        bool resizing = false;
        Point startScreen = default;
        (double W, double H) startSize = default;

        grip.MouseLeftButtonDown += (_, e) =>
        {
            resizing = true;
            startScreen = e.GetPosition(this);
            startSize = getSize();
            grip.CaptureMouse();
            e.Handled = true;
        };

        grip.MouseMove += (_, e) =>
        {
            if (!resizing || _camera == null) return;
            var cur = e.GetPosition(this);
            double scale = Math.Max(0.15, getEffectiveScale());
            double newW = Math.Clamp(startSize.W + ((cur.X - startScreen.X) / scale), minW, 760.0);
            double newH = Math.Clamp(startSize.H + ((cur.Y - startScreen.Y) / scale), minH, 760.0);
            setSize(newW, newH);
            SyncLayout();
            e.Handled = true;
        };

        grip.MouseLeftButtonUp += (_, e) =>
        {
            if (!resizing) return;
            resizing = false;
            grip.ReleaseMouseCapture();
            var (finalW, finalH) = getSize();
            onResizeCompleted?.Invoke(finalW, finalH);
            DocumentModified?.Invoke();
            e.Handled = true;
        };
    }

    private static Border CreateResizeGrip()
    {
        var glyph = new TextBlock
        {
            Text = "◢",
            FontSize = 10,
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 3)
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        return new Border
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeNWSE,
            ToolTip = "Drag to resize",
            Child = glyph
        };
    }

    private static Button CreateThemedIconButton(
        string text,
        string tooltip,
        Brush? foregroundBrush = null,
        double width = 23,
        double height = 23,
        double fontSize = 11.5)
    {
        var btn = new Button
        {
            Content = text,
            ToolTip = tooltip,
            Width = width,
            Height = height,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            Template = BuildFlatRoundedButtonTemplate(cornerRadius: 6, useHoverHighlight: true)
        };
        if (foregroundBrush != null)
        {
            btn.Foreground = foregroundBrush;
        }
        else
        {
            btn.SetResourceReference(Button.ForegroundProperty, "TextMutedDark");
        }
        return btn;
    }

    private static Button CreateRoundedActionButton(
        string text,
        string tooltip,
        double minWidth,
        double height,
        double cornerRadius,
        double fontSize)
    {
        return new Button
        {
            Content = text,
            ToolTip = tooltip,
            MinWidth = minWidth,
            Height = height,
            Padding = new Thickness(11, 0, 11, 0),
            BorderThickness = new Thickness(0),
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            Focusable = false,
            Tag = new CornerRadius(cornerRadius),
            Template = BuildFlatRoundedButtonTemplate(cornerRadius, useHoverHighlight: false, bindCornerRadiusToTag: true)
        };
    }

    private static ControlTemplate BuildFlatRoundedButtonTemplate(double cornerRadius, bool useHoverHighlight, bool bindCornerRadiusToTag = false)
    {
        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "Bd");
        if (bindCornerRadiusToTag)
        {
            borderFactory.SetBinding(Border.CornerRadiusProperty, new System.Windows.Data.Binding("Tag")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
            });
        }
        else
        {
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        }
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        if (useHoverHighlight)
        {
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("BgHoverDark"), "Bd"));
        }
        else
        {
            hoverTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.88, "Bd"));
        }
        template.Triggers.Add(hoverTrigger);

        var pressTrigger = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.72, "Bd"));
        template.Triggers.Add(pressTrigger);

        return template;
    }
}
