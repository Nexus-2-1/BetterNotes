using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BetterNotes.App.Services;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Prompts the user right after drawing an XY (1-quadrant or 4-quadrant) or XYZ (3D) coordinate graph
/// to optionally add axis labels, units (e.g. "t [s]", "U [V]"), and numeric tick marks / indices.
/// </summary>
public sealed class GraphLabelsDialog : Window
{
    private readonly TextBox _txtXLabel;
    private readonly TextBox _txtXUnit;
    private readonly TextBox _txtYLabel;
    private readonly TextBox _txtYUnit;
    private readonly TextBox? _txtZLabel;
    private readonly TextBox? _txtZUnit;
    private readonly CheckBox _chkAddTicks;
    private readonly TextBox _txtTickCount;
    private readonly TextBox _txtTickStep;

    public bool Applied { get; private set; }
    public List<TextNote> GeneratedNotes { get; } = [];
    public List<InkStroke> GeneratedTicks { get; } = [];
    public string ConfigJson { get; private set; } = string.Empty;

    public sealed record GraphLabelConfig(
        string XLabel,
        string XUnit,
        string YLabel,
        string YUnit,
        string ZLabel,
        string ZUnit,
        bool AddTicks,
        int TickCount,
        double TickStep);

    private readonly CanvasShapeKind _kind;
    private readonly InkStroke _graphStroke;
    private readonly string _groupId;

    public GraphLabelsDialog(Window owner, CanvasShapeKind kind, InkStroke graphStroke)
    {
        Owner = owner;
        _kind = kind;
        _graphStroke = graphStroke;
        _groupId = string.IsNullOrWhiteSpace(graphStroke.GraphGroupId)
            ? Guid.NewGuid().ToString("N")
            : graphStroke.GraphGroupId;
        GraphLabelConfig? existing = null;
        if (!string.IsNullOrWhiteSpace(graphStroke.GraphLabelsJson))
        {
            try { existing = System.Text.Json.JsonSerializer.Deserialize<GraphLabelConfig>(graphStroke.GraphLabelsJson); } catch { }
        }

        Title = "Graph Axis Labels & Units";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "BgCardDark");
        SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var root = new StackPanel { Margin = new Thickness(20) };

        var titleTxt = new TextBlock
        {
            Text = kind == CanvasShapeKind.Graph3D
                ? "Add XYZ Coordinate Labels & Units"
                : "Add XY Coordinate Labels & Units",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        root.Children.Add(titleTxt);

        var subTxt = new TextBlock
        {
            Text = "Optional: label axes with units and add numbered tick marks.",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 14)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        root.Children.Add(subTxt);

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });

        // Header row
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddHeader(grid, 1, "Axis Label");
        AddHeader(grid, 3, "Unit (optional)");

        (_txtXLabel, _txtXUnit) = AddAxisRow(grid, "X-Axis:", existing?.XLabel ?? "x", existing?.XUnit ?? "");
        (_txtYLabel, _txtYUnit) = AddAxisRow(grid, "Y-Axis:", existing?.YLabel ?? "y", existing?.YUnit ?? "");
        if (kind == CanvasShapeKind.Graph3D)
        {
            (_txtZLabel, _txtZUnit) = AddAxisRow(grid, "Z-Axis:", existing?.ZLabel ?? "z", existing?.ZUnit ?? "");
        }
        root.Children.Add(grid);

        _chkAddTicks = new CheckBox
        {
            Content = "Add numbered tick marks (index)",
            IsChecked = existing?.AddTicks ?? true,
            FontSize = 12.5,
            Margin = new Thickness(0, 2, 0, 8)
        };
        _chkAddTicks.SetResourceReference(CheckBox.ForegroundProperty, "TextPrimaryDark");
        root.Children.Add(_chkAddTicks);

        var tickRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 0, 0, 16), IsEnabled = _chkAddTicks.IsChecked == true };
        tickRow.Children.Add(MakeMutedLabel("Ticks per axis:"));
        _txtTickCount = MakeInputBox((existing?.TickCount ?? 5).ToString(CultureInfo.InvariantCulture), 52);
        tickRow.Children.Add(_txtTickCount);
        tickRow.Children.Add(MakeMutedLabel("   Step:"));
        _txtTickStep = MakeInputBox((existing?.TickStep ?? 1.0).ToString("0.##", CultureInfo.InvariantCulture), 58);
        tickRow.Children.Add(_txtTickStep);
        root.Children.Add(tickRow);

        _chkAddTicks.Checked += (_, _) => tickRow.IsEnabled = true;
        _chkAddTicks.Unchecked += (_, _) => tickRow.IsEnabled = false;

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnSkip = new Button
        {
            Content = "Skip",
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnSkip.Click += (_, _) => { Applied = false; Close(); };

        var btnApply = new Button
        {
            Content = "Add Labels",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(18, 7, 18, 7),
            IsDefault = true
        };
        btnApply.Click += (_, _) =>
        {
            BuildLabelsAndTicks();
            Applied = true;
            Close();
        };

        btnRow.Children.Add(btnSkip);
        btnRow.Children.Add(btnApply);
        root.Children.Add(btnRow);

        Content = root;
        AppLocalization.TranslateVisualTree(this);
    }

    private static void AddHeader(Grid grid, int col, string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        Grid.SetRow(tb, 0);
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private static (TextBox LabelBox, TextBox UnitBox) AddAxisRow(Grid grid, string caption, string defaultLabel, string defaultUnit)
    {
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock { Text = caption, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        Grid.SetRow(lbl, row);
        Grid.SetColumn(lbl, 0);
        grid.Children.Add(lbl);

        var tbLabel = MakeInputBox(defaultLabel, double.NaN);
        tbLabel.Margin = new Thickness(0, 4, 0, 4);
        Grid.SetRow(tbLabel, row);
        Grid.SetColumn(tbLabel, 1);
        grid.Children.Add(tbLabel);

        var tbUnit = MakeInputBox(defaultUnit, double.NaN);
        tbUnit.Margin = new Thickness(0, 4, 0, 4);
        Grid.SetRow(tbUnit, row);
        Grid.SetColumn(tbUnit, 3);
        grid.Children.Add(tbUnit);

        return (tbLabel, tbUnit);
    }

    private static TextBlock MakeMutedLabel(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        return tb;
    }

    private static TextBox MakeInputBox(string text, double width)
    {
        var tb = new TextBox
        {
            Text = text,
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12.5,
            BorderThickness = new Thickness(1)
        };
        if (!double.IsNaN(width)) tb.Width = width;
        tb.SetResourceReference(Control.BackgroundProperty, "BgInputDark");
        tb.SetResourceReference(Control.ForegroundProperty, "TextPrimaryDark");
        tb.SetResourceReference(Control.BorderBrushProperty, "BorderDark");
        return tb;
    }

    private static string FormatAxisText(string label, string unit)
    {
        string l = label.Trim();
        string u = unit.Trim();
        if (string.IsNullOrEmpty(l) && string.IsNullOrEmpty(u)) return "";
        if (string.IsNullOrEmpty(u)) return l;
        if (string.IsNullOrEmpty(l)) return $"[{u}]";
        return $"{l} [{u}]";
    }

    private void BuildLabelsAndTicks()
    {
        var b = _graphStroke.Bounds;
        uint color = _graphStroke.ColorArgb == 0 ? 0xFF000000u : _graphStroke.ColorArgb;
        double strokeW = Math.Max(1.2, _graphStroke.BaseWidth * 0.75);

        string xText = FormatAxisText(_txtXLabel.Text, _txtXUnit.Text);
        string yText = FormatAxisText(_txtYLabel.Text, _txtYUnit.Text);
        string zText = _txtZLabel != null && _txtZUnit != null ? FormatAxisText(_txtZLabel.Text, _txtZUnit.Text) : "";

        bool addTicks = _chkAddTicks.IsChecked == true;
        int tickCount = int.TryParse(_txtTickCount.Text.Trim(), out int tc) ? Math.Clamp(tc, 1, 20) : 5;
        double tickStep = double.TryParse(_txtTickStep.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ts) && ts > 0 ? ts : 1.0;

        _graphStroke.GraphGroupId = _groupId;
        var cfg = new GraphLabelConfig(
            _txtXLabel.Text.Trim(),
            _txtXUnit.Text.Trim(),
            _txtYLabel.Text.Trim(),
            _txtYUnit.Text.Trim(),
            _txtZLabel?.Text.Trim() ?? "",
            _txtZUnit?.Text.Trim() ?? "",
            addTicks,
            tickCount,
            tickStep);
        ConfigJson = System.Text.Json.JsonSerializer.Serialize(cfg);
        _graphStroke.GraphLabelsJson = ConfigJson;

        TextNote MakeNote(double centerX, double topY, string text, double fontSize = 13.5, bool rightAlign = false, bool leftAlign = false)
        {
            double estW = Math.Max(18.0, text.Length * fontSize * 0.62 + 8.0);
            double estH = fontSize + 6.0;
            double nx = rightAlign ? centerX - estW : (leftAlign ? centerX : centerX - estW * 0.5);
            return new TextNote
            {
                X = Math.Max(0.0, nx),
                Y = Math.Max(0.0, topY),
                Width = estW,
                Height = estH,
                Text = text,
                FontSize = fontSize,
                ColorArgb = color,
                GraphGroupId = _groupId
            };
        }

        InkStroke MakeTick(double x1, double y1, double x2, double y2)
        {
            var s = new InkStroke
            {
                Tool = InkToolKind.Pen,
                ColorArgb = color,
                BaseWidth = strokeW,
                GraphGroupId = _groupId,
                Points = [new InkPoint(x1, y1, 0.5f), new InkPoint(x2, y2, 0.5f)]
            };
            s.RecalculateBounds();
            return s;
        }

        if (_kind == CanvasShapeKind.Graph1Quadrant)
        {
            // Exact vertices from ShapeGeometryBuilder.BuildGraph1Quadrant: [topOfY, origin, rightOfX]
            double ox = _graphStroke.Points.Count >= 3 ? _graphStroke.Points[1].X : b.Left;
            double oy = _graphStroke.Points.Count >= 3 ? _graphStroke.Points[1].Y : b.Bottom;
            double yTop = _graphStroke.Points.Count >= 3 ? _graphStroke.Points[0].Y : b.Top;
            double xRight = _graphStroke.Points.Count >= 3 ? _graphStroke.Points[2].X : b.Right;

            if (!string.IsNullOrEmpty(xText)) GeneratedNotes.Add(MakeNote(xRight + 8, oy - 10, xText, 13.5, leftAlign: true));
            if (!string.IsNullOrEmpty(yText)) GeneratedNotes.Add(MakeNote(ox, yTop - 26, yText, 13.5));

            if (addTicks)
            {
                double xSpan = Math.Max(16, (xRight - ox) * 0.84);
                double ySpan = Math.Max(16, (oy - yTop) * 0.84);
                for (int i = 1; i <= tickCount; i++)
                {
                    string val = (i * tickStep).ToString("0.##", CultureInfo.InvariantCulture);
                    double tx = ox + (xSpan * i / tickCount);
                    GeneratedTicks.Add(MakeTick(tx, oy - 4.5, tx, oy + 4.5));
                    GeneratedNotes.Add(MakeNote(tx, oy + 7, val, 10.5));

                    double ty = oy - (ySpan * i / tickCount);
                    GeneratedTicks.Add(MakeTick(ox - 4.5, ty, ox + 4.5, ty));
                    GeneratedNotes.Add(MakeNote(ox - 8, ty - 8, val, 10.5, rightAlign: true));
                }
            }
        }
        else if (_kind == CanvasShapeKind.Graph4Quadrant)
        {
            // Exact vertices from BuildGraph4Quadrant: main=[bottom, top], sub[0]=[left, right]
            double ox = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[0].X : (b.Left + b.Right) * 0.5;
            double yBottom = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[0].Y : b.Bottom;
            double yTop = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[1].Y : b.Top;
            double xLeft = _graphStroke.SubPaths is { Count: > 0 } && _graphStroke.SubPaths[0].Count >= 2 ? _graphStroke.SubPaths[0][0].X : b.Left;
            double xRight = _graphStroke.SubPaths is { Count: > 0 } && _graphStroke.SubPaths[0].Count >= 2 ? _graphStroke.SubPaths[0][1].X : b.Right;
            double oy = _graphStroke.SubPaths is { Count: > 0 } && _graphStroke.SubPaths[0].Count >= 2 ? _graphStroke.SubPaths[0][0].Y : (yTop + yBottom) * 0.5;

            if (!string.IsNullOrEmpty(xText)) GeneratedNotes.Add(MakeNote(xRight + 8, oy - 10, xText, 13.5, leftAlign: true));
            if (!string.IsNullOrEmpty(yText)) GeneratedNotes.Add(MakeNote(ox + 10, yTop - 16, yText, 13.5, leftAlign: true));

            if (addTicks)
            {
                double posX = Math.Max(14, (xRight - ox) * 0.82);
                double negX = Math.Max(14, (ox - xLeft) * 0.82);
                double posY = Math.Max(14, (oy - yTop) * 0.82);
                double negY = Math.Max(14, (yBottom - oy) * 0.82);

                for (int i = 1; i <= tickCount; i++)
                {
                    string posVal = (i * tickStep).ToString("0.##", CultureInfo.InvariantCulture);
                    string negVal = (-i * tickStep).ToString("0.##", CultureInfo.InvariantCulture);

                    double txPos = ox + (posX * i / tickCount);
                    double txNeg = ox - (negX * i / tickCount);
                    GeneratedTicks.Add(MakeTick(txPos, oy - 4.5, txPos, oy + 4.5));
                    GeneratedNotes.Add(MakeNote(txPos, oy + 7, posVal, 10.0));
                    GeneratedTicks.Add(MakeTick(txNeg, oy - 4.5, txNeg, oy + 4.5));
                    GeneratedNotes.Add(MakeNote(txNeg, oy + 7, negVal, 10.0));

                    double tyPos = oy - (posY * i / tickCount);
                    double tyNeg = oy + (negY * i / tickCount);
                    GeneratedTicks.Add(MakeTick(ox - 4.5, tyPos, ox + 4.5, tyPos));
                    GeneratedNotes.Add(MakeNote(ox + 8, tyPos - 8, posVal, 10.0, leftAlign: true));
                    GeneratedTicks.Add(MakeTick(ox - 4.5, tyNeg, ox + 4.5, tyNeg));
                    GeneratedNotes.Add(MakeNote(ox + 8, tyNeg - 8, negVal, 10.0, leftAlign: true));
                }
            }
        }
        else if (_kind == CanvasShapeKind.Graph3D)
        {
            // Exact vertices from BuildGraph3D: main=[origin, topOfY], sub[0]=[origin, rightOfX], sub[1]=[origin, endOfZ]
            double ox = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[0].X : b.Left + b.Width * 0.34;
            double oy = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[0].Y : b.Top + b.Height * 0.66;
            double yTop = _graphStroke.Points.Count >= 2 ? _graphStroke.Points[1].Y : b.Top;
            double xRight = _graphStroke.SubPaths is { Count: > 0 } && _graphStroke.SubPaths[0].Count >= 2 ? _graphStroke.SubPaths[0][1].X : b.Right;
            double zEndX = _graphStroke.SubPaths is { Count: > 1 } && _graphStroke.SubPaths[1].Count >= 2 ? _graphStroke.SubPaths[1][1].X : b.Left;
            double zEndY = _graphStroke.SubPaths is { Count: > 1 } && _graphStroke.SubPaths[1].Count >= 2 ? _graphStroke.SubPaths[1][1].Y : b.Bottom;

            if (!string.IsNullOrEmpty(xText)) GeneratedNotes.Add(MakeNote(xRight + 8, oy - 10, xText, 13.5, leftAlign: true));
            if (!string.IsNullOrEmpty(yText)) GeneratedNotes.Add(MakeNote(ox + 10, yTop - 16, yText, 13.5, leftAlign: true));
            if (!string.IsNullOrEmpty(zText)) GeneratedNotes.Add(MakeNote(zEndX - 8, zEndY + 4, zText, 13.5, rightAlign: true));

            if (addTicks)
            {
                double xSpan = Math.Max(14, (xRight - ox) * 0.80);
                double ySpan = Math.Max(14, (oy - yTop) * 0.80);
                double zDx = (zEndX - ox) * 0.80;
                double zDy = (zEndY - oy) * 0.80;
                double zLen = Math.Max(1.0, double.Hypot(zDx, zDy));
                double perpZx = -zDy / zLen * 4.5;
                double perpZy = zDx / zLen * 4.5;

                for (int i = 1; i <= tickCount; i++)
                {
                    string val = (i * tickStep).ToString("0.##", CultureInfo.InvariantCulture);
                    double tx = ox + (xSpan * i / tickCount);
                    GeneratedTicks.Add(MakeTick(tx, oy - 4.5, tx, oy + 4.5));
                    GeneratedNotes.Add(MakeNote(tx, oy + 7, val, 10.0));

                    double ty = oy - (ySpan * i / tickCount);
                    GeneratedTicks.Add(MakeTick(ox - 4.5, ty, ox + 4.5, ty));
                    GeneratedNotes.Add(MakeNote(ox + 8, ty - 8, val, 10.0, leftAlign: true));

                    double zx = ox + (zDx * i / tickCount);
                    double zy = oy + (zDy * i / tickCount);
                    GeneratedTicks.Add(MakeTick(zx - perpZx, zy - perpZy, zx + perpZx, zy + perpZy));
                    GeneratedNotes.Add(MakeNote(zx - 8, zy - 4, val, 10.0, rightAlign: true));
                }
            }
        }
    }
}
