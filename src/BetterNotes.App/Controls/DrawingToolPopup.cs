using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterNotes.App.Services;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Renders high-resolution vector OneNote-style tool icons (Pen, Marker/Highlighter, Eraser)
/// and builds the dark dropdown customization popups:
/// - Pen/Marker: live preview, thickness dots, palette (White & Black locked first, then custom colors, then defaults),
///   Eyedropper Colour Picker, Custom Colour (RGBA), and Delete Tool.
/// - Eraser: thickness dots, Stroke Eraser / Point Eraser, and Delete Tool.
/// - Add Tool (+): Pen, Marker, and Eraser with matching crisp high-res icons.
/// </summary>
public static class DrawingToolUiBuilder
{
    public const uint PaletteWhiteArgb = 0xFFFFFFFFu;
    public const uint PaletteBlackArgb = 0xFF000000u;

    private static readonly double[] PenThicknessStops = [0.8, 1.5, 2.4, 3.8, 6.0, 9.5];
    private static readonly double[] MarkerThicknessStops = [6.0, 10.0, 14.0, 19.0, 24.0, 30.0];
    private static readonly double[] EraserThicknessStops = [8.0, 14.0, 22.0, 32.0, 46.0];

    // Curated perceptual colour palette (White & Black stay pinned first, then Custom Colours, then these)
    private static readonly uint[] DefaultPaletteColors =
    [
        0xFF374151u, 0xFF9CA3AFu, // Neutrals (Charcoal, Cool Gray)
        0xFFDC2626u, 0xFFF97316u, 0xFFF59E0Bu, 0xFFFACC15u, // Warm (Crimson, Orange, Amber, Yellow)
        0xFF15803Du, 0xFF22C55Eu, 0xFF0D9488u, 0xFF06B6D4u, // Greens & Teals
        0xFF005AA7u, 0xFF2563EBu, 0xFF38BDF8u, 0xFF4F46E5u, // Blues & Indigo
        0xFF7C3AEDu, 0xFFC026D3u, 0xFFEC4899u, 0xFF92400Eu  // Purples, Pink & Brown
    ];

    /// <summary>
    /// Builds a high-resolution vector illustration (64x80 virtual coordinate space inside Viewbox)
    /// so icons look razor-sharp on standard and HiDPI/4K Windows displays.
    /// </summary>
    public static UIElement BuildHighResToolVector(DrawingToolKind kind, uint colorArgb, double width = 22, double height = 28)
    {
        byte a = (byte)((colorArgb >> 24) & 0xFF);
        byte r = (byte)((colorArgb >> 16) & 0xFF);
        byte g = (byte)((colorArgb >> 8) & 0xFF);
        byte b = (byte)(colorArgb & 0xFF);

        var fullColor = Color.FromArgb(a, r, g, b);
        var opaqueColor = Color.FromRgb(r, g, b);
        var lightHighlight = BlendWithWhite(opaqueColor, 0.35);
        var darkShade = BlendWithBlack(opaqueColor, 0.32);

        var canvas = new Canvas { Width = 64, Height = 80 };

        if (kind == DrawingToolKind.Pen)
        {
            // Cylindrical upper barrel with 3D cylindrical gradient
            var barrelGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(darkShade, 0.0),
                    new GradientStop(opaqueColor, 0.30),
                    new GradientStop(lightHighlight, 0.55),
                    new GradientStop(opaqueColor, 0.80),
                    new GradientStop(darkShade, 1.0)
                ]
            };
            var barrel = new Path
            {
                Data = Geometry.Parse("M 18,4 L 46,4 L 46,28 L 18,28 Z"),
                Fill = barrelGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(230, 232, 236)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(barrel);

            // Brushed metallic ring band
            var ringGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(110, 114, 122), 0.0),
                    new GradientStop(Color.FromRgb(235, 238, 242), 0.45),
                    new GradientStop(Color.FromRgb(120, 124, 132), 1.0)
                ]
            };
            var band = new Rectangle { Width = 28, Height = 5.5, Fill = ringGrad };
            Canvas.SetLeft(band, 18);
            Canvas.SetTop(band, 26);
            canvas.Children.Add(band);

            // Sleek tapered dark nose cone
            var coneGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(24, 24, 28), 0.0),
                    new GradientStop(Color.FromRgb(64, 66, 74), 0.42),
                    new GradientStop(Color.FromRgb(22, 22, 26), 1.0)
                ]
            };
            var cone = new Path
            {
                Data = Geometry.Parse("M 18,31.5 L 46,31.5 L 38.5,58 L 25.5,58 Z"),
                Fill = coneGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(230, 232, 236)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(cone);

            // Precision ink tip showing exact RGB + Transparency
            var tip = new Path
            {
                Data = Geometry.Parse("M 25.5,58 L 38.5,58 L 32,76 Z"),
                Fill = new SolidColorBrush(fullColor),
                Stroke = new SolidColorBrush(Color.FromRgb(235, 238, 242)),
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(tip);
        }
        else if (kind == DrawingToolKind.Highlighter)
        {
            // Broad flat marker barrel with glossy gradient
            var barrelGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(darkShade, 0.0),
                    new GradientStop(opaqueColor, 0.25),
                    new GradientStop(lightHighlight, 0.52),
                    new GradientStop(opaqueColor, 0.80),
                    new GradientStop(darkShade, 1.0)
                ]
            };
            var barrel = new Path
            {
                Data = Geometry.Parse("M 11,4 L 53,4 L 53,29 L 11,29 Z"),
                Fill = barrelGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(230, 232, 236)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(barrel);

            // Tapered dark chisel housing
            var housingGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(26, 26, 30), 0.0),
                    new GradientStop(Color.FromRgb(64, 66, 74), 0.45),
                    new GradientStop(Color.FromRgb(24, 24, 28), 1.0)
                ]
            };
            var housing = new Path
            {
                Data = Geometry.Parse("M 11,29 L 53,29 L 44,54 L 20,54 Z"),
                Fill = housingGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(230, 232, 236)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(housing);

            // Angled chisel felt nib (shows real transparency cleanly!)
            var nib = new Path
            {
                Data = Geometry.Parse("M 21,54 L 43,54 L 41,69 L 21,76 Z"),
                Fill = new SolidColorBrush(fullColor),
                Stroke = new SolidColorBrush(Color.FromRgb(235, 238, 242)),
                StrokeThickness = 2.1,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(nib);

            // Subtle chisel bevel shine
            var shine = new Path
            {
                Data = Geometry.Parse("M 24,57 L 29,57 L 28,70 L 24,72 Z"),
                Fill = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255))
            };
            canvas.Children.Add(shine);
        }
        else
        {
            // High-resolution OneNote-style block rubber eraser
            var sleeveGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(76, 78, 86), 0.0),
                    new GradientStop(Color.FromRgb(138, 142, 152), 0.38),
                    new GradientStop(Color.FromRgb(94, 96, 106), 0.78),
                    new GradientStop(Color.FromRgb(66, 68, 76), 1.0)
                ]
            };
            var sleeve = new Path
            {
                Data = Geometry.Parse("M 14,4 L 50,4 L 50,35 L 14,35 Z"),
                Fill = sleeveGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(232, 234, 238)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(sleeve);

            // Charcoal rubber grip collar
            var collar = new Path
            {
                Data = Geometry.Parse("M 14,35 L 50,35 L 50,51 L 14,51 Z"),
                Fill = new SolidColorBrush(Color.FromRgb(28, 28, 32)),
                Stroke = new SolidColorBrush(Color.FromRgb(232, 234, 238)),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(collar);

            // Smooth purple-magenta rubber eraser tip with 3D highlight
            var rubberGrad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(134, 52, 206), 0.0),
                    new GradientStop(Color.FromRgb(196, 114, 250), 0.42),
                    new GradientStop(Color.FromRgb(154, 68, 224), 1.0)
                ]
            };
            var rubber = new Path
            {
                Data = Geometry.Parse("M 18,51 L 46,51 L 46,66 Q 46,74 38,74 L 26,74 Q 18,74 18,66 Z"),
                Fill = rubberGrad,
                Stroke = new SolidColorBrush(Color.FromRgb(235, 238, 242)),
                StrokeThickness = 2.3,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(rubber);

            // Subtle specular highlight on rubber edge
            var highlight = new Rectangle
            {
                Width = 5,
                Height = 15,
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255))
            };
            Canvas.SetLeft(highlight, 23);
            Canvas.SetTop(highlight, 55);
            canvas.Children.Add(highlight);
        }

        return new Viewbox
        {
            Width = width,
            Height = height,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    public static UIElement BuildSlotIcon(DrawingToolPreset preset, bool isActive)
    {
        var root = new Grid { Width = 36, Height = 36 };
        var vector = BuildHighResToolVector(preset.Kind, preset.ColorArgb, width: 22, height: 28);
        root.Children.Add(vector);

        if (isActive)
        {
            var chevron = new TextBlock
            {
                Text = "⌄",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 1, -2)
            };
            chevron.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
            root.Children.Add(chevron);
        }

        return root;
    }

    public static Border BuildToolConfigPopup(
        DrawingToolPreset preset,
        IReadOnlyList<uint> customPaletteColors,
        bool canDelete,
        Action onChanged,
        Action onRequestEyedropper,
        Action onRequestCustomRgba,
        Action onDelete,
        Action<uint>? onEditCustomColor = null,
        Action<uint>? onDeleteCustomColor = null,
        bool eraseAllLayers = false,
        Action<bool>? onEraseAllLayersChanged = null)
    {
        if (preset.Kind == DrawingToolKind.Eraser)
        {
            return BuildEraserPopup(preset, canDelete, onChanged, onDelete, eraseAllLayers, onEraseAllLayersChanged);
        }

        return BuildPenOrMarkerPopup(
            preset,
            customPaletteColors,
            canDelete,
            onChanged,
            onRequestEyedropper,
            onRequestCustomRgba,
            onDelete,
            onEditCustomColor,
            onDeleteCustomColor);
    }

    private static Border BuildEraserPopup(
        DrawingToolPreset preset,
        bool canDelete,
        Action onChanged,
        Action onDelete,
        bool eraseAllLayers = false,
        Action<bool>? onEraseAllLayersChanged = null)
    {
        var root = CreatePopupChrome(width: 228);
        var stack = new StackPanel();
        root.Child = stack;

        var thickLabel = new TextBlock
        {
            Text = $"{Math.Round(preset.Thickness)} px",
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var thickHeader = new DockPanel { Margin = new Thickness(12, 10, 12, 6) };
        DockPanel.SetDock(thickLabel, Dock.Right);
        thickHeader.Children.Add(thickLabel);
        thickHeader.Children.Add(new TextBlock
        {
            Text = "Thickness",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        });
        stack.Children.Add(thickHeader);

        stack.Children.Add(BuildThicknessDotsRow(
            preset,
            EraserThicknessStops,
            minVal: 6,
            maxVal: 64,
            stepDelta: 4,
            onUpdated: () =>
            {
                thickLabel.Text = $"{Math.Round(preset.Thickness)} px";
                onChanged();
            }));

        stack.Children.Add(CreateDivider());

        stack.Children.Add(new TextBlock
        {
            Text = "Types",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(12, 8, 12, 6)
        });

        Button? btnStroke = null;
        Button? btnPoint = null;

        void RefreshTypeHighlights()
        {
            var activeStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
            var normalStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
            if (btnStroke != null)
            {
                btnStroke.Style = preset.EraserMode == EraserMode.Stroke ? activeStyle : normalStyle;
            }
            if (btnPoint != null)
            {
                btnPoint.Style = preset.EraserMode == EraserMode.Point ? activeStyle : normalStyle;
            }
        }

        btnStroke = CreateIconMenuOptionButton(
            BuildHighResToolVector(DrawingToolKind.Eraser, 0xFFA855F7u, 15, 20),
            "Stroke Eraser",
            "Erases entire strokes on contact",
            () =>
            {
                preset.EraserMode = EraserMode.Stroke;
                RefreshTypeHighlights();
                onChanged();
            });

        btnPoint = CreateIconMenuOptionButton(
            BuildHighResToolVector(DrawingToolKind.Eraser, 0xFFC084FCu, 15, 20),
            "Point Eraser",
            "Splits strokes where the eraser passes",
            () =>
            {
                preset.EraserMode = EraserMode.Point;
                RefreshTypeHighlights();
                onChanged();
            });

        stack.Children.Add(btnStroke);
        stack.Children.Add(btnPoint);
        RefreshTypeHighlights();

        if (onEraseAllLayersChanged != null)
        {
            stack.Children.Add(CreateDivider());
            AddLayerScopeSection(stack, eraseAllLayers, onEraseAllLayersChanged);
        }

        stack.Children.Add(CreateDivider());
        stack.Children.Add(CreateDeleteButton(canDelete, onDelete));

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    private static void AddLayerScopeSection(StackPanel stack, bool initialAllLayers, Action<bool> onChanged)
    {
        stack.Children.Add(new TextBlock
        {
            Text = "Layer Scope",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Margin = new Thickness(12, 6, 12, 4)
        });

        bool allLayers = initialAllLayers;
        Button? btnCurrent = null;
        Button? btnAll = null;

        void RefreshScope()
        {
            var activeStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
            var normalStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
            if (btnCurrent != null) btnCurrent.Style = !allLayers ? activeStyle : normalStyle;
            if (btnAll != null) btnAll.Style = allLayers ? activeStyle : normalStyle;
        }

        btnCurrent = new Button
        {
            Content = "Current Layer Only",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 1, 6, 1),
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        btnCurrent.Click += (_, _) =>
        {
            allLayers = false;
            RefreshScope();
            onChanged(false);
        };

        btnAll = new Button
        {
            Content = "All Layers",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 1, 6, 4),
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        btnAll.Click += (_, _) =>
        {
            allLayers = true;
            RefreshScope();
            onChanged(true);
        };

        RefreshScope();
        stack.Children.Add(btnCurrent);
        stack.Children.Add(btnAll);
    }

    private static Border BuildPenOrMarkerPopup(
        DrawingToolPreset preset,
        IReadOnlyList<uint> customPaletteColors,
        bool canDelete,
        Action onChanged,
        Action onRequestEyedropper,
        Action onRequestCustomRgba,
        Action onDelete,
        Action<uint>? onEditCustomColor = null,
        Action<uint>? onDeleteCustomColor = null)
    {
        var root = CreatePopupChrome(width: 248);
        var stack = new StackPanel();
        root.Child = stack;

        // 1. Live Stroke Preview banner (checkerboard behind stroke shows transparency clearly)
        var previewBorder = new Border
        {
            Height = 46,
            Background = CreateLightCheckerboardBrush(),
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 64, 68)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(5, 5, 0, 0),
            ClipToBounds = true
        };
        var previewPath = new Path
        {
            Data = Geometry.Parse("M 18,24 C 66,14 110,34 166,22 C 192,17 212,24 230,23"),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        previewBorder.Child = previewPath;
        stack.Children.Add(previewBorder);

        // 2. Thickness section
        var thickStops = preset.Kind == DrawingToolKind.Highlighter ? MarkerThicknessStops : PenThicknessStops;
        double minT = preset.Kind == DrawingToolKind.Highlighter ? 4.0 : 0.6;
        double maxT = preset.Kind == DrawingToolKind.Highlighter ? 32.0 : 18.0;
        double stepT = preset.Kind == DrawingToolKind.Highlighter ? 2.0 : 0.6;

        var thickLabel = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var thickHeader = new DockPanel { Margin = new Thickness(12, 10, 12, 4) };
        DockPanel.SetDock(thickLabel, Dock.Right);
        thickHeader.Children.Add(thickLabel);
        thickHeader.Children.Add(new TextBlock
        {
            Text = "Thickness",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        });
        stack.Children.Add(thickHeader);

        Action? refreshVisuals = null;

        stack.Children.Add(BuildThicknessDotsRow(
            preset,
            thickStops,
            minT,
            maxT,
            stepT,
            onUpdated: () =>
            {
                refreshVisuals?.Invoke();
                onChanged();
            }));

        stack.Children.Add(CreateDivider());

        // 3. Colours palette: ALWAYS White (#1), Black (#2), then Custom Colors, then Default Swatches
        stack.Children.Add(new TextBlock
        {
            Text = "Colours",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(12, 8, 12, 6)
        });

        var orderedPalette = BuildOrderedPalette(customPaletteColors);
        var swatchGrid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 4,
            Margin = new Thickness(10, 0, 10, 8)
        };

        var swatchBorders = new List<(Border Border, uint SwatchArgb, bool IsCustom)>();

        bool isMarker = preset.Kind == DrawingToolKind.Highlighter;
        foreach (var (argb, isCustom) in orderedPalette)
        {
            byte sa = (!isCustom && isMarker) ? (byte)0x80 : (byte)((argb >> 24) & 0xFF);
            byte sr = (byte)((argb >> 16) & 0xFF);
            byte sg = (byte)((argb >> 8) & 0xFF);
            byte sb = (byte)(argb & 0xFF);

            string baseTip = sa < 255
                ? $"#{argb:X8} ({Math.Round(sa / 255.0 * 100)}% opacity)"
                : $"#{sr:X2}{sg:X2}{sb:X2}";
            var outer = new Border
            {
                Height = 28,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(3),
                Background = sa < 255 ? CreateLightCheckerboardBrush() : Brushes.Transparent,
                BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = isCustom && onEditCustomColor != null
                    ? $"{baseTip} — Right-click to edit"
                    : baseTip
            };
            outer.Child = new Border
            {
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromArgb(sa, sr, sg, sb))
            };

            uint capturedArgb = argb;
            bool capturedCustom = isCustom;
            if (isCustom && (onEditCustomColor != null || onDeleteCustomColor != null))
            {
                AttachCustomSwatchContextMenu(outer, capturedArgb, onEditCustomColor, onDeleteCustomColor);
            }
            outer.MouseLeftButtonUp += (_, _) =>
            {
                if (capturedCustom)
                {
                    // Custom colors preserve their chosen colour & opacity
                    preset.ColorArgb = capturedArgb;
                }
                else
                {
                    // Standard palette colors: Pen stays opaque (0xFF), Marker uses transparent alpha (0x80 default)
                    byte targetAlpha = preset.Kind == DrawingToolKind.Highlighter
                        ? (preset.Alpha < 255 ? preset.Alpha : (byte)0x80)
                        : (byte)0xFF;
                    preset.ColorArgb = ((uint)targetAlpha << 24) | (capturedArgb & 0x00FFFFFFu);
                }

                refreshVisuals?.Invoke();
                onChanged();
            };

            swatchBorders.Add((outer, argb, isCustom));
            swatchGrid.Children.Add(outer);
        }

        stack.Children.Add(swatchGrid);
        stack.Children.Add(CreateDivider());

        // 4. Colour Picker, Edit Selected Custom Colour, and Custom Colour buttons
        stack.Children.Add(CreateIconMenuOptionButton(
            CreateEyedropperIcon(),
            "Colour Picker",
            "Pick any colour from screen or PDF",
            onRequestEyedropper));

        Button? btnEditSelectedCustom = null;
        if (onEditCustomColor != null)
        {
            btnEditSelectedCustom = CreateIconMenuOptionButton(
                CreateEditPencilIcon(),
                "Edit Selected Colour...",
                "Edit this palette colour in place",
                () => onEditCustomColor(preset.ColorArgb));
            stack.Children.Add(btnEditSelectedCustom);
        }

        stack.Children.Add(CreateIconMenuOptionButton(
            CreatePaletteWheelIcon(),
            "Custom Colour...",
            "Choose a custom colour and add it to the palette",
            onRequestCustomRgba));

        stack.Children.Add(CreateDivider());
        stack.Children.Add(CreateDeleteButton(canDelete, onDelete));

        var customSet = new HashSet<uint>(customPaletteColors);
        refreshVisuals = () =>
        {
            var col = Color.FromArgb(preset.Alpha, preset.Red, preset.Green, preset.Blue);
            previewPath.Stroke = new SolidColorBrush(col);
            previewPath.StrokeThickness = Math.Clamp(preset.Thickness, 1.0, 28.0);
            thickLabel.Text = $"{preset.Thickness:0.#} px";

            foreach (var item in swatchBorders)
            {
                bool match = item.IsCustom
                    ? item.SwatchArgb == preset.ColorArgb
                    : (item.SwatchArgb & 0x00FFFFFFu) == (preset.ColorArgb & 0x00FFFFFFu);
                item.Border.BorderBrush = match
                    ? Brushes.White
                    : new SolidColorBrush(Color.FromRgb(72, 72, 78));
                item.Border.BorderThickness = new Thickness(match ? 2 : 1);
            }

            if (btnEditSelectedCustom != null)
            {
                btnEditSelectedCustom.Visibility = customSet.Contains(preset.ColorArgb)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        };

        refreshVisuals();
        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    /// <summary>
    /// Orders the palette with White first, Black second, then user Custom Colours (newest first),
    /// followed by curated standard swatches (deduplicated).
    /// </summary>
    public static List<(uint Argb, bool IsCustom)> BuildOrderedPalette(IReadOnlyList<uint> customColors)
    {
        var list = new List<(uint Argb, bool IsCustom)>
        {
            (PaletteWhiteArgb, false),
            (PaletteBlackArgb, false)
        };

        var seen = new HashSet<uint> { PaletteWhiteArgb, PaletteBlackArgb };

        foreach (var c in customColors)
        {
            if (seen.Add(c))
            {
                list.Add((c, true));
            }
        }

        foreach (var c in DefaultPaletteColors)
        {
            if (seen.Add(c))
            {
                list.Add((c, false));
            }
        }

        return list;
    }

    public static Border BuildAddToolMenuPopup(Action<DrawingToolKind> onAdd)
    {
        var root = CreatePopupChrome(width: 210);
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = "Add Tool",
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(12, 4, 12, 6)
        });

        stack.Children.Add(CreateIconMenuOptionButton(
            BuildHighResToolVector(DrawingToolKind.Pen, 0xFF9333EAu, 16, 22),
            "Pen",
            "Add a new customizable pen",
            () => onAdd(DrawingToolKind.Pen)));

        stack.Children.Add(CreateIconMenuOptionButton(
            BuildHighResToolVector(DrawingToolKind.Highlighter, 0x80FACC15u, 16, 22),
            "Marker / Highlighter",
            "Add a new translucent marker",
            () => onAdd(DrawingToolKind.Highlighter)));

        stack.Children.Add(CreateIconMenuOptionButton(
            BuildHighResToolVector(DrawingToolKind.Eraser, 0xFFA855F7u, 16, 22),
            "Eraser",
            "Add a new stroke or point eraser",
            () => onAdd(DrawingToolKind.Eraser)));

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    public static Border BuildSelectionModePopup(
        CanvasSelectionMode currentMode,
        Action<CanvasSelectionMode> onSelect,
        bool selectAllLayers = false,
        Action<bool>? onSelectAllLayersChanged = null)
    {
        var root = CreatePopupChrome(width: 222);
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = "Selection Mode",
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(12, 6, 12, 6)
        });

        var btnRect = CreateIconMenuOptionButton(
            CreateRectSelectIcon(),
            "Rectangle Select",
            "Drag a rectangle to select objects",
            () => onSelect(CanvasSelectionMode.Rectangle));

        var btnLasso = CreateIconMenuOptionButton(
            CreateLassoSelectIcon(),
            "Lasso Select",
            "Draw a freeform shape to select completely surrounded objects",
            () => onSelect(CanvasSelectionMode.Lasso));

        var activeStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
        btnRect.Style = currentMode == CanvasSelectionMode.Rectangle ? activeStyle : normalStyle;
        btnLasso.Style = currentMode == CanvasSelectionMode.Lasso ? activeStyle : normalStyle;

        stack.Children.Add(btnRect);
        stack.Children.Add(btnLasso);

        if (onSelectAllLayersChanged != null)
        {
            stack.Children.Add(CreateDivider());
            AddLayerScopeSection(stack, selectAllLayers, onSelectAllLayersChanged);
        }

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    public static UIElement BuildLineStyleButtonContent(StrokeLineStyle style)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var preview = CreateLineStylePreviewCanvas(style, width: 34, height: 16, strokeThickness: 2.6, useThemeForeground: true);
        row.Children.Add(preview);
        var caret = new TextBlock
        {
            Text = "⌄",
            FontSize = 10.5,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        caret.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        row.Children.Add(caret);
        return row;
    }

    public static Border BuildLineStylePopup(StrokeLineStyle currentStyle, Action<StrokeLineStyle> onSelect)
    {
        var root = CreatePopupChrome(width: 152);
        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
        root.Child = stack;

        (StrokeLineStyle Style, string Tooltip)[] options =
        [
            (StrokeLineStyle.Solid, "Solid Line"),
            (StrokeLineStyle.Dots, "Dots"),
            (StrokeLineStyle.TightDash, "Tight Dashes"),
            (StrokeLineStyle.MediumDash, "Medium Dashes"),
            (StrokeLineStyle.WideDash, "Half & Half Dashes")
        ];

        var activeStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");

        foreach (var (style, tooltip) in options)
        {
            var captured = style;
            var linePreview = CreateLineStylePreviewCanvas(style, width: 112, height: 18, strokeThickness: 3.0, useThemeForeground: false);
            var btn = new Button
            {
                Style = currentStyle == style ? activeStyle : normalStyle,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(6, 2, 6, 2),
                ToolTip = tooltip,
                Content = linePreview
            };
            btn.Click += (_, _) => onSelect(captured);
            stack.Children.Add(btn);
        }

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    private static Canvas CreateLineStylePreviewCanvas(
        StrokeLineStyle style,
        double width,
        double height,
        double strokeThickness,
        bool useThemeForeground)
    {
        var c = new Canvas
        {
            Width = width,
            Height = height,
            VerticalAlignment = VerticalAlignment.Center
        };

        double cy = height * 0.5;
        var line = new Line
        {
            X1 = 3,
            Y1 = cy,
            X2 = width - 3,
            Y2 = cy,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashCap = PenLineCap.Round
        };

        if (useThemeForeground)
        {
            line.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        }
        else
        {
            line.Stroke = Brushes.White;
        }

        var dashSpec = BetterNotes.Core.Canvas.StrokeGeometry.GetDashPatternMultipliers(style);
        if (dashSpec is { } ds)
        {
            line.StrokeDashArray = new DoubleCollection([ds.DashMultiplier, ds.GapMultiplier]);
        }

        c.Children.Add(line);
        return c;
    }

    public static Border BuildSelectionColorPopup(
        uint currentColorArgb,
        IReadOnlyList<uint> customPaletteColors,
        Action<uint, bool> onColorSelected,
        Action onRequestEyedropper,
        Action onRequestCustomRgba,
        string title = "Selection Style",
        bool allowNoColor = false,
        Action? onNoColor = null,
        string noColorLabel = "No Fill (Transparent)",
        double? currentThickness = null,
        bool isHighlighterThickness = false,
        Action<double>? onThicknessSelected = null,
        StrokeLineStyle? currentLineStyle = null,
        Action<StrokeLineStyle>? onLineStyleSelected = null,
        Action<uint>? onEditCustomColor = null,
        Action<uint>? onDeleteCustomColor = null,
        double? currentBorderThickness = null,
        Action<double>? onBorderThicknessSelected = null,
        double? currentCornerRadius = null,
        Action<double>? onCornerRadiusSelected = null)
    {
        var root = CreatePopupChrome(width: 252);
        var stack = new StackPanel();
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(12, 10, 12, 6)
        });

        // Optional Thickness section (for ink strokes)
        if (currentThickness is { } initialThickness && onThicknessSelected != null)
        {
            double thicknessVal = initialThickness;
            var thickStops = isHighlighterThickness ? MarkerThicknessStops : PenThicknessStops;
            double minT = isHighlighterThickness ? 4.0 : 0.6;
            double maxT = isHighlighterThickness ? 32.0 : 18.0;
            double stepT = isHighlighterThickness ? 2.0 : 0.6;

            var thickLabel = new TextBlock
            {
                Text = $"{thicknessVal:0.#} px",
                Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            var thickHeader = new DockPanel { Margin = new Thickness(12, 2, 12, 2) };
            DockPanel.SetDock(thickLabel, Dock.Right);
            thickHeader.Children.Add(thickLabel);
            thickHeader.Children.Add(new TextBlock
            {
                Text = "Thickness",
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5
            });
            stack.Children.Add(thickHeader);

            stack.Children.Add(BuildThicknessDotsRow(
                getValue: () => thicknessVal,
                setValue: v =>
                {
                    thicknessVal = v;
                    thickLabel.Text = $"{thicknessVal:0.#} px";
                    onThicknessSelected(v);
                },
                stops: thickStops,
                minVal: minT,
                maxVal: maxT,
                stepDelta: stepT));
        }

        // Optional Line Style row (for ink strokes)
        if (currentLineStyle is { } initialStyle && onLineStyleSelected != null)
        {
            var activeStyle = initialStyle;
            stack.Children.Add(new TextBlock
            {
                Text = "Line Style",
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                Margin = new Thickness(12, 2, 12, 4)
            });

            (StrokeLineStyle Style, string Tooltip)[] lineOptions =
            [
                (StrokeLineStyle.Solid, "Solid"),
                (StrokeLineStyle.Dots, "Dots"),
                (StrokeLineStyle.TightDash, "Tight Dashes"),
                (StrokeLineStyle.MediumDash, "Medium Dashes"),
                (StrokeLineStyle.WideDash, "Wide Dashes")
            ];

            var styleGrid = new System.Windows.Controls.Primitives.UniformGrid
            {
                Columns = 5,
                Margin = new Thickness(10, 0, 10, 6)
            };
            var activeBtnStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
            var normalBtnStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
            var styleButtons = new List<(Button Btn, StrokeLineStyle Style)>();

            foreach (var (style, tip) in lineOptions)
            {
                var captured = style;
                var btn = new Button
                {
                    Style = style == activeStyle ? activeBtnStyle : normalBtnStyle,
                    Padding = new Thickness(2, 5, 2, 5),
                    Margin = new Thickness(2),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    ToolTip = tip,
                    Content = CreateLineStylePreviewCanvas(style, width: 34, height: 14, strokeThickness: 2.4, useThemeForeground: false)
                };
                btn.Click += (_, _) =>
                {
                    activeStyle = captured;
                    foreach (var pair in styleButtons)
                    {
                        pair.Btn.Style = pair.Style == activeStyle ? activeBtnStyle : normalBtnStyle;
                    }
                    onLineStyleSelected(captured);
                };
                styleButtons.Add((btn, style));
                styleGrid.Children.Add(btn);
            }

            stack.Children.Add(styleGrid);
            stack.Children.Add(CreateDivider());
        }
        else if (currentThickness.HasValue && onThicknessSelected != null)
        {
            stack.Children.Add(CreateDivider());
        }

        // Optional Text Box Border Thickness & Corner Radius controls
        if (currentBorderThickness is { } initBt && onBorderThicknessSelected != null)
        {
            double activeBt = initBt;
            stack.Children.Add(new TextBlock
            {
                Text = "Border Thickness",
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                Margin = new Thickness(12, 2, 12, 4)
            });

            double[] btStops = [1.0, 1.5, 2.5, 4.0, 6.0];
            var btGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(10, 0, 10, 6) };
            var actStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
            var normStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
            var btBtns = new List<(Button Btn, double Val)>();
            foreach (double v in btStops)
            {
                double cap = v;
                var b = new Button
                {
                    Content = $"{v:0.#}",
                    Style = Math.Abs(activeBt - v) < 0.35 ? actStyle : normStyle,
                    Padding = new Thickness(2, 4, 2, 4),
                    Margin = new Thickness(2),
                    FontSize = 11.5,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                b.Click += (_, _) =>
                {
                    activeBt = cap;
                    foreach (var p in btBtns) p.Btn.Style = Math.Abs(p.Val - activeBt) < 0.1 ? actStyle : normStyle;
                    onBorderThicknessSelected(cap);
                };
                btBtns.Add((b, v));
                btGrid.Children.Add(b);
            }
            stack.Children.Add(btGrid);
        }

        if (currentCornerRadius is { } initCr && onCornerRadiusSelected != null)
        {
            double activeCr = initCr;
            stack.Children.Add(new TextBlock
            {
                Text = "Corner Radius",
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                Margin = new Thickness(12, 2, 12, 4)
            });

            double[] crStops = [0.0, 4.0, 8.0, 14.0, 20.0];
            var crGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(10, 0, 10, 6) };
            var actStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
            var normStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
            var crBtns = new List<(Button Btn, double Val)>();
            foreach (double v in crStops)
            {
                double cap = v;
                var b = new Button
                {
                    Content = $"{v:0}",
                    Style = Math.Abs(activeCr - v) < 1.5 ? actStyle : normStyle,
                    Padding = new Thickness(2, 4, 2, 4),
                    Margin = new Thickness(2),
                    FontSize = 11.5,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                b.Click += (_, _) =>
                {
                    activeCr = cap;
                    foreach (var p in crBtns) p.Btn.Style = Math.Abs(p.Val - activeCr) < 0.5 ? actStyle : normStyle;
                    onCornerRadiusSelected(cap);
                };
                crBtns.Add((b, v));
                crGrid.Children.Add(b);
            }
            stack.Children.Add(crGrid);
            stack.Children.Add(CreateDivider());
        }
        else if (currentBorderThickness.HasValue && onBorderThicknessSelected != null)
        {
            stack.Children.Add(CreateDivider());
        }

        if (allowNoColor && onNoColor != null)
        {
            var noColorCanvas = new Canvas { Width = 16, Height = 16 };
            noColorCanvas.Children.Add(new Rectangle
            {
                Width = 14,
                Height = 14,
                Stroke = new SolidColorBrush(Color.FromRgb(180, 184, 194)),
                StrokeThickness = 1.2,
                Fill = Brushes.Transparent,
                RadiusX = 2,
                RadiusY = 2
            });
            noColorCanvas.Children.Add(new Line
            {
                X1 = 1, Y1 = 13, X2 = 13, Y2 = 1,
                Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
                StrokeThickness = 1.6
            });
            Canvas.SetLeft(noColorCanvas.Children[0], 1);
            Canvas.SetTop(noColorCanvas.Children[0], 1);

            var noFillBtn = CreateIconMenuOptionButton(
                noColorCanvas,
                noColorLabel,
                "Remove colour",
                onNoColor);
            if ((currentColorArgb >> 24) == 0)
            {
                noFillBtn.Background = new SolidColorBrush(Color.FromArgb(0x38, 0x7C, 0x3A, 0xED));
            }
            stack.Children.Add(noFillBtn);
            stack.Children.Add(CreateDivider());
        }

        var orderedPalette = BuildOrderedPalette(customPaletteColors);
        var swatchGrid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 4,
            Margin = new Thickness(10, 4, 10, 8)
        };

        bool isMarker = isHighlighterThickness;
        foreach (var (argb, isCustom) in orderedPalette)
        {
            byte sa = (!isCustom && isMarker) ? (byte)0x80 : (byte)((argb >> 24) & 0xFF);
            byte sr = (byte)((argb >> 16) & 0xFF);
            byte sg = (byte)((argb >> 8) & 0xFF);
            byte sb = (byte)(argb & 0xFF);

            bool match = isCustom
                ? argb == currentColorArgb
                : (argb & 0x00FFFFFFu) == (currentColorArgb & 0x00FFFFFFu);

            string baseTip = sa < 255
                ? $"#{argb:X8} ({Math.Round(sa / 255.0 * 100)}% opacity)"
                : $"#{sr:X2}{sg:X2}{sb:X2}";

            var outer = new Border
            {
                Height = 28,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(3),
                Background = sa < 255 ? CreateLightCheckerboardBrush() : Brushes.Transparent,
                BorderBrush = match ? Brushes.White : new SolidColorBrush(Color.FromRgb(72, 72, 78)),
                BorderThickness = new Thickness(match ? 2 : 1),
                Cursor = Cursors.Hand,
                ToolTip = isCustom && onEditCustomColor != null
                    ? $"{baseTip} — Right-click to edit"
                    : baseTip
            };
            outer.Child = new Border
            {
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromArgb(sa, sr, sg, sb))
            };

            uint capturedArgb = argb;
            bool capturedCustom = isCustom;
            if (isCustom && (onEditCustomColor != null || onDeleteCustomColor != null))
            {
                AttachCustomSwatchContextMenu(outer, capturedArgb, onEditCustomColor, onDeleteCustomColor);
            }
            outer.MouseLeftButtonUp += (_, _) => onColorSelected(capturedArgb, capturedCustom);
            swatchGrid.Children.Add(outer);
        }

        stack.Children.Add(swatchGrid);
        stack.Children.Add(CreateDivider());

        stack.Children.Add(CreateIconMenuOptionButton(
            CreateEyedropperIcon(),
            "Colour Picker",
            "Pick any colour from screen or PDF",
            onRequestEyedropper));

        if (onEditCustomColor != null && customPaletteColors.Contains(currentColorArgb))
        {
            stack.Children.Add(CreateIconMenuOptionButton(
                CreateEditPencilIcon(),
                "Edit Selected Colour...",
                "Edit this palette colour in place",
                () => onEditCustomColor(currentColorArgb)));
        }

        stack.Children.Add(CreateIconMenuOptionButton(
            CreatePaletteWheelIcon(),
            "Custom Colour...",
            "Choose a custom colour",
            onRequestCustomRgba));

        stack.Margin = new Thickness(0, 0, 0, 4);
        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    public static UIElement BuildShapesButtonContent()
    {
        var icon = new Canvas { Width = 20, Height = 18, VerticalAlignment = VerticalAlignment.Center };

        // Blue filled square behind outlined circle (matching OneNote Shapes icon)
        var sq = new Rectangle
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
            Stroke = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD)),
            StrokeThickness = 0.8,
            RadiusX = 1,
            RadiusY = 1
        };
        Canvas.SetLeft(sq, 1);
        Canvas.SetTop(sq, 1);
        icon.Children.Add(sq);

        var circleBg = new Ellipse
        {
            Width = 11.5,
            Height = 11.5,
            Fill = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x30)),
            StrokeThickness = 1.4
        };
        circleBg.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        Canvas.SetLeft(circleBg, 7);
        Canvas.SetTop(circleBg, 5.5);
        icon.Children.Add(circleBg);

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(icon);
        var chevron = new TextBlock
        {
            Text = "⌄",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        panel.Children.Add(chevron);
        return panel;
    }

    public static Border BuildShapesPopup(
        CanvasShapeKind? activeShape,
        bool lockDrawingMode,
        bool snapToGrid,
        Action<CanvasShapeKind> onSelectShape,
        Action onToggleLockMode,
        Action onToggleSnapToGrid)
    {
        var root = CreatePopupChrome(width: 248);
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        root.Child = stack;

        void AddSectionHeader(string label)
        {
            stack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Margin = new Thickness(12, 8, 12, 6)
            });
        }

        UIElement BuildShapeGrid(params (CanvasShapeKind Kind, string Tooltip)[] items)
        {
            var wrap = new WrapPanel { Margin = new Thickness(8, 0, 8, 6) };
            foreach (var (kind, tip) in items)
            {
                bool isSelected = activeShape == kind;
                var btn = new Button
                {
                    Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
                    Width = 36,
                    Height = 34,
                    Padding = new Thickness(3),
                    Margin = new Thickness(1),
                    ToolTip = tip,
                    Content = CreateShapePreviewIcon(kind)
                };
                if (isSelected)
                {
                    btn.Background = new SolidColorBrush(Color.FromArgb(0x55, 0x7C, 0x3A, 0xED));
                    btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA));
                    btn.BorderThickness = new Thickness(1);
                }
                var captured = kind;
                btn.Click += (_, _) => onSelectShape(captured);
                wrap.Children.Add(btn);
            }
            return wrap;
        }

        AddSectionHeader("Lines");
        stack.Children.Add(BuildShapeGrid(
            (CanvasShapeKind.Line, "Straight Line (hold Shift for 45° snap)"),
            (CanvasShapeKind.Arrow, "Arrow"),
            (CanvasShapeKind.DoubleArrow, "Double-Headed Arrow"),
            (CanvasShapeKind.ElbowLine, "Elbow / Right-Angle Line"),
            (CanvasShapeKind.ElbowArrow, "Elbow Arrow"),
            (CanvasShapeKind.ElbowDoubleArrow, "Elbow Double Arrow")));

        stack.Children.Add(CreateDivider());
        AddSectionHeader("Basic Shapes");
        stack.Children.Add(BuildShapeGrid(
            (CanvasShapeKind.Rectangle, "Rectangle (hold Shift for Square)"),
            (CanvasShapeKind.Ellipse, "Oval / Circle (hold Shift for Circle)"),
            (CanvasShapeKind.Parallelogram, "Parallelogram"),
            (CanvasShapeKind.Triangle, "Triangle"),
            (CanvasShapeKind.Diamond, "Diamond / Rhombus"),
            (CanvasShapeKind.Pentagon, "Pentagon"),
            (CanvasShapeKind.Hexagon, "Hexagon"),
            (CanvasShapeKind.Star, "5-Pointed Star"),
            (CanvasShapeKind.Polygon, "Custom Polygon — Click corners, then click start or double-click / Enter to close"),
            (CanvasShapeKind.ClosedLoop, "Freeform Closed Loop — Draw any closed shape like Lasso, auto-closes on release")));

        stack.Children.Add(CreateDivider());
        AddSectionHeader("Graphs");
        stack.Children.Add(BuildShapeGrid(
            (CanvasShapeKind.Graph1Quadrant, "1st Quadrant Coordinate Axes (X/Y)"),
            (CanvasShapeKind.Graph4Quadrant, "4-Quadrant Coordinate Axes (X/Y)"),
            (CanvasShapeKind.Graph3D, "3D Coordinate Axes (X/Y/Z)")));

        stack.Children.Add(CreateDivider());

        // Lock Drawing Mode toggle
        var lockIcon = CreateLockDrawingModeIcon();
        var lockBtn = CreateIconMenuOptionButton(
            lockIcon,
            "Lock Drawing Mode",
            "Keep drawing multiple shapes without switching back to freehand ink",
            onToggleLockMode);
        if (lockDrawingMode)
        {
            lockBtn.Background = new SolidColorBrush(Color.FromArgb(0x48, 0x7C, 0x3A, 0xED));
        }
        stack.Children.Add(lockBtn);

        // Snap To Grid toggle
        var snapIcon = CreateSnapToGridIcon();
        var snapBtn = CreateIconMenuOptionButton(
            snapIcon,
            "Snap To Grid",
            "Align shape corners to the page grid spacing",
            onToggleSnapToGrid);
        if (snapToGrid)
        {
            snapBtn.Background = new SolidColorBrush(Color.FromArgb(0x48, 0x7C, 0x3A, 0xED));
        }
        stack.Children.Add(snapBtn);

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    private static Canvas CreateShapePreviewIcon(CanvasShapeKind kind)
    {
        var c = new Canvas { Width = 24, Height = 22 };
        var stroke = new SolidColorBrush(Color.FromRgb(226, 232, 240));
        stroke.Freeze();

        void AddLine(double x1, double y1, double x2, double y2, double t = 1.45)
        {
            c.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = stroke,
                StrokeThickness = t,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }

        void AddPoly(bool closed, params (double X, double Y)[] pts)
        {
            var pc = new PointCollection();
            foreach (var (x, y) in pts) pc.Add(new Point(x, y));
            if (closed)
            {
                c.Children.Add(new Polygon
                {
                    Points = pc,
                    Stroke = stroke,
                    StrokeThickness = 1.45,
                    StrokeLineJoin = PenLineJoin.Round,
                    Fill = Brushes.Transparent
                });
            }
            else
            {
                c.Children.Add(new Polyline
                {
                    Points = pc,
                    Stroke = stroke,
                    StrokeThickness = 1.45,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
            }
        }

        void AddTinyAxisLabel(string txt, double x, double y)
        {
            var tb = new TextBlock
            {
                Text = txt,
                Foreground = stroke,
                FontSize = 7.5,
                FontWeight = FontWeights.SemiBold
            };
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            c.Children.Add(tb);
        }

        switch (kind)
        {
            case CanvasShapeKind.Line:
                AddLine(4, 4, 20, 18);
                break;

            case CanvasShapeKind.Arrow:
                AddLine(4, 4, 19, 18);
                AddPoly(false, (14.5, 18), (19.5, 18), (19, 13));
                break;

            case CanvasShapeKind.DoubleArrow:
                AddLine(4.5, 4.5, 19.5, 17.5);
                AddPoly(false, (9, 4.5), (4.5, 4.5), (5, 9));
                AddPoly(false, (15, 17.5), (19.5, 17.5), (19, 13));
                break;

            case CanvasShapeKind.ElbowLine:
                AddPoly(false, (4, 6), (18, 6), (18, 18));
                break;

            case CanvasShapeKind.ElbowArrow:
                AddPoly(false, (4, 6), (17, 6), (17, 17.5));
                AddPoly(false, (13.5, 14.5), (17, 18), (20.5, 14.5));
                break;

            case CanvasShapeKind.ElbowDoubleArrow:
                AddPoly(false, (5, 6), (17, 6), (17, 17.5));
                AddPoly(false, (8, 3), (4.5, 6), (8, 9));
                AddPoly(false, (13.5, 14.5), (17, 18), (20.5, 14.5));
                break;

            case CanvasShapeKind.Rectangle:
                var rect = new Rectangle { Width = 18, Height = 12, Stroke = stroke, StrokeThickness = 1.45, RadiusX = 0.5, RadiusY = 0.5 };
                Canvas.SetLeft(rect, 3);
                Canvas.SetTop(rect, 5);
                c.Children.Add(rect);
                break;

            case CanvasShapeKind.Ellipse:
                var ell = new Ellipse { Width = 18, Height = 12, Stroke = stroke, StrokeThickness = 1.45 };
                Canvas.SetLeft(ell, 3);
                Canvas.SetTop(ell, 5);
                c.Children.Add(ell);
                break;

            case CanvasShapeKind.Parallelogram:
                AddPoly(true, (7, 4), (21, 4), (17, 18), (3, 18));
                break;

            case CanvasShapeKind.Triangle:
                AddPoly(true, (12, 3.5), (21, 18.5), (3, 18.5));
                break;

            case CanvasShapeKind.Diamond:
                AddPoly(true, (12, 3), (20.5, 11), (12, 19), (3.5, 11));
                break;

            case CanvasShapeKind.Pentagon:
                AddPoly(true, (12, 3), (21, 9.5), (17.5, 19), (6.5, 19), (3, 9.5));
                break;

            case CanvasShapeKind.Hexagon:
                AddPoly(true, (7.5, 4), (16.5, 4), (21, 11), (16.5, 18), (7.5, 18), (3, 11));
                break;

            case CanvasShapeKind.Star:
                AddPoly(true,
                    (12, 2.5), (14.4, 8.2), (20.6, 8.7), (15.8, 12.7), (17.3, 18.8),
                    (12, 15.5), (6.7, 18.8), (8.2, 12.7), (3.4, 8.7), (9.6, 8.2));
                break;

            case CanvasShapeKind.Polygon:
                // Irregular multi-corner polygon with small vertex dots
                AddPoly(true, (4, 8), (11, 3.5), (20.5, 7), (17.5, 18.5), (6.5, 17));
                foreach (var (vx, vy) in new[] { (4.0, 8.0), (11.0, 3.5), (20.5, 7.0), (17.5, 18.5), (6.5, 17.0) })
                {
                    var dot = new Ellipse { Width = 3.2, Height = 3.2, Fill = stroke };
                    Canvas.SetLeft(dot, vx - 1.6);
                    Canvas.SetTop(dot, vy - 1.6);
                    c.Children.Add(dot);
                }
                break;

            case CanvasShapeKind.ClosedLoop:
                // Organic smooth freeform closed loop (like a fillable lasso shape)
                var loopPath = new Path
                {
                    Stroke = stroke,
                    StrokeThickness = 1.45,
                    Fill = Brushes.Transparent,
                    Data = Geometry.Parse("M 6,14 C 2.5,9 6,3.5 12.5,4.5 C 18,5.5 21.5,9.5 19.5,14.5 C 17.5,19 13,17.5 10.5,18.5 C 7.5,19.5 8,16.5 6,14 Z")
                };
                c.Children.Add(loopPath);
                break;

            case CanvasShapeKind.Graph1Quadrant:
                AddPoly(false, (8, 3), (8, 16), (21, 16));
                AddTinyAxisLabel("Y", 2, 1);
                AddTinyAxisLabel("X", 15, 14.5);
                break;

            case CanvasShapeKind.Graph4Quadrant:
                AddLine(12, 3, 12, 19);
                AddLine(3, 11, 21, 11);
                AddTinyAxisLabel("Y", 5, 1);
                AddTinyAxisLabel("X", 16, 11.5);
                break;

            case CanvasShapeKind.Graph3D:
                AddLine(11, 3, 11, 13);
                AddLine(11, 13, 21, 13);
                AddLine(11, 13, 4, 20);
                AddTinyAxisLabel("Y", 5, 1);
                AddTinyAxisLabel("X", 16.5, 13.5);
                AddTinyAxisLabel("Z", 9.5, 14);
                break;
        }

        return c;
    }

    private static Canvas CreateLockDrawingModeIcon()
    {
        var c = new Canvas { Width = 18, Height = 18 };
        var stroke = new SolidColorBrush(Color.FromRgb(212, 216, 224));
        stroke.Freeze();
        for (int i = 0; i < 3; i++)
        {
            var r = new Rectangle
            {
                Width = 8,
                Height = 8,
                Stroke = stroke,
                StrokeThickness = 1.2,
                Fill = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x28))
            };
            Canvas.SetLeft(r, 1 + (i * 4));
            Canvas.SetTop(r, 1 + (i * 4));
            c.Children.Add(r);
        }
        return c;
    }

    private static Canvas CreateSnapToGridIcon()
    {
        var c = new Canvas { Width = 18, Height = 18 };
        var stroke = new SolidColorBrush(Color.FromRgb(212, 216, 224));
        stroke.Freeze();
        var outer = new Rectangle { Width = 14, Height = 14, Stroke = stroke, StrokeThickness = 1.2 };
        Canvas.SetLeft(outer, 2);
        Canvas.SetTop(outer, 2);
        c.Children.Add(outer);

        c.Children.Add(new Line { X1 = 6, Y1 = 2, X2 = 6, Y2 = 16, Stroke = stroke, StrokeThickness = 0.8 });
        c.Children.Add(new Line { X1 = 12, Y1 = 2, X2 = 12, Y2 = 16, Stroke = stroke, StrokeThickness = 0.8 });
        c.Children.Add(new Line { X1 = 2, Y1 = 6, X2 = 16, Y2 = 6, Stroke = stroke, StrokeThickness = 0.8 });
        c.Children.Add(new Line { X1 = 2, Y1 = 12, X2 = 16, Y2 = 12, Stroke = stroke, StrokeThickness = 0.8 });
        return c;
    }

    public static UIElement CreatePaletteWheelBadge(double size = 14)
    {
        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(new Ellipse
        {
            Width = size,
            Height = size,
            Stroke = new SolidColorBrush(Color.FromRgb(229, 231, 235)),
            StrokeThickness = 1,
            Fill = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromRgb(244, 63, 94), 0.0),
                    new(Color.FromRgb(250, 204, 21), 0.35),
                    new(Color.FromRgb(34, 197, 94), 0.65),
                    new(Color.FromRgb(59, 130, 246), 1.0)
                },
                new Point(0, 0),
                new Point(1, 1))
        });
        return grid;
    }

    private static readonly double[] RuledSpacings = [20.0, 28.0, 38.0, 52.0];
    private static readonly double[] GridSpacings = [18.0, 26.0, 38.0, 54.0];
    private static readonly uint[] RuleLineColorPresets =
    [
        0xFF93C5FDu, 0xFFBFDBFEu, 0xFFCBD5E1u, 0xFF94A3B8u,
        0xFFFDE047u, 0xFF86EFACu, 0xFFF9A8D4u, 0xFFC4B5FDu
    ];

    public static UIElement CreateFormatBackgroundIcon(double size = 16)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var frame = new Rectangle
        {
            Width = 18,
            Height = 18,
            Stroke = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
            StrokeThickness = 1.4,
            Fill = new SolidColorBrush(Color.FromRgb(30, 30, 34))
        };
        Canvas.SetLeft(frame, 3);
        Canvas.SetTop(frame, 3);
        c.Children.Add(frame);

        var lineBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        foreach (double y in new[] { 8.0, 12.0, 16.0 })
        {
            c.Children.Add(new Line { X1 = 4, Y1 = y, X2 = 20, Y2 = y, Stroke = lineBrush, StrokeThickness = 1.2 });
        }
        c.Children.Add(new Line
        {
            X1 = 7.5, Y1 = 4, X2 = 7.5, Y2 = 20,
            Stroke = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            StrokeThickness = 1.2
        });

        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateAddPageIcon(double size = 15)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var box = new Path
        {
            Data = Geometry.Parse("M 14,4 L 6,4 Q 4,4 4,6 L 4,18 Q 4,20 6,20 L 18,20 Q 20,20 20,18 L 20,10"),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent
        };
        box.SetResourceReference(Shape.StrokeProperty, "OneNotePurple");
        c.Children.Add(box);

        var pen = new Path
        {
            Data = Geometry.Parse("M 11,13 L 20,4"),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        pen.SetResourceReference(Shape.StrokeProperty, "OneNotePurple");
        c.Children.Add(pen);

        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateSortPagesIcon(double size = 16)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        // Downward arrow on left
        var arrow = new Path
        {
            Data = Geometry.Parse("M 7,4 L 7,19 M 3.5,15.5 L 7,19.5 L 10.5,15.5"),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        arrow.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(arrow);

        // 3 descending horizontal bars on right (exact match to OneNote sort icon)
        foreach (var (y, x2) in new (double, double)[] { (6, 21), (11, 18.5), (16, 15.5) })
        {
            var bar = new Line
            {
                X1 = 12,
                Y1 = y,
                X2 = x2,
                Y2 = y,
                StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            bar.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
            c.Children.Add(bar);
        }

        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static Border BuildPageSortPopup(PageSortMode currentMode, Action<PageSortMode> onSelect)
    {
        var root = CreatePopupChrome(width: 176);
        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
        root.Child = stack;

        var items = new (PageSortMode Mode, string Label)[]
        {
            (PageSortMode.None, "None"),
            (PageSortMode.Alphabetical, "Alphabetical"),
            (PageSortMode.DateCreated, "Date Created"),
            (PageSortMode.DateModified, "Date Modified")
        };

        foreach (var (mode, label) in items)
        {
            bool isChecked = mode == currentMode;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            // OneNote-style boxed checkmark on active sort mode
            var checkBox = new Border
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(0, 0, 10, 0),
                BorderBrush = isChecked ? new SolidColorBrush(Color.FromRgb(185, 185, 195)) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Background = isChecked ? new SolidColorBrush(Color.FromRgb(50, 50, 56)) : Brushes.Transparent,
                Child = isChecked
                    ? new TextBlock
                    {
                        Text = "✓",
                        Foreground = Brushes.White,
                        FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : null
            };
            row.Children.Add(checkBox);
            row.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            });

            var btn = new Button
            {
                Content = row,
                Style = (Style)Application.Current.FindResource(isChecked ? "ActivePopupOptionButtonStyle" : "PopupOptionButtonStyle"),
                Padding = new Thickness(10, 6, 12, 6),
                Margin = new Thickness(6, 1, 6, 1)
            };
            var captured = mode;
            btn.Click += (_, _) => onSelect(captured);
            stack.Children.Add(btn);
        }

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    public static Border BuildFormatBackgroundPopup(
        PaperBackground currentBg,
        double currentSpacing,
        uint currentLineColorArgb,
        Action<PaperBackground, double> onSelectPattern,
        Action<uint> onSelectLineColor,
        Action onRequestEyedropper,
        Action onRequestCustomRgba,
        uint currentPaperColorArgb = 0xFFFFFFFFu,
        Action<uint>? onSelectPaperColor = null,
        Action? onRequestPaperCustomColor = null,
        PageLayoutMode currentLayout = PageLayoutMode.Infinite,
        Action<PageLayoutMode>? onSelectLayout = null)
    {
        var root = CreatePopupChrome(width: 318);
        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
        root.Child = stack;

        // Section 0: Page Size / Layout (Infinite, A4 Portrait, A4 Landscape)
        if (onSelectLayout != null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Page Layout",
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                Margin = new Thickness(12, 4, 12, 6)
            });

            var layoutGrid = new System.Windows.Controls.Primitives.UniformGrid
            {
                Columns = 3,
                Margin = new Thickness(12, 0, 12, 8)
            };

            PageLayoutMode activeLayout = currentLayout;
            var layoutButtons = new List<(Button Btn, PageLayoutMode Mode)>();

            void RefreshLayoutButtons()
            {
                var activeStyle = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle");
                var normalStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
                foreach (var (b, m) in layoutButtons)
                {
                    b.Style = m == activeLayout ? activeStyle : normalStyle;
                }
            }

            foreach (var (mode, label) in new (PageLayoutMode, string)[]
            {
                (PageLayoutMode.Infinite, "Infinite"),
                (PageLayoutMode.A4Portrait, "A4 Portrait"),
                (PageLayoutMode.A4Landscape, "A4 Landscape")
            })
            {
                var capturedMode = mode;
                var btn = new Button
                {
                    Content = label,
                    Padding = new Thickness(6, 6, 6, 6),
                    Margin = new Thickness(0, 0, 4, 0),
                    FontSize = 11.5,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                btn.Click += (_, _) =>
                {
                    activeLayout = capturedMode;
                    RefreshLayoutButtons();
                    onSelectLayout(capturedMode);
                };
                layoutButtons.Add((btn, mode));
                layoutGrid.Children.Add(btn);
            }
            RefreshLayoutButtons();
            stack.Children.Add(layoutGrid);
            stack.Children.Add(CreateDivider());
        }

        PaperBackground activeBg = currentBg;
        double activeSpacing = currentSpacing <= 0 ? 28.0 : currentSpacing;
        uint activeColorArgb = currentLineColorArgb == 0 ? 0xFF93C5FDu : currentLineColorArgb;

        // Track tile borders and their dynamic preview containers so line color changes update all thumbnails live
        var tileEntries = new List<(Border Outer, PaperBackground Bg, double Spacing, Border Inner)>();

        // Section 1: Rule Lines header
        var ruleHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 4, 12, 8), VerticalAlignment = VerticalAlignment.Center };
        ruleHeader.Children.Add(new Border { Margin = new Thickness(0, 0, 8, 0), Child = CreateFormatBackgroundIcon(18) });
        ruleHeader.Children.Add(new TextBlock
        {
            Text = "Rule Lines",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(ruleHeader);

        // Rule Lines row: None + 4 ruled spacing sizes
        var ruleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 8) };

        void RefreshTileVisuals()
        {
            var col = Color.FromArgb(
                (byte)((activeColorArgb >> 24) & 0xFF),
                (byte)((activeColorArgb >> 16) & 0xFF),
                (byte)((activeColorArgb >> 8) & 0xFF),
                (byte)(activeColorArgb & 0xFF));
            var lineBrush = new SolidColorBrush(col);

            foreach (var (outer, bg, spacing, inner) in tileEntries)
            {
                bool isSelected = bg == activeBg && (bg == PaperBackground.Blank || Math.Abs(spacing - activeSpacing) < 2.5);
                outer.BorderBrush = isSelected
                    ? new SolidColorBrush(Color.FromRgb(229, 231, 235))
                    : Brushes.Transparent;
                outer.Background = isSelected
                    ? new SolidColorBrush(Color.FromRgb(48, 48, 54))
                    : Brushes.Transparent;

                inner.Child = bg switch
                {
                    PaperBackground.Blank => new TextBlock
                    {
                        Text = "None",
                        Foreground = Brushes.White,
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    PaperBackground.Ruled => BuildRuledPreview(spacing, lineBrush),
                    PaperBackground.Grid => BuildGridPreview(spacing, lineBrush),
                    PaperBackground.Dots => BuildDotsPreview(spacing, lineBrush),
                    _ => null
                };
            }
        }

        Border CreatePatternTile(PaperBackground bg, double spacing, string tooltip, double tileHeight = 46)
        {
            var inner = new Border
            {
                Width = 48,
                Height = tileHeight,
                Background = new SolidColorBrush(Color.FromRgb(36, 36, 40)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(140, 140, 150)),
                BorderThickness = new Thickness(1),
                ClipToBounds = true
            };

            var outer = new Border
            {
                Padding = new Thickness(3),
                Margin = new Thickness(0, 0, 4, 0),
                BorderThickness = new Thickness(1.2),
                BorderBrush = Brushes.Transparent,
                CornerRadius = new CornerRadius(2),
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
                Child = inner
            };

            outer.MouseLeftButtonUp += (_, _) =>
            {
                activeBg = bg;
                if (spacing > 0) activeSpacing = spacing;
                RefreshTileVisuals();
                onSelectPattern(activeBg, activeSpacing);
            };

            tileEntries.Add((outer, bg, spacing, inner));
            return outer;
        }

        ruleRow.Children.Add(CreatePatternTile(PaperBackground.Blank, 0, "None (Blank page)"));
        string[] ruleNames = ["Narrow Rule Lines", "College Rule Lines", "Standard Rule Lines", "Wide Rule Lines"];
        for (int i = 0; i < RuledSpacings.Length; i++)
        {
            ruleRow.Children.Add(CreatePatternTile(PaperBackground.Ruled, RuledSpacings[i], ruleNames[i]));
        }
        stack.Children.Add(ruleRow);

        stack.Children.Add(CreateDivider());

        // Section 2: Grid Lines
        stack.Children.Add(new TextBlock
        {
            Text = "Grid Lines",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Margin = new Thickness(12, 6, 12, 8)
        });

        var gridRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 8) };
        string[] gridNames = ["Small Grid", "Medium Grid", "Large Grid", "Extra Large Grid"];
        for (int i = 0; i < GridSpacings.Length; i++)
        {
            gridRow.Children.Add(CreatePatternTile(PaperBackground.Grid, GridSpacings[i], gridNames[i]));
        }
        stack.Children.Add(gridRow);

        stack.Children.Add(CreateDivider());

        // Section 3: Dot Grid
        stack.Children.Add(new TextBlock
        {
            Text = "Dot Grid",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Margin = new Thickness(12, 6, 12, 8)
        });

        var dotRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 8) };
        string[] dotNames = ["Small Dots", "Medium Dots", "Large Dots", "Extra Large Dots"];
        for (int i = 0; i < GridSpacings.Length; i++)
        {
            dotRow.Children.Add(CreatePatternTile(PaperBackground.Dots, GridSpacings[i], dotNames[i], tileHeight: 40));
        }
        stack.Children.Add(dotRow);

        stack.Children.Add(CreateDivider());

        // Section 4: Expandable Rule Line Colour row (matching OneNote screenshot)
        var colorPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(10, 4, 10, 4) };
        var colorDotPreview = new Ellipse
        {
            Width = 14,
            Height = 14,
            Stroke = Brushes.White,
            StrokeThickness = 1,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var chevronTxt = new TextBlock
        {
            Text = "›",
            Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        };

        void SyncColorDot()
        {
            colorDotPreview.Fill = new SolidColorBrush(Color.FromArgb(
                (byte)((activeColorArgb >> 24) & 0xFF),
                (byte)((activeColorArgb >> 16) & 0xFF),
                (byte)((activeColorArgb >> 8) & 0xFF),
                (byte)(activeColorArgb & 0xFF)));
        }

        var colorHeaderDock = new DockPanel();
        var rightCluster = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightCluster.Children.Add(colorDotPreview);
        rightCluster.Children.Add(chevronTxt);
        DockPanel.SetDock(rightCluster, Dock.Right);
        colorHeaderDock.Children.Add(rightCluster);
        colorHeaderDock.Children.Add(new TextBlock
        {
            Text = "Rule Line Colour",
            Foreground = Brushes.White,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });

        var btnToggleColor = new Button
        {
            Content = colorHeaderDock,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(4, 2, 4, 2)
        };
        btnToggleColor.Click += (_, _) =>
        {
            bool open = colorPanel.Visibility != Visibility.Visible;
            colorPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            chevronTxt.Text = open ? "⌄" : "›";
        };
        stack.Children.Add(btnToggleColor);

        // Swatches inside Rule Line Colour drawer
        var swatches = new System.Windows.Controls.Primitives.UniformGrid { Columns = 8, Margin = new Thickness(0, 2, 0, 6) };
        foreach (uint presetArgb in RuleLineColorPresets)
        {
            byte r = (byte)((presetArgb >> 16) & 0xFF);
            byte g = (byte)((presetArgb >> 8) & 0xFF);
            byte b = (byte)(presetArgb & 0xFF);
            var sw = new Border
            {
                Height = 24,
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
                BorderBrush = presetArgb == activeColorArgb ? Brushes.White : new SolidColorBrush(Color.FromRgb(82, 82, 90)),
                BorderThickness = new Thickness(presetArgb == activeColorArgb ? 2 : 1),
                Cursor = Cursors.Hand,
                ToolTip = $"#{r:X2}{g:X2}{b:X2}"
            };
            uint captured = presetArgb;
            sw.MouseLeftButtonUp += (_, _) =>
            {
                activeColorArgb = captured;
                SyncColorDot();
                RefreshTileVisuals();
                onSelectLineColor(captured);
            };
            swatches.Children.Add(sw);
        }
        colorPanel.Children.Add(swatches);

        colorPanel.Children.Add(CreateIconMenuOptionButton(
            CreateEyedropperIcon(),
            "Colour Picker",
            "Pick any colour from screen or PDF for this page's lines",
            onRequestEyedropper));

        colorPanel.Children.Add(CreateIconMenuOptionButton(
            CreatePaletteWheelIcon(),
            "Custom Colour...",
            "Choose a custom colour for this page's lines",
            onRequestCustomRgba));

        stack.Children.Add(colorPanel);

        // Section 5: Expandable Page Paper Colour drawer
        if (onSelectPaperColor != null)
        {
            stack.Children.Add(CreateDivider());

            uint activePaperArgb = currentPaperColorArgb == 0 ? 0xFFFFFFFFu : currentPaperColorArgb;
            var paperPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(10, 4, 10, 4) };
            var paperDot = new Ellipse
            {
                Width = 14,
                Height = 14,
                Stroke = Brushes.White,
                StrokeThickness = 1,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var paperChevron = new TextBlock
            {
                Text = "›",
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                FontSize = 16,
                VerticalAlignment = VerticalAlignment.Center
            };

            void SyncPaperDot()
            {
                paperDot.Fill = new SolidColorBrush(Color.FromArgb(
                    (byte)((activePaperArgb >> 24) & 0xFF),
                    (byte)((activePaperArgb >> 16) & 0xFF),
                    (byte)((activePaperArgb >> 8) & 0xFF),
                    (byte)(activePaperArgb & 0xFF)));
            }

            var paperHeaderDock = new DockPanel();
            var paperRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            paperRight.Children.Add(paperDot);
            paperRight.Children.Add(paperChevron);
            DockPanel.SetDock(paperRight, Dock.Right);
            paperHeaderDock.Children.Add(paperRight);
            paperHeaderDock.Children.Add(new TextBlock
            {
                Text = "Paper Colour",
                Foreground = Brushes.White,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            });

            var btnTogglePaper = new Button
            {
                Content = paperHeaderDock,
                Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(4, 2, 4, 2)
            };
            btnTogglePaper.Click += (_, _) =>
            {
                bool open = paperPanel.Visibility != Visibility.Visible;
                paperPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                paperChevron.Text = open ? "⌄" : "›";
            };
            stack.Children.Add(btnTogglePaper);

            (string Name, uint Argb)[] paperPresets =
            [
                ("Pure White", 0xFFFFFFFFu),
                ("Warm Ivory", 0xFFFFFDF5u),
                ("Soft Cream", 0xFFFAF5E8u),
                ("Cool Mist", 0xFFF4F7FBu),
                ("Soft Sage", 0xFFF3F7F4u),
                ("Light Gray", 0xFFF1F5F9u),
                ("Charcoal", 0xFF1E1E24u),
                ("Midnight", 0xFF161B26u)
            ];

            var paperGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 8, Margin = new Thickness(0, 2, 0, 6) };
            var paperSwatches = new List<(Border Bd, uint Argb)>();
            foreach (var (name, pArgb) in paperPresets)
            {
                var sw = new Border
                {
                    Height = 24,
                    Margin = new Thickness(2),
                    CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(Color.FromRgb((byte)((pArgb >> 16) & 0xFF), (byte)((pArgb >> 8) & 0xFF), (byte)(pArgb & 0xFF))),
                    BorderBrush = pArgb == activePaperArgb ? Brushes.White : new SolidColorBrush(Color.FromRgb(90, 90, 98)),
                    BorderThickness = new Thickness(pArgb == activePaperArgb ? 2 : 1),
                    Cursor = Cursors.Hand,
                    ToolTip = name
                };
                uint cap = pArgb;
                sw.MouseLeftButtonUp += (_, _) =>
                {
                    activePaperArgb = cap;
                    SyncPaperDot();
                    foreach (var item in paperSwatches)
                    {
                        item.Bd.BorderBrush = item.Argb == activePaperArgb ? Brushes.White : new SolidColorBrush(Color.FromRgb(90, 90, 98));
                        item.Bd.BorderThickness = new Thickness(item.Argb == activePaperArgb ? 2 : 1);
                    }
                    onSelectPaperColor(cap);
                };
                paperSwatches.Add((sw, pArgb));
                paperGrid.Children.Add(sw);
            }
            paperPanel.Children.Add(paperGrid);

            if (onRequestPaperCustomColor != null)
            {
                paperPanel.Children.Add(CreateIconMenuOptionButton(
                    CreatePaletteWheelIcon(),
                    "Custom Paper Colour...",
                    "Choose a custom page background colour",
                    onRequestPaperCustomColor));
            }

            SyncPaperDot();
            stack.Children.Add(paperPanel);
        }

        SyncColorDot();
        RefreshTileVisuals();
        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    public static Border BuildLaserPointerPopup(
        uint currentColorArgb,
        bool holdAfterLift,
        Action<uint> onColorSelected,
        Action onRequestCustomColor,
        Action<bool> onHoldModeChanged)
    {
        var root = CreatePopupChrome(width: 242);
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = "Laser Pointer",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Margin = new Thickness(12, 6, 12, 8)
        });

        uint[] laserColors =
        [
            0xFFEF4444u, // Red
            0xFF06B6D4u, // Cyan
            0xFF22C55Eu, // Green
            0xFFF97316u, // Orange
            0xFFA855F7u, // Purple
            0xFFFACC15u  // Yellow
        ];

        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 6, Margin = new Thickness(10, 0, 10, 8) };
        var borders = new List<(Border Bd, uint Argb)>();
        uint activeColor = currentColorArgb == 0 ? 0xFFEF4444u : currentColorArgb;

        foreach (uint cArgb in laserColors)
        {
            var col = Color.FromRgb((byte)((cArgb >> 16) & 0xFF), (byte)((cArgb >> 8) & 0xFF), (byte)(cArgb & 0xFF));
            var bd = new Border
            {
                Height = 26,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(col),
                BorderBrush = cArgb == activeColor ? Brushes.White : new SolidColorBrush(Color.FromRgb(82, 82, 92)),
                BorderThickness = new Thickness(cArgb == activeColor ? 2 : 1),
                Cursor = Cursors.Hand
            };
            uint cap = cArgb;
            bd.MouseLeftButtonUp += (_, _) =>
            {
                activeColor = cap;
                foreach (var pair in borders)
                {
                    pair.Bd.BorderBrush = pair.Argb == activeColor ? Brushes.White : new SolidColorBrush(Color.FromRgb(82, 82, 92));
                    pair.Bd.BorderThickness = new Thickness(pair.Argb == activeColor ? 2 : 1);
                }
                onColorSelected(cap);
            };
            borders.Add((bd, cArgb));
            grid.Children.Add(bd);
        }
        stack.Children.Add(grid);

        stack.Children.Add(CreateIconMenuOptionButton(
            CreatePaletteWheelIcon(),
            "Custom Colour...",
            "Choose a custom laser colour",
            onRequestCustomColor));

        stack.Children.Add(CreateDivider());

        var holdRow = new DockPanel { Margin = new Thickness(12, 8, 12, 6) };
        var chkHold = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = holdAfterLift,
            VerticalAlignment = VerticalAlignment.Center
        };
        chkHold.Checked += (_, _) => onHoldModeChanged(true);
        chkHold.Unchecked += (_, _) => onHoldModeChanged(false);
        DockPanel.SetDock(chkHold, Dock.Right);
        holdRow.Children.Add(chkHold);

        var lblStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lblStack.Children.Add(new TextBlock
        {
            Text = "Hold trail",
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        });
        holdRow.Children.Add(lblStack);
        stack.Children.Add(holdRow);

        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    private static Canvas BuildRuledPreview(double spacing, Brush lineBrush)
    {
        var c = new Canvas { Width = 48, Height = 46 };
        double step = spacing switch { <= 22 => 4.2, <= 30 => 6.0, <= 42 => 8.2, _ => 11.0 };
        for (double y = step; y < 45; y += step)
        {
            c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 48, Y2 = y, Stroke = lineBrush, StrokeThickness = 1.0 });
        }
        c.Children.Add(new Line
        {
            X1 = 8, Y1 = 0, X2 = 8, Y2 = 46,
            Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            StrokeThickness = 1.1
        });
        return c;
    }

    private static Canvas BuildGridPreview(double spacing, Brush lineBrush)
    {
        var c = new Canvas { Width = 48, Height = 46 };
        double step = spacing switch { <= 20 => 5.5, <= 28 => 7.5, <= 42 => 10.5, _ => 14.5 };
        for (double x = step; x < 47; x += step)
        {
            c.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = 46, Stroke = lineBrush, StrokeThickness = 1.0 });
        }
        for (double y = step; y < 45; y += step)
        {
            c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 48, Y2 = y, Stroke = lineBrush, StrokeThickness = 1.0 });
        }
        return c;
    }

    private static Canvas BuildDotsPreview(double spacing, Brush lineBrush)
    {
        var c = new Canvas { Width = 48, Height = 40 };
        double step = spacing switch { <= 20 => 6.0, <= 28 => 8.0, <= 42 => 11.0, _ => 15.0 };
        for (double y = step; y < 39; y += step)
        {
            for (double x = step; x < 47; x += step)
            {
                var dot = new Ellipse { Width = 2.0, Height = 2.0, Fill = lineBrush };
                Canvas.SetLeft(dot, x - 1.0);
                Canvas.SetTop(dot, y - 1.0);
                c.Children.Add(dot);
            }
        }
        return c;
    }

    public static UIElement CreateRectSelectIcon(double size = 18)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var r = new Rectangle
        {
            Width = 18,
            Height = 14,
            StrokeThickness = 1.8,
            StrokeDashArray = [2.6, 1.8],
            Fill = Brushes.Transparent
        };
        r.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        Canvas.SetLeft(r, 3);
        Canvas.SetTop(r, 5);
        c.Children.Add(r);

        foreach (var (x, y) in new (double, double)[] { (1.5, 3.5), (19.5, 3.5), (1.5, 17.5), (19.5, 17.5) })
        {
            var sq = new Rectangle { Width = 3, Height = 3 };
            sq.SetResourceReference(Shape.FillProperty, "OneNotePurple");
            Canvas.SetLeft(sq, x);
            Canvas.SetTop(sq, y);
            c.Children.Add(sq);
        }

        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateLassoSelectIcon(double size = 18)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var loop = new Path
        {
            Data = Geometry.Parse("M 12,3 C 18,3 21,7 20,12 C 19,17 14,19 10,18 C 5,17 3,13 4,8 C 5,4 8,3 12,3 Z"),
            StrokeThickness = 1.8,
            StrokeDashArray = [2.6, 1.8],
            Fill = Brushes.Transparent
        };
        loop.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(loop);

        var tail = new Path
        {
            Data = Geometry.Parse("M 10,18 C 10,20.5 13.5,22 17,21"),
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        tail.SetResourceReference(Shape.StrokeProperty, "OneNotePurple");
        c.Children.Add(tail);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement BuildSelectionToolButtonContent(CanvasSelectionMode mode)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = mode == CanvasSelectionMode.Lasso ? CreateLassoSelectIcon(17) : CreateRectSelectIcon(17);
        var iconHost = new Border { Margin = new Thickness(0, 0, 6, 0), Child = icon };
        panel.Children.Add(iconHost);
        panel.Children.Add(new TextBlock
        {
            Text = AppLocalization.L(mode == CanvasSelectionMode.Lasso ? "Lasso" : "Select"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return panel;
    }

    private static UIElement CreateEyedropperIcon()
    {
        var c = new Canvas { Width = 24, Height = 24 };
        c.Children.Add(new Path
        {
            Data = Geometry.Parse("M 17,3 L 21,7 L 18,10 L 14,6 Z M 13,7 L 17,11 L 9,19 L 4,20 L 5,15 Z"),
            Fill = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
            Stroke = Brushes.White,
            StrokeThickness = 1.2,
            StrokeLineJoin = PenLineJoin.Round
        });
        return new Viewbox { Width = 16, Height = 16, Child = c };
    }

    private static UIElement CreatePaletteWheelIcon()
    {
        var grid = new Grid { Width = 16, Height = 16 };
        grid.Children.Add(new Ellipse
        {
            Width = 15,
            Height = 15,
            Stroke = new SolidColorBrush(Color.FromRgb(229, 231, 235)),
            StrokeThickness = 1,
            Fill = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromRgb(244, 63, 94), 0.0),
                    new(Color.FromRgb(250, 204, 21), 0.35),
                    new(Color.FromRgb(34, 197, 94), 0.65),
                    new(Color.FromRgb(59, 130, 246), 1.0)
                },
                new Point(0, 0),
                new Point(1, 1))
        });
        grid.Children.Add(new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = new SolidColorBrush(Color.FromRgb(34, 34, 38))
        });
        return grid;
    }

    private static UIElement CreateEditPencilIcon()
    {
        var c = new Canvas { Width = 18, Height = 18 };
        c.Children.Add(new Path
        {
            Data = Geometry.Parse("M 3,15 L 4.5,10.5 L 12.5,2.5 L 15.5,5.5 L 7.5,13.5 Z M 10.5,4.5 L 13.5,7.5"),
            Stroke = new SolidColorBrush(Color.FromRgb(229, 231, 235)),
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent
        });
        return c;
    }

    private static void AttachCustomSwatchContextMenu(
        Border swatch,
        uint argb,
        Action<uint>? onEditCustomColor,
        Action<uint>? onDeleteCustomColor)
    {
        var menu = new ContextMenu();
        if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style menuStyle)
        {
            menu.Style = menuStyle;
        }
        var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;

        if (onEditCustomColor != null)
        {
            var editItem = new MenuItem { Header = "Edit Colour..." };
            if (itemStyle != null) editItem.Style = itemStyle;
            editItem.Click += (_, _) => onEditCustomColor(argb);
            menu.Items.Add(editItem);
        }

        if (onDeleteCustomColor != null)
        {
            var deleteItem = new MenuItem { Header = "Remove from Palette" };
            if (itemStyle != null) deleteItem.Style = itemStyle;
            deleteItem.Click += (_, _) => onDeleteCustomColor(argb);
            menu.Items.Add(deleteItem);
        }

        AppLocalization.TranslateVisualTree(menu);
        swatch.ContextMenu = menu;
    }

    private static Grid BuildThicknessDotsRow(
        DrawingToolPreset preset,
        double[] stops,
        double minVal,
        double maxVal,
        double stepDelta,
        Action onUpdated)
        => BuildThicknessDotsRow(
            getValue: () => preset.Thickness,
            setValue: v =>
            {
                preset.Thickness = v;
                onUpdated();
            },
            stops: stops,
            minVal: minVal,
            maxVal: maxVal,
            stepDelta: stepDelta);

    private static Grid BuildThicknessDotsRow(
        Func<double> getValue,
        Action<double> setValue,
        double[] stops,
        double minVal,
        double maxVal,
        double stepDelta)
    {
        var row = new Grid { Margin = new Thickness(8, 2, 8, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dotButtons = new List<(Border Ring, double Value)>();

        void RefreshDots()
        {
            double cur = getValue();
            int closestIdx = 0;
            double closestDiff = double.MaxValue;
            for (int i = 0; i < stops.Length; i++)
            {
                double diff = Math.Abs(stops[i] - cur);
                if (diff < closestDiff)
                {
                    closestDiff = diff;
                    closestIdx = i;
                }
            }

            for (int i = 0; i < dotButtons.Count; i++)
            {
                dotButtons[i].Ring.BorderBrush = i == closestIdx ? Brushes.White : Brushes.Transparent;
            }
        }

        var btnMinus = CreateSmallStepButton("−", () =>
        {
            double next = Math.Round(Math.Clamp(getValue() - stepDelta, minVal, maxVal), 1);
            setValue(next);
            RefreshDots();
        });
        Grid.SetColumn(btnMinus, 0);
        row.Children.Add(btnMinus);

        var dotsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(dotsPanel, 1);

        for (int i = 0; i < stops.Length; i++)
        {
            double val = stops[i];
            double visualDiam = 5.0 + (i * (11.0 / Math.Max(1, stops.Length - 1)));
            var ring = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1.5),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Margin = new Thickness(1, 0, 1, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"{val:0.#} px"
            };
            ring.Child = new Ellipse
            {
                Width = visualDiam,
                Height = visualDiam,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ring.MouseLeftButtonUp += (_, _) =>
            {
                setValue(val);
                RefreshDots();
            };
            dotButtons.Add((ring, val));
            dotsPanel.Children.Add(ring);
        }
        row.Children.Add(dotsPanel);

        var btnPlus = CreateSmallStepButton("+", () =>
        {
            double next = Math.Round(Math.Clamp(getValue() + stepDelta, minVal, maxVal), 1);
            setValue(next);
            RefreshDots();
        });
        Grid.SetColumn(btnPlus, 2);
        row.Children.Add(btnPlus);

        RefreshDots();
        return row;
    }

    private static Button CreateSmallStepButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            FontSize = 16
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateIconMenuOptionButton(UIElement icon, string title, string tooltip, Action onClick)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var iconHolder = new Border
        {
            Width = 22,
            Height = 22,
            Margin = new Thickness(0, 0, 10, 0),
            Child = icon
        };
        content.Children.Add(iconHolder);
        content.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        });

        var btn = new Button
        {
            Content = content,
            ToolTip = tooltip,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(6, 2, 6, 2)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateDeleteButton(bool canDelete, Action onDelete)
    {
        var btn = new Button
        {
            Content = "🗑  Delete Tool",
            IsEnabled = canDelete,
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            Foreground = new SolidColorBrush(canDelete ? Color.FromRgb(248, 113, 113) : Color.FromRgb(107, 114, 128)),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(6, 2, 6, 4),
            FontSize = 12.5
        };
        btn.Click += (_, _) => onDelete();
        return btn;
    }

    private static Border CreatePopupChrome(double width)
    {
        return new Border
        {
            Width = width,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
    }

    private static Border CreateDivider()
    {
        return new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromRgb(54, 54, 60)),
            Margin = new Thickness(0, 4, 0, 2)
        };
    }

    public static DrawingBrush CreateLightCheckerboardBrush()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 12, 12))));
        var lightGray = new SolidColorBrush(Color.FromRgb(229, 231, 235));
        group.Children.Add(new GeometryDrawing(lightGray, null, new RectangleGeometry(new Rect(0, 0, 6, 6))));
        group.Children.Add(new GeometryDrawing(lightGray, null, new RectangleGeometry(new Rect(6, 6, 6, 6))));

        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 12, 12),
            ViewportUnits = BrushMappingMode.Absolute
        };
    }

    public static UIElement CreatePasteIcon(double size = 18)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        // Golden clipboard backing (matching screenshot #1)
        var board = new Rectangle
        {
            Width = 12,
            Height = 15,
            RadiusX = 2,
            RadiusY = 2,
            Stroke = new SolidColorBrush(Color.FromRgb(245, 179, 58)),
            StrokeThickness = 1.7,
            Fill = Brushes.Transparent
        };
        Canvas.SetLeft(board, 3);
        Canvas.SetTop(board, 5);
        c.Children.Add(board);

        var clip = new Rectangle
        {
            Width = 6,
            Height = 3.5,
            RadiusX = 1.2,
            RadiusY = 1.2,
            Fill = new SolidColorBrush(Color.FromRgb(180, 184, 194))
        };
        Canvas.SetLeft(clip, 6);
        Canvas.SetTop(clip, 3);
        c.Children.Add(clip);

        // Foreground document sheet
        var sheet = new Rectangle
        {
            Width = 9.5,
            Height = 12,
            RadiusX = 1.2,
            RadiusY = 1.2,
            StrokeThickness = 1.5
        };
        sheet.SetResourceReference(Shape.FillProperty, "BgRibbon");
        sheet.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        Canvas.SetLeft(sheet, 11);
        Canvas.SetTop(sheet, 9);
        c.Children.Add(sheet);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateCutIcon(double size = 17)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var blades = new Path
        {
            Data = Geometry.Parse("M 8.5,16.5 L 17.5,4 M 15.5,16.5 L 6.5,4"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        blades.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(blades);

        foreach (double cx in new[] { 6.5, 17.5 })
        {
            var ring = new Ellipse { Width = 5.4, Height = 5.4, StrokeThickness = 1.5, Fill = Brushes.Transparent };
            ring.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
            Canvas.SetLeft(ring, cx - 2.7);
            Canvas.SetTop(ring, 15.5);
            c.Children.Add(ring);
        }
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateCopyIcon(double size = 17)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var back = new Path
        {
            Data = Geometry.Parse("M 15,6 V 4 H 5 V 17 H 8"),
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        back.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(back);

        var front = new Rectangle { Width = 11, Height = 13.5, RadiusX = 1.2, RadiusY = 1.2, StrokeThickness = 1.5, Fill = Brushes.Transparent };
        front.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        Canvas.SetLeft(front, 9);
        Canvas.SetTop(front, 7);
        c.Children.Add(front);

        var lines = new Path
        {
            Data = Geometry.Parse("M 11.5,11 H 17.5 M 11.5,14 H 17.5 M 11.5,17 H 15.5"),
            StrokeThickness = 1.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        lines.SetResourceReference(Shape.StrokeProperty, "TextMutedDark");
        c.Children.Add(lines);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateFormatPainterIcon(double size = 18)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        // Golden bristles tip (matching screenshot #1)
        var bristles = new Path
        {
            Data = Geometry.Parse("M 4,14 C 7,14 9,12 10.5,10.5 L 15,15 C 12.5,18 9,20 5,19 Z"),
            Fill = new SolidColorBrush(Color.FromRgb(245, 179, 58)),
            StrokeThickness = 1.3,
            StrokeLineJoin = PenLineJoin.Round
        };
        bristles.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(bristles);

        var handle = new Path
        {
            Data = Geometry.Parse("M 11,10 L 17.5,3.5 C 18.5,2.5 20.5,4.5 19.5,5.5 L 14,12.5 Z"),
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        handle.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(handle);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateLaserPointerIcon(double size = 18)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var body = new Path
        {
            Data = Geometry.Parse("M 9,3 H 15 V 15 L 12,18 L 9,15 Z"),
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = new SolidColorBrush(Color.FromArgb(40, 239, 68, 68))
        };
        body.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(body);

        var btnDot = new Ellipse { Width = 4.2, Height = 4.2, Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68)) };
        Canvas.SetLeft(btnDot, 9.9);
        Canvas.SetTop(btnDot, 8.2);
        c.Children.Add(btnDot);

        var glow = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(Color.FromArgb(140, 239, 68, 68)) };
        Canvas.SetLeft(glow, 9);
        Canvas.SetTop(glow, 17.5);
        c.Children.Add(glow);

        var tip = new Ellipse { Width = 3, Height = 3, Fill = new SolidColorBrush(Color.FromRgb(254, 202, 202)) };
        Canvas.SetLeft(tip, 10.5);
        Canvas.SetTop(tip, 19);
        c.Children.Add(tip);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateRulerIcon(double size = 17)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var rect = new Path
        {
            Data = Geometry.Parse("M 3,15 L 15,3 L 21,9 L 9,21 Z M 7.5,10.5 L 10,13 M 10.5,7.5 L 12.2,9.2 M 13.5,4.5 L 16,7"),
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent
        };
        rect.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(rect);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static UIElement CreateSnapshotIcon(double size = 17)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var frame = new Path
        {
            Data = Geometry.Parse("M 4,8 V 4 H 8 M 16,4 H 20 V 8 M 20,16 V 20 H 16 M 8,20 H 4 V 16"),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        frame.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(frame);

        var lens = new Ellipse { Width = 6, Height = 6, StrokeThickness = 1.5, Fill = Brushes.Transparent };
        lens.SetResourceReference(Shape.StrokeProperty, "OneNotePurple");
        Canvas.SetLeft(lens, 9);
        Canvas.SetTop(lens, 9);
        c.Children.Add(lens);
        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public static Border BuildStampsPopup(
        IReadOnlyList<SavedStamp> stamps,
        Action<SavedStamp> onInsertStamp,
        Action<SavedStamp> onDeleteStamp,
        bool canSaveSelection = false,
        Action? onSaveSelectionAsStamp = null,
        Action<SavedStamp>? onRenameStamp = null)
    {
        var root = CreatePopupChrome(width: 316);
        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 8) };
        root.Child = stack;

        stack.Children.Add(new TextBlock
        {
            Text = "Saved Stamps",
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Margin = new Thickness(12, 4, 12, 6)
        });

        if (onSaveSelectionAsStamp != null)
        {
            var btnSaveSel = new Button
            {
                Content = "+ Save Selection as Stamp...",
                Style = (Style)Application.Current.FindResource(canSaveSelection ? "OneNotePurpleOutlineButtonStyle" : "PopupOptionButtonStyle"),
                IsEnabled = canSaveSelection,
                Margin = new Thickness(12, 0, 12, 8),
                Padding = new Thickness(10, 6, 10, 6),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                ToolTip = canSaveSelection
                    ? "Save the currently selected strokes as a reusable stamp"
                    : "Select handwriting or shapes on the canvas first"
            };
            btnSaveSel.Click += (_, _) => onSaveSelectionAsStamp();
            stack.Children.Add(btnSaveSel);
        }

        if (stamps.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "No stamps saved yet. Select strokes on the canvas and click \"+ Save Selection as Stamp...\" or right-click them.",
                Foreground = new SolidColorBrush(Color.FromRgb(180, 184, 194)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 4, 12, 10)
            });
            AppLocalization.TranslateVisualTree(root);
            return root;
        }

        var scroll = new ScrollViewer
        {
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 2,
            Margin = new Thickness(10, 2, 10, 4)
        };

        foreach (var stamp in stamps)
        {
            var captured = stamp;
            var card = new Border
            {
                Margin = new Thickness(4),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromRgb(42, 42, 48)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(82, 82, 92)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };

            var cardGrid = new Grid();
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // White paper thumbnail showing vector strokes
            var thumbHost = new Border
            {
                Background = Brushes.White,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4),
                Child = BuildStampThumbnail(stamp)
            };
            Grid.SetRow(thumbHost, 0);
            cardGrid.Children.Add(thumbHost);

            // Delete X button in top-right corner
            var btnDel = new Button
            {
                Content = "✕",
                Width = 18,
                Height = 18,
                FontSize = 10,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0),
                Background = new SolidColorBrush(Color.FromArgb(190, 30, 30, 36)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = "Delete stamp"
            };
            btnDel.Click += (_, e) =>
            {
                e.Handled = true;
                onDeleteStamp(captured);
            };
            Grid.SetRow(btnDel, 0);
            cardGrid.Children.Add(btnDel);

            var nameLbl = new TextBlock
            {
                Text = stamp.Name,
                Foreground = Brushes.White,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 5, 0, 0)
            };
            Grid.SetRow(nameLbl, 1);
            cardGrid.Children.Add(nameLbl);

            card.Child = cardGrid;
            card.MouseLeftButtonUp += (_, _) => onInsertStamp(captured);

            var stampCtx = new ContextMenu();
            if (Application.Current.TryFindResource("DarkContextMenuStyle") is Style dmStyle) stampCtx.Style = dmStyle;
            var itemStyle = Application.Current.TryFindResource("DarkMenuItemStyle") as Style;
            if (onRenameStamp != null)
            {
                var miRename = new MenuItem { Header = "Rename Stamp...", Style = itemStyle };
                miRename.Click += (_, _) => onRenameStamp(captured);
                stampCtx.Items.Add(miRename);
            }
            var miDelete = new MenuItem { Header = "Delete Stamp", Style = itemStyle };
            miDelete.Click += (_, _) => onDeleteStamp(captured);
            stampCtx.Items.Add(miDelete);
            AppLocalization.TranslateVisualTree(stampCtx);
            card.ContextMenu = stampCtx;

            grid.Children.Add(card);
        }

        scroll.Content = grid;
        stack.Children.Add(scroll);
        AppLocalization.TranslateVisualTree(root);
        return root;
    }

    private static UIElement BuildStampThumbnail(SavedStamp stamp)
    {
        double w = Math.Max(10.0, stamp.Width);
        double h = Math.Max(10.0, stamp.Height);
        var canvas = new Canvas { Width = w, Height = h };

        foreach (var s in stamp.Strokes)
        {
            if (s.Points.Count < 2) continue;
            var poly = new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromArgb(
                    (byte)((s.ColorArgb >> 24) & 0xFF),
                    (byte)((s.ColorArgb >> 16) & 0xFF),
                    (byte)((s.ColorArgb >> 8) & 0xFF),
                    (byte)(s.ColorArgb & 0xFF))),
                StrokeThickness = Math.Max(1.2, s.BaseWidth),
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            foreach (var p in s.Points)
            {
                poly.Points.Add(new Point(p.X, p.Y));
            }
            canvas.Children.Add(poly);
        }

        return new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
    }

    private static Color BlendWithWhite(Color c, double amount)
    {
        byte r = (byte)Math.Clamp((int)Math.Round(c.R + ((255 - c.R) * amount)), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(c.G + ((255 - c.G) * amount)), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(c.B + ((255 - c.B) * amount)), 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static Color BlendWithBlack(Color c, double amount)
    {
        byte r = (byte)Math.Clamp((int)Math.Round(c.R * (1.0 - amount)), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(c.G * (1.0 - amount)), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(c.B * (1.0 - amount)), 0, 255);
        return Color.FromRgb(r, g, b);
    }
}
