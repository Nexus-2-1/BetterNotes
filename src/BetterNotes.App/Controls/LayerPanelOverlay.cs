using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using BetterNotes.App.Services;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Clean, minimalist floating Layer Manager docked bottom-right directly above the Zoom bar.
/// Collapsed by default into a compact pill; expands upward into a modern popover with
/// visibility toggles, PDF layer badges, overflow actions (reorder/rename/delete), and live opacity.
/// </summary>
public sealed class LayerPanelOverlay : Border
{
    private PageDocument? _document;
    private bool _isExpanded;
    private bool _updatingOpacitySlider;

    private readonly StackPanel _rootStack;
    private readonly Border _expandedCard;
    private readonly StackPanel _layerListStack;
    private readonly TextBlock _txtOpacityLabel;
    private readonly TextBlock _txtOpacityValue;
    private readonly Slider _opacitySlider;
    private readonly Button _collapsedToggleBtn;
    private readonly TextBlock _collapsedLabel;
    private readonly TextBlock _collapsedBadgeText;

    public event Action? LayersChanged;
    public event Action? LayersVisualChanged;
    public event Action<CanvasLayer>? RenameLayerRequested;
    public event Action<CanvasLayer>? DeleteLayerRequested;

    public LayerPanelOverlay()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 22, 62);
        Background = Brushes.Transparent;

        _rootStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right
        };

        // 1. Clean Expanded Layer Card
        _expandedCard = new Border
        {
            Width = 248,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 22,
                ShadowDepth = 6,
                Opacity = 0.30
            }
        };
        _expandedCard.SetResourceReference(BackgroundProperty, "BgCardDark");
        _expandedCard.SetResourceReference(BorderBrushProperty, "BorderDark");

        var cardStack = new StackPanel();

        // Minimal header: Layers + crisp "+" button + collapse chevron
        var headerDock = new DockPanel
        {
            Margin = new Thickness(12, 10, 10, 8)
        };

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnAdd = new Button
        {
            Content = "+",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "Add new layer"
        };
        btnAdd.Click += (_, _) => AddNewLayer();
        headerActions.Children.Add(btnAdd);

        var btnCollapse = new Button
        {
            Content = "⌄",
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            FontSize = 13,
            ToolTip = "Collapse layers"
        };
        btnCollapse.Click += (_, _) => SetExpanded(false);
        headerActions.Children.Add(btnCollapse);

        DockPanel.SetDock(headerActions, Dock.Right);
        headerDock.Children.Add(headerActions);

        var hdrTitle = new TextBlock
        {
            Text = "Layers",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        hdrTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        headerDock.Children.Add(hdrTitle);
        cardStack.Children.Add(headerDock);

        // Thin subtle divider
        var topDiv = new Border { Height = 1, Opacity = 0.6 };
        topDiv.SetResourceReference(BackgroundProperty, "BorderDark");
        cardStack.Children.Add(topDiv);

        // Scrollable layer list (top-most layer at top)
        _layerListStack = new StackPanel { Margin = new Thickness(8, 8, 8, 6) };
        var scroll = new ScrollViewer
        {
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _layerListStack
        };
        cardStack.Children.Add(scroll);

        // Subtle divider above Opacity footer
        var botDiv = new Border { Height = 1, Opacity = 0.6 };
        botDiv.SetResourceReference(BackgroundProperty, "BorderDark");
        cardStack.Children.Add(botDiv);

        // Compact single-row Opacity footer
        var footerGrid = new Grid { Margin = new Thickness(12, 9, 12, 11) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

        _txtOpacityLabel = new TextBlock
        {
            Text = "Opacity",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _txtOpacityLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        Grid.SetColumn(_txtOpacityLabel, 0);
        footerGrid.Children.Add(_txtOpacityLabel);

        _txtOpacityValue = new TextBlock
        {
            Text = "100%",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtOpacityValue.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        Grid.SetColumn(_txtOpacityValue, 2);

        _opacitySlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 100,
            VerticalAlignment = VerticalAlignment.Center,
            IsMoveToPointEnabled = true
        };
        _opacitySlider.ValueChanged += (_, e) =>
        {
            if (_updatingOpacitySlider || _document == null) return;
            var active = _document.FindLayer(_document.ActiveLayerId);
            active.Opacity = Math.Clamp(e.NewValue / 100.0, 0.0, 1.0);
            _txtOpacityValue.Text = $"{(int)Math.Round(active.Opacity * 100)}%";
            LayersVisualChanged?.Invoke();
        };
        _opacitySlider.PreviewMouseLeftButtonUp += (_, _) => { Refresh(); LayersChanged?.Invoke(); };
        _opacitySlider.PreviewTouchUp += (_, _) => { Refresh(); LayersChanged?.Invoke(); };
        _opacitySlider.PreviewStylusUp += (_, _) => { Refresh(); LayersChanged?.Invoke(); };
        Grid.SetColumn(_opacitySlider, 1);
        footerGrid.Children.Add(_opacitySlider);
        footerGrid.Children.Add(_txtOpacityValue);

        cardStack.Children.Add(footerGrid);
        _expandedCard.Child = cardStack;
        _rootStack.Children.Add(_expandedCard);

        // 2. Sleek Collapsed Pill (matches Zoom bar aesthetic)
        var pillBorder = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.22
            }
        };
        pillBorder.SetResourceReference(BackgroundProperty, "BgCardDark");
        pillBorder.SetResourceReference(BorderBrushProperty, "BorderDark");

        var pillRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        pillRow.Children.Add(BuildLayersGlyph(14));

        _collapsedLabel = new TextBlock
        {
            Text = "Layers",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _collapsedLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        pillRow.Children.Add(_collapsedLabel);

        var countBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center
        };
        countBadge.SetResourceReference(BackgroundProperty, "BgInputDark");
        _collapsedBadgeText = new TextBlock
        {
            Text = "1",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold
        };
        _collapsedBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        countBadge.Child = _collapsedBadgeText;
        pillRow.Children.Add(countBadge);

        _collapsedToggleBtn = new Button
        {
            Content = pillRow,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(10, 6, 9, 6),
            Focusable = false,
            ToolTip = "Show / Hide Layers"
        };
        _collapsedToggleBtn.Click += (_, _) => SetExpanded(!_isExpanded);
        pillBorder.Child = _collapsedToggleBtn;
        _rootStack.Children.Add(pillBorder);

        Child = _rootStack;
    }

    public void BindDocument(PageDocument doc)
    {
        _document = doc;
        _document.EnsureDefaultLayer();
        Refresh();
    }

    public void SetExpanded(bool expanded)
    {
        _isExpanded = expanded;
        _expandedCard.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        RefreshCollapsedPillText();
    }

    public void Refresh()
    {
        if (_document == null) return;
        _document.EnsureDefaultLayer();
        RefreshCollapsedPillText();

        _layerListStack.Children.Clear();
        var layers = _document.Layers;

        // Topmost layer rendered first
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            var layer = layers[i];
            int capturedIndex = i;
            bool isActive = string.Equals(layer.Id, _document.ActiveLayerId, StringComparison.Ordinal);
            bool canDelete = layer.IsPdfLayer || layers.Count(l => !l.IsPdfLayer) > 1;

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0, 5, 6, 5),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Cursors.Hand
            };
            if (isActive)
            {
                rowBorder.SetResourceReference(BackgroundProperty, "BgActiveDark");
                rowBorder.SetResourceReference(BorderBrushProperty, "OneNotePurple");
            }
            else
            {
                rowBorder.Background = Brushes.Transparent;
                rowBorder.BorderBrush = Brushes.Transparent;
            }

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });   // Active bar
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Eye button
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Name + badge
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Opacity pill
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Overflow menu ...

            // Subtle purple active accent bar on the left edge
            var accentBar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(3, 0, 0, 0),
                Visibility = isActive ? Visibility.Visible : Visibility.Hidden
            };
            accentBar.SetResourceReference(BackgroundProperty, "OneNotePurple");
            Grid.SetColumn(accentBar, 0);
            rowGrid.Children.Add(accentBar);

            // Clean Eye toggle
            var btnVis = new Button
            {
                Content = BuildEyeGlyph(layer.IsVisible),
                Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(2, 0, 6, 0),
                ToolTip = layer.IsVisible ? "Hide layer" : "Show layer"
            };
            btnVis.Click += (_, e) =>
            {
                e.Handled = true;
                layer.IsVisible = !layer.IsVisible;
                Refresh();
                LayersChanged?.Invoke();
            };
            Grid.SetColumn(btnVis, 1);
            rowGrid.Children.Add(btnVis);

            // Layer name + crisp PDF chip if it's a PDF layer
            var nameRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (layer.IsPdfLayer)
            {
                var pdfChip = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 0, 6, 0),
                    Background = new SolidColorBrush(Color.FromArgb(40, 239, 68, 68)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "PDF",
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113))
                    }
                };
                nameRow.Children.Add(pdfChip);
            }

            var nameTxt = new TextBlock
            {
                Text = layer.Name,
                FontSize = 12.5,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = layer.IsVisible ? 1.0 : 0.42
            };
            nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
            nameRow.Children.Add(nameTxt);
            Grid.SetColumn(nameRow, 2);
            rowGrid.Children.Add(nameRow);

            // Subtle opacity tag only when < 100%
            if (layer.Opacity < 0.995)
            {
                var opTag = new TextBlock
                {
                    Text = $"{(int)Math.Round(layer.Opacity * 100)}%",
                    FontSize = 10.5,
                    Margin = new Thickness(4, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                opTag.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
                Grid.SetColumn(opTag, 3);
                rowGrid.Children.Add(opTag);
            }

            // Build clean context menu (shared by right-click & "⋯" button)
            ContextMenu BuildRowMenu()
            {
                var ctx = new ContextMenu();
                if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style dmStyle) ctx.Style = dmStyle;
                var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;

                if (capturedIndex < layers.Count - 1)
                {
                    var miUp = new MenuItem { Header = "↑  Move layer up", Style = itemStyle };
                    miUp.Click += (_, _) => MoveLayer(capturedIndex, capturedIndex + 1);
                    ctx.Items.Add(miUp);
                }
                if (capturedIndex > 0)
                {
                    var miDown = new MenuItem { Header = "↓  Move layer down", Style = itemStyle };
                    miDown.Click += (_, _) => MoveLayer(capturedIndex, capturedIndex - 1);
                    ctx.Items.Add(miDown);
                }
                if (ctx.Items.Count > 0) ctx.Items.Add(new Separator());

                var miRename = new MenuItem { Header = "Rename Layer...", Style = itemStyle };
                miRename.Click += (_, _) => RenameLayerRequested?.Invoke(layer);
                ctx.Items.Add(miRename);

                var miToggleVis = new MenuItem { Header = layer.IsVisible ? "Hide Layer" : "Show Layer", Style = itemStyle };
                miToggleVis.Click += (_, _) =>
                {
                    layer.IsVisible = !layer.IsVisible;
                    Refresh();
                    LayersChanged?.Invoke();
                };
                ctx.Items.Add(miToggleVis);

                if (canDelete)
                {
                    ctx.Items.Add(new Separator());
                    var miDel = new MenuItem { Header = "Delete Layer", Style = itemStyle };
                    miDel.Click += (_, _) => DeleteLayerRequested?.Invoke(layer);
                    ctx.Items.Add(miDel);
                }

                AppLocalization.TranslateVisualTree(ctx);
                return ctx;
            }

            var btnMore = new Button
            {
                Content = "⋯",
                Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                FontSize = 13,
                Opacity = isActive ? 0.85 : 0.45,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnMore.Click += (_, e) =>
            {
                e.Handled = true;
                var m = BuildRowMenu();
                m.PlacementTarget = btnMore;
                m.IsOpen = true;
            };
            Grid.SetColumn(btnMore, 4);
            rowGrid.Children.Add(btnMore);

            rowBorder.Child = rowGrid;
            rowBorder.ContextMenu = BuildRowMenu();

            rowBorder.MouseEnter += (_, _) =>
            {
                if (!isActive) rowBorder.SetResourceReference(BackgroundProperty, "BgHoverDark");
                btnMore.Opacity = 1.0;
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                if (!isActive) rowBorder.Background = Brushes.Transparent;
                btnMore.Opacity = isActive ? 0.85 : 0.45;
            };
            rowBorder.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount >= 2)
                {
                    RenameLayerRequested?.Invoke(layer);
                    e.Handled = true;
                    return;
                }
                if (_document != null && !string.Equals(_document.ActiveLayerId, layer.Id, StringComparison.Ordinal))
                {
                    _document.ActiveLayerId = layer.Id;
                    Refresh();
                    LayersChanged?.Invoke();
                }
                e.Handled = true;
            };

            _layerListStack.Children.Add(rowBorder);
        }

        // Sync active layer opacity slider
        var activeLayer = _document.FindLayer(_document.ActiveLayerId);
        _updatingOpacitySlider = true;
        _opacitySlider.Value = Math.Round(Math.Clamp(activeLayer.Opacity, 0.0, 1.0) * 100.0);
        _txtOpacityValue.Text = $"{(int)Math.Round(activeLayer.Opacity * 100.0)}%";
        _txtOpacityLabel.Text = AppLocalization.L("Opacity");
        _updatingOpacitySlider = false;

        AppLocalization.TranslateVisualTree(_expandedCard);
    }

    private void RefreshCollapsedPillText()
    {
        if (_document == null) return;
        _document.EnsureDefaultLayer();
        _collapsedLabel.Text = AppLocalization.L("Layers");
        _collapsedBadgeText.Text = _document.Layers.Count.ToString();
    }

    private void AddNewLayer()
    {
        if (_document == null) return;
        _document.EnsureDefaultLayer();
        int nextNum = _document.Layers.Count(l => !l.IsPdfLayer) + 1;
        string layerWord = AppLocalization.L("Layer");
        while (_document.Layers.Any(l => string.Equals(l.Name, $"{layerWord} {nextNum}", StringComparison.OrdinalIgnoreCase)))
        {
            nextNum++;
        }

        var newLayer = new CanvasLayer
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{layerWord} {nextNum}",
            IsVisible = true,
            Opacity = 1.0,
            IsPdfLayer = false
        };
        _document.Layers.Add(newLayer);
        _document.ActiveLayerId = newLayer.Id;
        Refresh();
        LayersChanged?.Invoke();
    }

    private void MoveLayer(int fromIndex, int toIndex)
    {
        if (_document == null) return;
        if (fromIndex < 0 || fromIndex >= _document.Layers.Count || toIndex < 0 || toIndex >= _document.Layers.Count) return;
        var item = _document.Layers[fromIndex];
        _document.Layers.RemoveAt(fromIndex);
        _document.Layers.Insert(toIndex, item);
        Refresh();
        LayersChanged?.Invoke();
    }

    private static UIElement BuildLayersGlyph(double size)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var p = new Path
        {
            Data = Geometry.Parse("M 12,3 L 21,8 L 12,13 L 3,8 Z M 3,12.5 L 12,17.5 L 21,12.5 M 3,17 L 12,22 L 21,17"),
            StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent
        };
        p.SetResourceReference(Shape.StrokeProperty, "OneNotePurple");
        c.Children.Add(p);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    private static UIElement BuildEyeGlyph(bool visible)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var eye = new Path
        {
            Data = visible
                ? Geometry.Parse("M 2,12 Q 12,4 22,12 Q 12,20 2,12 Z M 12,9 A 3,3 0 1 1 11.99,9 Z")
                : Geometry.Parse("M 2,12 Q 12,4 22,12 Q 12,20 2,12 Z M 4,4 L 20,20"),
            StrokeThickness = 1.7,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent
        };
        eye.SetResourceReference(Shape.StrokeProperty, visible ? "TextPrimaryDark" : "TextMutedDark");
        c.Children.Add(eye);
        return new Viewbox { Width = 14, Height = 14, Child = c };
    }
}
