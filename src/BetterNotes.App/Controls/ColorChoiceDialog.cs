using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Clean, modern colour swatch dialog for choosing Notebook or Section colours,
/// with one-click presets plus a Custom Colour button opening the full RGBA picker.
/// </summary>
public sealed class ColorChoiceDialog : Window
{
    // Curated OneNote-inspired rich section/notebook tab colours (high legibility with white text)
    private static readonly (string Name, string Hex)[] PresetColors =
    [
        ("Royal Purple", "#6B3FA0"),
        ("Plum", "#8E3B72"),
        ("Crimson", "#9E1B24"),
        ("Brick Red", "#B83B32"),
        ("Burnt Orange", "#B85C1E"),
        ("Ochre Gold", "#9A7400"),
        ("Forest Green", "#2E7D32"),
        ("Olive", "#557A2E"),
        ("Deep Teal", "#006978"),
        ("Ocean Blue", "#1D6FA5"),
        ("Indigo Slate", "#394978"),
        ("Cobalt", "#2F5597"),
        ("Chestnut", "#7A4E34"),
        ("Warm Slate", "#6B7280"),
        ("Steel", "#4B5E73"),
        ("Rosewood", "#A04668"),
        ("Emerald", "#1E8E68"),
        ("Charcoal", "#3F3F46")
    ];

    public string? SelectedColorHex { get; private set; }

    public ColorChoiceDialog(Window? owner, string title, string currentColorHex)
    {
        Owner = owner;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        var outerHost = new Border { Padding = new Thickness(16), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 340,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 16, 18, 16),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.42
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var stack = new StackPanel();

        // Header (drag from header only so colour swatches never lose clicks)
        var headerRow = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 12),
            Background = Brushes.Transparent
        };
        headerRow.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };
        var closeBtn = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        closeBtn.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(closeBtn, Dock.Right);
        headerRow.Children.Add(closeBtn);

        var titleTxt = new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        headerRow.Children.Add(titleTxt);
        stack.Children.Add(headerRow);

        // Swatch grid (6 columns x 3 rows)
        var grid = new UniformGrid { Columns = 6, Margin = new Thickness(0, 0, 0, 14) };
        string normalizedCurrent = currentColorHex.Trim().ToUpperInvariant();

        foreach (var (name, hex) in PresetColors)
        {
            bool isSelected = string.Equals(hex, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
            var col = (Color)ColorConverter.ConvertFromString(hex);

            var swatch = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(col),
                BorderBrush = isSelected ? Brushes.White : new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
                BorderThickness = new Thickness(isSelected ? 2.5 : 1),
                Margin = new Thickness(5),
                Cursor = Cursors.Hand,
                ToolTip = name
            };

            if (isSelected)
            {
                swatch.Child = new TextBlock
                {
                    Text = "✓",
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            string capturedHex = hex;
            swatch.MouseEnter += (_, _) => swatch.Opacity = 0.86;
            swatch.MouseLeave += (_, _) => swatch.Opacity = 1.0;
            swatch.MouseLeftButtonDown += (_, e) =>
            {
                SelectedColorHex = capturedHex;
                DialogResult = true;
                e.Handled = true;
                Close();
            };

            grid.Children.Add(swatch);
        }

        stack.Children.Add(grid);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 12) };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        stack.Children.Add(divider);

        // Footer: Custom Colour... + Cancel
        var footer = new DockPanel();

        var customBtn = new Button
        {
            Content = "🎨  Custom Colour...",
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            Padding = new Thickness(10, 6, 12, 6),
            FontSize = 12.5
        };
        customBtn.Click += (_, _) =>
        {
            uint initialArgb = ParseHexToArgb(currentColorHex);
            var picker = new RgbaColorPickerWindow(initialArgb) { Owner = this };
            if (picker.ShowDialog() == true)
            {
                uint argb = picker.SelectedArgb;
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                SelectedColorHex = $"#{r:X2}{g:X2}{b:X2}";
                DialogResult = true;
                Close();
            }
        };
        DockPanel.SetDock(customBtn, Dock.Left);
        footer.Children.Add(customBtn);

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true
        };
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };
        footer.Children.Add(cancelBtn);

        stack.Children.Add(footer);
        card.Child = stack;
        outerHost.Child = card;
        Content = outerHost;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        };
    }

    private static uint ParseHexToArgb(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            return DrawingToolPreset.MakeArgb(255, c.R, c.G, c.B);
        }
        catch
        {
            return 0xFF3B82F6u;
        }
    }
}
