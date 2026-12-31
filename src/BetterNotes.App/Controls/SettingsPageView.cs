using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterNotes.App.Services;
using BetterNotes.App.Theming;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Clean, modern in-app Settings page using DynamicResource theme brushes so switching skins
/// updates the entire application live in real time.
/// </summary>
public sealed class SettingsPageView : UserControl
{
    private static readonly (string Name, uint Argb)[] PaperColorPresets =
    [
        ("Pure White", 0xFFFFFFFFu),
        ("Warm Ivory", 0xFFFFFDF5u),
        ("Soft Cream", 0xFFFAF5E8u),
        ("Cool Mist", 0xFFF4F7FBu),
        ("Soft Sage", 0xFFF3F7F4u),
        ("Charcoal", 0xFF1E1E24u),
        ("Midnight", 0xFF161B26u)
    ];

    private static readonly uint[] LineColorPresets =
    [
        0xFF93C5FDu, 0xFFBFDBFEu, 0xFFCBD5E1u, 0xFF64748Bu,
        0xFFFDE047u, 0xFF86EFACu, 0xFFF9A8D4u, 0xFFC4B5FDu
    ];

    private static readonly double[] RuledSpacings = [20.0, 28.0, 38.0, 52.0];
    private static readonly double[] GridSpacings = [18.0, 26.0, 38.0, 54.0];

    private readonly AppSettings _settings;
    private readonly Action _onSettingsChanged;
    private readonly Action _onApplyDefaultsToCurrentPage;
    private readonly Action _onClose;
    private readonly Func<uint, uint?> _openRgbaPicker;
    private readonly Func<string>? _getRecognizerStatus;
    private readonly Func<string>? _getStyleProfileSummary;
    private readonly Action? _onResetStyleProfile;
    private readonly Func<Task>? _onCheckForUpdates;

    private readonly StackPanel _contentStack;

    public SettingsPageView(
        AppSettings settings,
        Action onSettingsChanged,
        Action onApplyDefaultsToCurrentPage,
        Action onClose,
        Func<uint, uint?> openRgbaPicker,
        Func<string>? getRecognizerStatus = null,
        Func<string>? getStyleProfileSummary = null,
        Action? onResetStyleProfile = null,
        Func<Task>? onCheckForUpdates = null)
    {
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;
        _onApplyDefaultsToCurrentPage = onApplyDefaultsToCurrentPage;
        _onClose = onClose;
        _openRgbaPicker = openRgbaPicker;
        _getRecognizerStatus = getRecognizerStatus;
        _getStyleProfileSummary = getStyleProfileSummary;
        _onResetStyleProfile = onResetStyleProfile;
        _onCheckForUpdates = onCheckForUpdates;

        SetResourceReference(BackgroundProperty, "BgPagesPane");

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            PanningDeceleration = 0.001,
            PanningRatio = 1.0
        };

        // Enable smooth vertical drag-scrolling with BOTH Pen (Stylus) and Touch while preserving taps on controls
        bool isStylusDown = false;
        bool isStylusPanning = false;
        double stylusStartY = 0;
        double stylusStartOffset = 0;

        scroll.PreviewStylusDown += (_, e) =>
        {
            // Ignore touch-synthesized stylus events since PanningMode.VerticalOnly handles Touch natively
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch) return;
            isStylusDown = true;
            isStylusPanning = false;
            stylusStartY = e.GetPosition(scroll).Y;
            stylusStartOffset = scroll.VerticalOffset;
        };
        scroll.PreviewStylusMove += (_, e) =>
        {
            if (!isStylusDown || e.InAir) return;
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch) return;
            double curY = e.GetPosition(scroll).Y;
            double dy = curY - stylusStartY;
            if (!isStylusPanning && Math.Abs(dy) > 8.0)
            {
                isStylusPanning = true;
                scroll.CaptureStylus();
            }
            if (isStylusPanning)
            {
                double target = Math.Clamp(stylusStartOffset - dy, 0.0, scroll.ScrollableHeight);
                scroll.ScrollToVerticalOffset(target);
                e.Handled = true;
            }
        };
        scroll.PreviewStylusUp += (_, e) =>
        {
            if (!isStylusDown) return;
            bool wasPanning = isStylusPanning;
            isStylusDown = false;
            isStylusPanning = false;
            if (wasPanning)
            {
                scroll.ReleaseStylusCapture();
                e.Handled = true;
            }
        };
        scroll.LostStylusCapture += (_, _) =>
        {
            isStylusDown = false;
            isStylusPanning = false;
        };

        _contentStack = new StackPanel
        {
            MaxWidth = 860,
            Margin = new Thickness(32, 24, 32, 36),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        scroll.Content = _contentStack;
        Content = scroll;

        Rebuild();
    }

    public static UIElement CreateGearIcon(double size = 16)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var path = new Path
        {
            Data = Geometry.Parse("M 12,8.5 A 3.5,3.5 0 1 1 11.99,8.5 Z M 19.4,15 A 1.65,1.65 0 0 0 19.73,16.82 L 19.79,16.88 A 2,2 0 0 1 16.96,19.71 L 16.9,19.65 A 1.65,1.65 0 0 0 15.08,19.32 A 1.65,1.65 0 0 0 14.08,20.83 L 14.08,21 A 2,2 0 0 1 10.08,21 L 10.08,20.91 A 1.65,1.65 0 0 0 9,19.4 A 1.65,1.65 0 0 0 7.18,19.73 L 7.12,19.79 A 2,2 0 0 1 4.29,16.96 L 4.35,16.9 A 1.65,1.65 0 0 0 4.68,15.08 A 1.65,1.65 0 0 0 3.17,14.08 L 3,14.08 A 2,2 0 0 1 3,10.08 L 3.09,10.08 A 1.65,1.65 0 0 0 4.6,9 A 1.65,1.65 0 0 0 4.27,7.18 L 4.21,7.12 A 2,2 0 0 1 7.04,4.29 L 7.1,4.35 A 1.65,1.65 0 0 0 8.92,4.68 L 9,4.68 A 1.65,1.65 0 0 0 9.92,3.17 L 9.92,3 A 2,2 0 0 1 13.92,3 L 13.92,3.09 A 1.65,1.65 0 0 0 14.92,4.6 A 1.65,1.65 0 0 0 16.74,4.27 L 16.8,4.21 A 2,2 0 0 1 19.63,7.04 L 19.57,7.1 A 1.65,1.65 0 0 0 19.24,8.92 L 19.24,9 A 1.65,1.65 0 0 0 20.75,9.92 L 20.92,9.92 A 2,2 0 0 1 20.92,13.92 L 20.83,13.92 A 1.65,1.65 0 0 0 19.4,15 Z"),
            StrokeThickness = 1.7,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(path);

        return new Viewbox { Width = size, Height = size, Child = c };
    }

    public void RebuildDeferred()
    {
        Dispatcher.BeginInvoke(Rebuild, System.Windows.Threading.DispatcherPriority.Background);
    }

    public void Rebuild()
    {
        _contentStack.Children.Clear();

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 22) };
        var btnBack = new Button
        {
            Content = AppLocalization.T("settings.back"),
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(14, 6, 14, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        btnBack.Click += (_, _) => _onClose();
        DockPanel.SetDock(btnBack, Dock.Right);
        header.Children.Add(btnBack);

        var titleStack = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Border { Margin = new Thickness(0, 0, 10, 0), Child = CreateGearIcon(22) });
        var titleTxt = new TextBlock
        {
            Text = AppLocalization.T("settings.title"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        titleRow.Children.Add(titleTxt);

        var verPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        verPill.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        verPill.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        var verPillTxt = new TextBlock
        {
            Text = GitHubUpdateService.GetCurrentVersionDisplay(),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        verPillTxt.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        verPill.Child = verPillTxt;
        titleRow.Children.Add(verPill);
        titleStack.Children.Add(titleRow);

        var subTxt = new TextBlock
        {
            Text = AppLocalization.T("settings.subtitle"),
            FontSize = 12.5,
            Margin = new Thickness(0, 4, 0, 0)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        titleStack.Children.Add(subTxt);

        header.Children.Add(titleStack);
        _contentStack.Children.Add(header);

        // 0. Language Card
        _contentStack.Children.Add(BuildLanguageCard());

        // 1. Skins / Appearance Card
        _contentStack.Children.Add(BuildSkinsCard());

        // 2. Navigation Layout Card
        _contentStack.Children.Add(BuildLayoutCard());

        // 3. Default Page Background Card
        _contentStack.Children.Add(BuildDefaultBackgroundCard());

        // 4. Search Card
        _contentStack.Children.Add(BuildSearchCard());

        // 5. Handwriting Beautify Card (hidden in public releases while disabled)
        if (GitHubUpdateService.EnableBeautifyHandwritingFeature)
        {
            _contentStack.Children.Add(BuildBeautifyCard());
        }

        // 6. Pen Gestures & Scrolling Card
        _contentStack.Children.Add(BuildPenGesturesCard());

        // 7. MCP Server (AI Assistant Integration) Card
        _contentStack.Children.Add(BuildMcpServerCard());

        // 8. About & GitHub Updates Card
        _contentStack.Children.Add(BuildAboutAndUpdatesCard());

        AppLocalization.TranslateVisualTree(this);
    }

    private Border BuildBeautifyCard()
    {
        var (card, body) = CreateSectionCard(
            "Handwriting Beautify",
            "Automatically beautify handwriting while writing (markers & drawn shapes are always ignored).");

        // 0. Auto-beautify while writing toggle
        var autoRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var autoToggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.EnableAutoBeautifyWhileWriting,
            VerticalAlignment = VerticalAlignment.Center
        };
        autoToggle.Checked += (_, _) => { _settings.EnableAutoBeautifyWhileWriting = true; _onSettingsChanged(); };
        autoToggle.Unchecked += (_, _) => { _settings.EnableAutoBeautifyWhileWriting = false; _onSettingsChanged(); };
        DockPanel.SetDock(autoToggle, Dock.Right);
        autoRow.Children.Add(autoToggle);

        var autoInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var autoTitle = new TextBlock { Text = "Auto-beautify while writing", FontSize = 13.5, FontWeight = FontWeights.SemiBold };
        autoTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var autoDesc = new TextBlock { Text = "Improves each completed word immediately as you move to the next word (markers & shapes ignored).", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        autoDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        autoInfo.Children.Add(autoTitle);
        autoInfo.Children.Add(autoDesc);
        autoRow.Children.Add(autoInfo);
        body.Children.Add(autoRow);

        // 0b. Preserve personal handwriting slant toggle
        var slantRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var slantToggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.BeautifyPreserveUserSlant,
            VerticalAlignment = VerticalAlignment.Center
        };
        slantToggle.Checked += (_, _) => { _settings.BeautifyPreserveUserSlant = true; _onSettingsChanged(); };
        slantToggle.Unchecked += (_, _) => { _settings.BeautifyPreserveUserSlant = false; _onSettingsChanged(); };
        DockPanel.SetDock(slantToggle, Dock.Right);
        slantRow.Children.Add(slantToggle);

        var slantInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var slantTitle = new TextBlock { Text = "Preserve personal handwriting slant", FontSize = 13.5, FontWeight = FontWeights.SemiBold };
        slantTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var slantDesc = new TextBlock { Text = "Keep your consistent italic tilt instead of straightening letters fully upright.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        slantDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        slantInfo.Children.Add(slantTitle);
        slantInfo.Children.Add(slantDesc);
        slantRow.Children.Add(slantInfo);
        body.Children.Add(slantRow);

        // 1. Continuous AI Denoiser Strength slider (0%–100%) with touch & pen drag support
        var strHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var txtStrengthVal = new TextBlock
        {
            Text = $"{(int)Math.Round(Math.Clamp(_settings.BeautifyDefaultStrength, 0.0, 1.0) * 100)}%",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        txtStrengthVal.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        DockPanel.SetDock(txtStrengthVal, Dock.Right);

        var lblStrength = CreateSubLabel("AI Denoiser Strength (0% = Raw Strokes, 100% = Full ONNX Cleanup)");
        strHeader.Children.Add(txtStrengthVal);
        strHeader.Children.Add(lblStrength);
        body.Children.Add(strHeader);

        var strengthSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = Math.Round(Math.Clamp(_settings.BeautifyDefaultStrength, 0.0, 1.0) * 100),
            MinHeight = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 14)
        };
        BeautifyHandwritingDialog.EnableTouchAndPenSliderDrag(strengthSlider);
        strengthSlider.ValueChanged += (_, _) =>
        {
            _settings.BeautifyDefaultStrength = Math.Clamp(strengthSlider.Value / 100.0, 0.0, 1.0);
            txtStrengthVal.Text = $"{(int)Math.Round(strengthSlider.Value)}%";
            _onSettingsChanged();
        };
        body.Children.Add(strengthSlider);

        // 2. External ONNX Model File selector (for swapping / hot-reloading newly trained models)
        body.Children.Add(CreateSubLabel("ONNX Denoiser Model File (.onnx)"));
        var modelCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 6, 0, 6)
        };
        modelCard.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        modelCard.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var modelStack = new StackPanel();
        var txtModelStatus = new TextBlock
        {
            Text = OnnxHandwritingDenoiser.StatusSummary,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        txtModelStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        modelStack.Children.Add(txtModelStatus);

        string displayPath = OnnxHandwritingDenoiser.CurrentModelPath
            ?? _settings.BeautifyModelPath
            ?? "No file selected (default: %LocalAppData%\\BetterNotes\\handwriting_denoiser.onnx)";
        var txtModelPath = new TextBlock
        {
            Text = displayPath,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 8)
        };
        txtModelPath.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        modelStack.Children.Add(txtModelPath);

        var modelBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var btnBrowse = new Button
        {
            Content = "Browse .onnx...",
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        btnBrowse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select ONNX Handwriting Denoiser Model",
                Filter = "ONNX Model (*.onnx)|*.onnx|All Files (*.*)|*.*",
                CheckFileExists = true
            };
            string? curDir = !string.IsNullOrWhiteSpace(OnnxHandwritingDenoiser.CurrentModelPath)
                ? System.IO.Path.GetDirectoryName(OnnxHandwritingDenoiser.CurrentModelPath)
                : null;
            if (!string.IsNullOrWhiteSpace(curDir) && System.IO.Directory.Exists(curDir))
            {
                dlg.InitialDirectory = curDir;
            }
            if (dlg.ShowDialog() == true)
            {
                _settings.BeautifyModelPath = dlg.FileName;
                OnnxHandwritingDenoiser.LoadModel(dlg.FileName);
                _onSettingsChanged();
                RebuildDeferred();
            }
        };

        var btnReload = new Button
        {
            Content = "↻ Reload Model",
            ToolTip = "Hot-reload the .onnx file from disk after training a new checkpoint.",
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnReload.Click += (_, _) =>
        {
            OnnxHandwritingDenoiser.LoadModel(_settings.BeautifyModelPath);
            RebuildDeferred();
        };

        modelBtns.Children.Add(btnBrowse);
        modelBtns.Children.Add(btnReload);
        modelStack.Children.Add(modelBtns);
        modelCard.Child = modelStack;
        body.Children.Add(modelCard);

        return card;
    }

    private Border BuildLanguageCard()
    {
        var (card, body) = CreateSectionCard(
            AppLocalization.T("settings.language.title"),
            AppLocalization.T("settings.language.subtitle"));

        string activeCode = string.IsNullOrWhiteSpace(_settings.LanguageCode) ? "en" : _settings.LanguageCode;

        var combo = new ComboBox
        {
            Width = 290,
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 8),
            FontSize = 13,
            Style = (Style)Application.Current.FindResource("DarkComboBoxStyle")
        };

        ComboBoxItem? selectedItem = null;
        foreach (var lang in AppLocalization.SupportedLanguages)
        {
            string label = string.Equals(lang.NativeName, lang.DisplayName, StringComparison.OrdinalIgnoreCase)
                ? lang.NativeName
                : $"{lang.NativeName}  ({lang.DisplayName})";
            var item = new ComboBoxItem
            {
                Content = label,
                Tag = lang.Code,
                Padding = new Thickness(10, 6, 10, 6),
                FontSize = 13
            };
            combo.Items.Add(item);
            if (string.Equals(activeCode, lang.Code, StringComparison.OrdinalIgnoreCase))
            {
                selectedItem = item;
            }
        }
        combo.SelectedItem = selectedItem ?? (combo.Items.Count > 0 ? combo.Items[0] : null);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem ci && ci.Tag is string code &&
                !string.Equals(_settings.LanguageCode, code, StringComparison.OrdinalIgnoreCase))
            {
                _settings.LanguageCode = code;
                AppLocalization.SetLanguage(code);
                _onSettingsChanged();
                RebuildDeferred();
            }
        };
        body.Children.Add(combo);

        var hintTxt = new TextBlock
        {
            Text = AppLocalization.T("settings.language.hint"),
            FontSize = 11.5
        };
        hintTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        body.Children.Add(hintTxt);

        return card;
    }

    private Border BuildLayoutCard()
    {
        var (card, body) = CreateSectionCard(AppLocalization.T("settings.layout.title"), AppLocalization.T("settings.layout.subtitle"));

        _settings.EnsureLayoutNormalized();

        var topGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Live miniature preview matching the active (SectionsPosition, PagesPosition) pair
        var previewFrame = new Border
        {
            Width = 152,
            Height = 96,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = BuildLayoutMiniPreview(_settings.SectionsPosition, _settings.PagesPosition)
        };
        previewFrame.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetColumn(previewFrame, 0);
        topGrid.Children.Add(previewFrame);

        var controls = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        // Row 1: Sections & Notebooks position (Left / Right / Top)
        controls.Children.Add(CreateSubLabel(AppLocalization.T("settings.layout.sections")));
        var secRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12) };
        foreach (var (pos, label) in new (SectionsPanePosition, string)[]
        {
            (SectionsPanePosition.Left, AppLocalization.T("settings.layout.left")),
            (SectionsPanePosition.Right, AppLocalization.T("settings.layout.right")),
            (SectionsPanePosition.Top, AppLocalization.T("settings.layout.top_tabs"))
        })
        {
            bool sel = _settings.SectionsPosition == pos;
            var btn = new Button
            {
                Content = label,
                MinWidth = 84,
                Height = 30,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 12,
                FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal,
                Style = (Style)Application.Current.FindResource(sel ? "ActiveThemeOptionButtonStyle" : "ThemeOptionButtonStyle")
            };
            var captured = pos;
            btn.Click += (_, _) =>
            {
                if (_settings.SectionsPosition != captured || !_settings.HasIndependentLayoutSettings)
                {
                    _settings.HasIndependentLayoutSettings = true;
                    _settings.SectionsPosition = captured;
                    SyncLegacyLayoutMode();
                    _onSettingsChanged();
                    RebuildDeferred();
                }
            };
            secRow.Children.Add(btn);
        }
        controls.Children.Add(secRow);

        // Row 2: Pages List position (Left / Right)
        controls.Children.Add(CreateSubLabel(AppLocalization.T("settings.layout.pages")));
        var pgRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (pos, label) in new (PagesPanePosition, string)[]
        {
            (PagesPanePosition.Left, AppLocalization.T("settings.layout.left")),
            (PagesPanePosition.Right, AppLocalization.T("settings.layout.right"))
        })
        {
            bool sel = _settings.PagesPosition == pos;
            var btn = new Button
            {
                Content = label,
                MinWidth = 84,
                Height = 30,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 12,
                FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal,
                Style = (Style)Application.Current.FindResource(sel ? "ActiveThemeOptionButtonStyle" : "ThemeOptionButtonStyle")
            };
            var captured = pos;
            btn.Click += (_, _) =>
            {
                if (_settings.PagesPosition != captured || !_settings.HasIndependentLayoutSettings)
                {
                    _settings.HasIndependentLayoutSettings = true;
                    _settings.PagesPosition = captured;
                    SyncLegacyLayoutMode();
                    _onSettingsChanged();
                    RebuildDeferred();
                }
            };
            pgRow.Children.Add(btn);
        }
        controls.Children.Add(pgRow);

        Grid.SetColumn(controls, 1);
        topGrid.Children.Add(controls);

        body.Children.Add(topGrid);
        return card;
    }

    private void SyncLegacyLayoutMode()
    {
        _settings.LayoutMode = (_settings.SectionsPosition, _settings.PagesPosition) switch
        {
            (SectionsPanePosition.Top, PagesPanePosition.Right) => NavigationLayoutMode.TopSectionsRightPages,
            (SectionsPanePosition.Top, PagesPanePosition.Left) => NavigationLayoutMode.TopSectionsLeftPages,
            (SectionsPanePosition.Right, PagesPanePosition.Right) => NavigationLayoutMode.RightVertical,
            _ => NavigationLayoutMode.LeftVertical
        };
    }

    private static Grid BuildLayoutMiniPreview(SectionsPanePosition secPos, PagesPanePosition pgPos)
    {
        var root = new Grid();
        var nbBrush = new SolidColorBrush(Color.FromRgb(26, 26, 30));
        var pgBrush = new SolidColorBrush(Color.FromRgb(50, 50, 58));

        if (secPos == SectionsPanePosition.Top)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var tabsBar = new StackPanel { Orientation = Orientation.Horizontal, Background = nbBrush };
            tabsBar.Children.Add(new Border { Width = 26, Height = 11, CornerRadius = new CornerRadius(3, 3, 0, 0), Background = new SolidColorBrush(Color.FromRgb(107, 63, 160)), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5, 0, 2, 0) });
            tabsBar.Children.Add(new Border { Width = 26, Height = 11, CornerRadius = new CornerRadius(3, 3, 0, 0), Background = new SolidColorBrush(Color.FromRgb(46, 125, 50)), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 2, 0) });
            tabsBar.Children.Add(new Border { Width = 26, Height = 11, CornerRadius = new CornerRadius(3, 3, 0, 0), Background = new SolidColorBrush(Color.FromRgb(57, 73, 120)), VerticalAlignment = VerticalAlignment.Bottom });
            Grid.SetRow(tabsBar, 0);
            root.Children.Add(tabsBar);

            var bottom = new Grid();
            bool pgRight = pgPos == PagesPanePosition.Right;
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = pgRight ? new GridLength(1, GridUnitType.Star) : new GridLength(36) });
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = pgRight ? new GridLength(36) : new GridLength(1, GridUnitType.Star) });
            var pagesPane = new Border { Background = pgBrush };
            var canvasPane = new Border { Background = Brushes.White };
            Grid.SetColumn(pagesPane, pgRight ? 1 : 0);
            Grid.SetColumn(canvasPane, pgRight ? 0 : 1);
            bottom.Children.Add(pagesPane);
            bottom.Children.Add(canvasPane);
            Grid.SetRow(bottom, 1);
            root.Children.Add(bottom);
            return root;
        }

        // Sections Left/Right x Pages Left/Right (4 vertical combinations!)
        var cols = new List<(GridLength Width, Brush Fill)>();
        if (secPos == SectionsPanePosition.Left) cols.Add((new GridLength(26), nbBrush));
        if (pgPos == PagesPanePosition.Left) cols.Add((new GridLength(32), pgBrush));
        cols.Add((new GridLength(1, GridUnitType.Star), Brushes.White));
        if (pgPos == PagesPanePosition.Right) cols.Add((new GridLength(32), pgBrush));
        if (secPos == SectionsPanePosition.Right) cols.Add((new GridLength(26), nbBrush));

        for (int i = 0; i < cols.Count; i++)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = cols[i].Width });
            var pane = new Border { Background = cols[i].Fill };
            Grid.SetColumn(pane, i);
            root.Children.Add(pane);
        }
        return root;
    }

    private Border BuildSkinsCard()
    {
        var (card, body) = CreateSectionCard(AppLocalization.T("settings.appearance.title"), AppLocalization.T("settings.appearance.subtitle"));

        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 3,
            Margin = new Thickness(0, 4, 0, 0)
        };

        foreach (var theme in ThemeManager.BuiltInThemes)
        {
            bool isSelected = string.Equals(_settings.ThemeId, theme.Id, StringComparison.OrdinalIgnoreCase);

            var cardOuter = new Border
            {
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                Cursor = Cursors.Hand
            };
            cardOuter.SetResourceReference(Border.BackgroundProperty, isSelected ? "BgActiveDark" : "BgInputDark");
            cardOuter.SetResourceReference(Border.BorderBrushProperty, isSelected ? "OneNotePurple" : "BorderDark");

            var innerStack = new StackPanel();

            // Mini UI preview bar showing the theme's exact palette
            var preview = new Grid { Height = 46, Margin = new Thickness(0, 0, 0, 10) };
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var p1 = new Border { Background = ThemeManager.MakeBrush(theme.BgDarkest), CornerRadius = new CornerRadius(4, 0, 0, 4) };
            var p2 = new Border { Background = ThemeManager.MakeBrush(theme.BgPagesPane) };
            var p3 = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(0, 4, 4, 0) };
            var pRibbon = new Border
            {
                Height = 11,
                VerticalAlignment = VerticalAlignment.Top,
                Background = ThemeManager.MakeBrush(theme.BgRibbon),
                CornerRadius = new CornerRadius(0, 4, 0, 0)
            };
            var pAccent = new Border
            {
                Height = 3,
                Width = 26,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = ThemeManager.MakeBrush(theme.Accent),
                Margin = new Thickness(6, 0, 0, 0)
            };
            pRibbon.Child = pAccent;
            p3.Child = pRibbon;

            Grid.SetColumn(p1, 0);
            Grid.SetColumn(p2, 1);
            Grid.SetColumn(p3, 2);
            preview.Children.Add(p1);
            preview.Children.Add(p2);
            preview.Children.Add(p3);

            var previewFrame = new Border
            {
                CornerRadius = new CornerRadius(5),
                BorderBrush = ThemeManager.MakeBrush(theme.Border),
                BorderThickness = new Thickness(1),
                Child = preview
            };
            innerStack.Children.Add(previewFrame);

            var nameRow = new DockPanel();
            if (isSelected)
            {
                var check = new TextBlock
                {
                    Text = AppLocalization.T("settings.appearance.active"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                check.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
                DockPanel.SetDock(check, Dock.Right);
                nameRow.Children.Add(check);
            }

            var nameTxt = new TextBlock
            {
                Text = theme.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            };
            nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
            nameRow.Children.Add(nameTxt);
            innerStack.Children.Add(nameRow);

            var descTxt = new TextBlock
            {
                Text = theme.Subtitle,
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 0)
            };
            descTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            innerStack.Children.Add(descTxt);

            cardOuter.Child = innerStack;

            var capturedTheme = theme;
            cardOuter.MouseLeftButtonUp += (_, _) =>
            {
                _settings.ThemeId = capturedTheme.Id;
                ThemeManager.ApplyTheme(capturedTheme.Id);
                _onSettingsChanged();
                RebuildDeferred();
            };

            grid.Children.Add(cardOuter);
        }

        body.Children.Add(grid);
        return card;
    }

    private Border BuildDefaultBackgroundCard()
    {
        var (card, body) = CreateSectionCard(
            AppLocalization.T("settings.bg.title"),
            AppLocalization.T("settings.bg.subtitle"));

        var paperColor = ColorFromArgb(_settings.DefaultPagePaperColorArgb == 0 ? 0xFFFFFFFFu : _settings.DefaultPagePaperColorArgb);
        var lineColor = ColorFromArgb(_settings.DefaultBackgroundLineColorArgb == 0 ? 0xFF93C5FDu : _settings.DefaultBackgroundLineColorArgb);

        // Top row: Live Preview + Paper Colour swatches
        var topGrid = new Grid { Margin = new Thickness(0, 4, 0, 14) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Live preview card of default page
        var livePreview = new Border
        {
            Width = 152,
            Height = 104,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(paperColor),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            ClipToBounds = true,
            Child = BuildLargePatternPreview(_settings.DefaultBackground, _settings.DefaultBackgroundSpacing, new SolidColorBrush(lineColor))
        };
        livePreview.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetColumn(livePreview, 0);
        topGrid.Children.Add(livePreview);

        var colorControls = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        // Default Page Paper Colour
        var paperLbl = CreateSubLabel(AppLocalization.T("settings.bg.paper_color"));
        colorControls.Children.Add(paperLbl);

        var paperRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
        foreach (var (name, argb) in PaperColorPresets)
        {
            bool sel = _settings.DefaultPagePaperColorArgb == argb;
            var sw = new Border
            {
                Width = 28,
                Height = 28,
                Margin = new Thickness(0, 0, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(ColorFromArgb(argb)),
                BorderThickness = new Thickness(sel ? 2.2 : 1),
                Cursor = Cursors.Hand,
                ToolTip = name
            };
            sw.SetResourceReference(Border.BorderBrushProperty, sel ? "OneNotePurple" : "BorderDark");
            uint captured = argb;
            sw.MouseLeftButtonUp += (_, _) =>
            {
                _settings.DefaultPagePaperColorArgb = captured;
                _onSettingsChanged();
                RebuildDeferred();
            };
            paperRow.Children.Add(sw);
        }

        var btnCustomPaper = new Button
        {
            Content = AppLocalization.T("settings.bg.custom"),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(9, 4, 9, 4),
            Height = 28,
            VerticalAlignment = VerticalAlignment.Top
        };
        btnCustomPaper.Click += (_, _) =>
        {
            var picked = _openRgbaPicker(_settings.DefaultPagePaperColorArgb);
            if (picked.HasValue)
            {
                _settings.DefaultPagePaperColorArgb = picked.Value;
                _onSettingsChanged();
                RebuildDeferred();
            }
        };
        paperRow.Children.Add(btnCustomPaper);
        colorControls.Children.Add(paperRow);

        // Default Rule / Grid Line Colour
        colorControls.Children.Add(CreateSubLabel(AppLocalization.T("settings.bg.line_color")));
        var lineRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (uint argb in LineColorPresets)
        {
            bool sel = _settings.DefaultBackgroundLineColorArgb == argb;
            var sw = new Border
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(0, 0, 6, 4),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(ColorFromArgb(argb)),
                BorderThickness = new Thickness(sel ? 2 : 1),
                Cursor = Cursors.Hand
            };
            sw.SetResourceReference(Border.BorderBrushProperty, sel ? "OneNotePurple" : "BorderDark");
            uint captured = argb;
            sw.MouseLeftButtonUp += (_, _) =>
            {
                _settings.DefaultBackgroundLineColorArgb = captured;
                _onSettingsChanged();
                RebuildDeferred();
            };
            lineRow.Children.Add(sw);
        }

        var btnCustomLine = new Button
        {
            Content = AppLocalization.T("settings.bg.custom"),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(9, 3, 9, 3),
            Height = 24,
            VerticalAlignment = VerticalAlignment.Top
        };
        btnCustomLine.Click += (_, _) =>
        {
            var picked = _openRgbaPicker(_settings.DefaultBackgroundLineColorArgb);
            if (picked.HasValue)
            {
                _settings.DefaultBackgroundLineColorArgb = picked.Value;
                _onSettingsChanged();
                RebuildDeferred();
            }
        };
        lineRow.Children.Add(btnCustomLine);
        colorControls.Children.Add(lineRow);

        Grid.SetColumn(colorControls, 1);
        topGrid.Children.Add(colorControls);
        body.Children.Add(topGrid);

        // Default Page Layout (Infinite / A4 Portrait / A4 Landscape)
        body.Children.Add(CreateSubLabel("Default Page Layout"));
        var layoutRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12) };
        foreach (var (mode, label) in new (PageLayoutMode, string)[]
        {
            (PageLayoutMode.Infinite, "Infinite"),
            (PageLayoutMode.A4Portrait, "A4 Portrait"),
            (PageLayoutMode.A4Landscape, "A4 Landscape")
        })
        {
            bool sel = _settings.DefaultPageLayout == mode;
            var btn = new Button
            {
                Content = label,
                Style = (Style)Application.Current.FindResource(sel ? "OneNotePurpleOutlineButtonStyle" : "RibbonToolButtonStyle"),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 6, 0)
            };
            var captured = mode;
            btn.Click += (_, _) =>
            {
                if (_settings.DefaultPageLayout != captured)
                {
                    _settings.DefaultPageLayout = captured;
                    _onSettingsChanged();
                    RebuildDeferred();
                }
            };
            layoutRow.Children.Add(btn);
        }
        body.Children.Add(layoutRow);

        // Default Background Type & Spacing Tiles
        body.Children.Add(CreateSubLabel(AppLocalization.T("settings.bg.pattern")));
        var patternWrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 14) };

        Border CreateTile(PaperBackground bg, double spacing, string label)
        {
            bool sel = _settings.DefaultBackground == bg &&
                       (bg == PaperBackground.Blank || Math.Abs(_settings.DefaultBackgroundSpacing - spacing) < 2.5);

            var inner = new Border
            {
                Width = 54,
                Height = 42,
                Background = new SolidColorBrush(paperColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
                Child = bg == PaperBackground.Blank
                    ? new TextBlock
                    {
                        Text = AppLocalization.T("settings.bg.none"),
                        Foreground = ThemeManager.IsColorDark(_settings.DefaultPagePaperColorArgb) ? Brushes.White : Brushes.Black,
                        FontSize = 11.5,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : BuildSmallPatternPreview(bg, spacing, new SolidColorBrush(lineColor))
            };
            inner.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

            var outer = new Border
            {
                Padding = new Thickness(3),
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(sel ? 2 : 1),
                Cursor = Cursors.Hand,
                ToolTip = label,
                Child = inner
            };
            outer.SetResourceReference(Border.BorderBrushProperty, sel ? "OneNotePurple" : "BorderDark");
            outer.SetResourceReference(Border.BackgroundProperty, sel ? "BgActiveDark" : "BgInputDark");

            outer.MouseLeftButtonUp += (_, _) =>
            {
                _settings.DefaultBackground = bg;
                if (spacing > 0) _settings.DefaultBackgroundSpacing = spacing;
                _onSettingsChanged();
                RebuildDeferred();
            };
            return outer;
        }

        patternWrap.Children.Add(CreateTile(PaperBackground.Blank, 0, "Blank (None)"));
        foreach (double sp in RuledSpacings)
        {
            patternWrap.Children.Add(CreateTile(PaperBackground.Ruled, sp, $"Rule Lines ({sp:0} px)"));
        }
        foreach (double sp in GridSpacings)
        {
            patternWrap.Children.Add(CreateTile(PaperBackground.Grid, sp, $"Grid Lines ({sp:0} px)"));
        }
        foreach (double sp in GridSpacings)
        {
            patternWrap.Children.Add(CreateTile(PaperBackground.Dots, sp, $"Dot Grid ({sp:0} px)"));
        }
        body.Children.Add(patternWrap);

        // Action row: Apply to Current Page + Reset
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal };
        var btnApplyCurrent = new Button
        {
            Content = AppLocalization.T("settings.bg.apply_current"),
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 10, 0)
        };
        btnApplyCurrent.Click += (_, _) => _onApplyDefaultsToCurrentPage();

        var btnResetBg = new Button
        {
            Content = AppLocalization.T("settings.bg.reset"),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(10, 6, 10, 6)
        };
        btnResetBg.Click += (_, _) =>
        {
            _settings.DefaultBackground = PaperBackground.Blank;
            _settings.DefaultBackgroundSpacing = 28.0;
            _settings.DefaultBackgroundLineColorArgb = 0xFF93C5FDu;
            _settings.DefaultPagePaperColorArgb = 0xFFFFFFFFu;
            _onSettingsChanged();
            Rebuild();
        };

        actionRow.Children.Add(btnApplyCurrent);
        actionRow.Children.Add(btnResetBg);
        body.Children.Add(actionRow);

        return card;
    }

    private static (Border Card, StackPanel Body) CreateSectionCard(string title, string subtitle)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 16, 20, 18),
            Margin = new Thickness(0, 0, 0, 18)
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var body = new StackPanel();
        var titleTxt = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        body.Children.Add(titleTxt);

        var subTxt = new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 12)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        body.Children.Add(subTxt);

        card.Child = body;
        return (card, body);
    }

    private Border BuildSearchCard()
    {
        var (card, body) = CreateSectionCard(
            AppLocalization.T("settings.search.title"),
            AppLocalization.T("settings.search.subtitle"));

        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

        var toggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.EnableHandwritingSearch,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Checked += (_, _) =>
        {
            _settings.EnableHandwritingSearch = true;
            _onSettingsChanged();
        };
        toggle.Unchecked += (_, _) =>
        {
            _settings.EnableHandwritingSearch = false;
            _onSettingsChanged();
        };
        DockPanel.SetDock(toggle, Dock.Right);
        row.Children.Add(toggle);

        var infoStack = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var title = new TextBlock
        {
            Text = AppLocalization.T("settings.search.hw_title"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        infoStack.Children.Add(title);

        var desc = new TextBlock
        {
            Text = AppLocalization.T("settings.search.hw_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        infoStack.Children.Add(desc);

        if (_getRecognizerStatus != null)
        {
            var statusTxt = new TextBlock
            {
                Text = _getRecognizerStatus(),
                FontSize = 11.5,
                Margin = new Thickness(0, 6, 0, 0)
            };
            statusTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            infoStack.Children.Add(statusTxt);
        }

        row.Children.Add(infoStack);
        body.Children.Add(row);
        return card;
    }

    private Border BuildPenGesturesCard()
    {
        var (card, body) = CreateSectionCard(
            AppLocalization.T("settings.gestures.title"),
            AppLocalization.T("settings.gestures.subtitle"));

        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

        var toggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.EnableScratchOutGesture,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Checked += (_, _) =>
        {
            _settings.EnableScratchOutGesture = true;
            _onSettingsChanged();
        };
        toggle.Unchecked += (_, _) =>
        {
            _settings.EnableScratchOutGesture = false;
            _onSettingsChanged();
        };
        DockPanel.SetDock(toggle, Dock.Right);
        row.Children.Add(toggle);

        var infoStack = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var title = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.scratch_title"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        infoStack.Children.Add(title);

        var desc = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.scratch_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        infoStack.Children.Add(desc);

        row.Children.Add(infoStack);
        body.Children.Add(row);

        // Divider between Scratch-out and Hold-to-Shape
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 12, 0, 12)
        };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        body.Children.Add(divider);

        var holdRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var holdToggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.EnableHoldToShape,
            VerticalAlignment = VerticalAlignment.Center
        };
        holdToggle.Checked += (_, _) =>
        {
            _settings.EnableHoldToShape = true;
            _onSettingsChanged();
        };
        holdToggle.Unchecked += (_, _) =>
        {
            _settings.EnableHoldToShape = false;
            _onSettingsChanged();
        };
        DockPanel.SetDock(holdToggle, Dock.Right);
        holdRow.Children.Add(holdToggle);

        var holdInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var holdTitle = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.hold_title"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        };
        holdTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        holdInfo.Children.Add(holdTitle);

        var holdDesc = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.hold_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        holdDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        holdInfo.Children.Add(holdDesc);

        holdRow.Children.Add(holdInfo);
        body.Children.Add(holdRow);

        var divider2 = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 12, 0, 12)
        };
        divider2.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        body.Children.Add(divider2);

        var axisRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var axisToggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.LockPanToSingleAxis,
            VerticalAlignment = VerticalAlignment.Center
        };
        axisToggle.Checked += (_, _) =>
        {
            _settings.LockPanToSingleAxis = true;
            _onSettingsChanged();
        };
        axisToggle.Unchecked += (_, _) =>
        {
            _settings.LockPanToSingleAxis = false;
            _onSettingsChanged();
        };
        DockPanel.SetDock(axisToggle, Dock.Right);
        axisRow.Children.Add(axisToggle);

        var axisInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var axisTitle = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.axis_title"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        };
        axisTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        axisInfo.Children.Add(axisTitle);

        var axisDesc = new TextBlock
        {
            Text = AppLocalization.T("settings.gestures.axis_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        axisDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        axisInfo.Children.Add(axisDesc);

        axisRow.Children.Add(axisInfo);
        body.Children.Add(axisRow);
        return card;
    }

    private Border BuildMcpServerCard()
    {
        var (card, body) = CreateSectionCard(
            "MCP Server (AI Integration)",
            "Connect AI assistants (Antigravity, Claude Desktop, Cursor, etc.) directly to your notebooks over standard MCP stdio.");

        string exePath = Environment.ProcessPath ?? "BetterNotes.exe";
        string escapedPath = exePath.Replace("\\", "\\\\");
        string configJson = $$"""
        {
          "mcpServers": {
            "betternotes": {
              "command": "{{escapedPath}}",
              "args": ["--mcp"]
            }
          }
        }
        """;

        var cmdBox = new TextBox
        {
            Text = configJson,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 2, 0, 10),
            BorderThickness = new Thickness(1),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        cmdBox.SetResourceReference(Control.BackgroundProperty, "BgPagesPane");
        cmdBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryDark");
        cmdBox.SetResourceReference(Control.BorderBrushProperty, "BorderDark");
        body.Children.Add(cmdBox);

        var footerRow = new DockPanel();
        var btnCopy = new Button
        {
            Content = "Copy MCP Config",
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12,
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        btnCopy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(configJson);
                btnCopy.Content = "Copied!";
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
                timer.Tick += (_, _) => { timer.Stop(); btnCopy.Content = "Copy MCP Config"; };
                timer.Start();
            }
            catch { }
        };
        DockPanel.SetDock(btnCopy, Dock.Right);
        footerRow.Children.Add(btnCopy);

        var toolsDesc = new TextBlock
        {
            Text = "On-demand stdio mode (nothing runs in the background). Exposes 16 tools: browse/search/read notes, PDF text & handwriting OCR, add notes/equations/todos/PDFs, and export (PDF, SVG, .notes, .one/.onepkg).",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        toolsDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        footerRow.Children.Add(toolsDesc);

        body.Children.Add(footerRow);
        return card;
    }

    private Border BuildAboutAndUpdatesCard()
    {
        var (card, body) = CreateSectionCard(
            AppLocalization.T("settings.about.title"),
            AppLocalization.T("settings.about.subtitle"));

        // Version display row
        string installMode = GitHubUpdateService.IsInstalledApp()
            ? AppLocalization.T("settings.about.installed_mode")
            : AppLocalization.T("settings.about.portable_mode");
        var verRow = new DockPanel { Margin = new Thickness(0, 2, 0, 12) };
        var verBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        verBadge.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        verBadge.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        var verBadgeTxt = new TextBlock
        {
            Text = $"BetterNotes {GitHubUpdateService.GetCurrentVersionDisplay()} ({installMode})",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        };
        verBadgeTxt.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        verBadge.Child = verBadgeTxt;
        DockPanel.SetDock(verBadge, Dock.Right);
        verRow.Children.Add(verBadge);

        var verInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var verTitle = new TextBlock { Text = AppLocalization.T("settings.about.installed_version"), FontSize = 13.5, FontWeight = FontWeights.SemiBold };
        verTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var verDesc = new TextBlock
        {
            Text = GitHubUpdateService.IsInstalledApp()
                ? AppLocalization.T("settings.about.installed_desc")
                : AppLocalization.T("settings.about.portable_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        verDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        verInfo.Children.Add(verTitle);
        verInfo.Children.Add(verDesc);
        verRow.Children.Add(verInfo);
        body.Children.Add(verRow);

        var divider1 = new Border { Height = 1, Margin = new Thickness(0, 4, 0, 12) };
        divider1.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        body.Children.Add(divider1);

        // GitHub repository input
        body.Children.Add(CreateSubLabel(AppLocalization.T("settings.about.repo_label")));
        var repoRow = new DockPanel { Margin = new Thickness(0, 6, 0, 12) };
        var btnCheck = new Button
        {
            Content = AppLocalization.T("settings.about.check_updates"),
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 12,
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        DockPanel.SetDock(btnCheck, Dock.Right);
        repoRow.Children.Add(btnCheck);

        var txtRepo = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(_settings.GitHubUpdateRepo)
                ? AppSettings.DefaultGitHubUpdateRepo
                : _settings.GitHubUpdateRepo,
            Height = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12.5,
            ToolTip = "Example: Nexus-2-1/BetterNotes"
        };
        txtRepo.SetResourceReference(Control.BackgroundProperty, "BgPagesPane");
        txtRepo.SetResourceReference(Control.ForegroundProperty, "TextPrimaryDark");
        txtRepo.SetResourceReference(Control.BorderBrushProperty, "BorderDark");
        txtRepo.LostFocus += (_, _) =>
        {
            string val = txtRepo.Text?.Trim() ?? string.Empty;
            if (!string.Equals(_settings.GitHubUpdateRepo, val, StringComparison.Ordinal))
            {
                _settings.GitHubUpdateRepo = val;
                _onSettingsChanged();
            }
        };
        repoRow.Children.Add(txtRepo);
        body.Children.Add(repoRow);

        btnCheck.Click += async (_, _) =>
        {
            _settings.GitHubUpdateRepo = txtRepo.Text?.Trim() ?? string.Empty;
            _onSettingsChanged();
            if (_onCheckForUpdates == null) return;
            btnCheck.IsEnabled = false;
            btnCheck.Content = AppLocalization.T("settings.about.checking");
            try
            {
                await _onCheckForUpdates();
            }
            finally
            {
                btnCheck.IsEnabled = true;
                btnCheck.Content = AppLocalization.T("settings.about.check_updates");
            }
        };

        // Auto-check on startup toggle
        var autoCheckRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var autoCheckToggle = new CheckBox
        {
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _settings.AutoCheckUpdatesOnStartup,
            VerticalAlignment = VerticalAlignment.Center
        };
        autoCheckToggle.Checked += (_, _) => { _settings.AutoCheckUpdatesOnStartup = true; _onSettingsChanged(); };
        autoCheckToggle.Unchecked += (_, _) => { _settings.AutoCheckUpdatesOnStartup = false; _onSettingsChanged(); };
        DockPanel.SetDock(autoCheckToggle, Dock.Right);
        autoCheckRow.Children.Add(autoCheckToggle);

        var autoCheckInfo = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var autoCheckTitle = new TextBlock { Text = AppLocalization.T("settings.about.auto_check_title"), FontSize = 13.5, FontWeight = FontWeights.SemiBold };
        autoCheckTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var autoCheckDesc = new TextBlock
        {
            Text = AppLocalization.T("settings.about.auto_check_desc"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        autoCheckDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        autoCheckInfo.Children.Add(autoCheckTitle);
        autoCheckInfo.Children.Add(autoCheckDesc);
        autoCheckRow.Children.Add(autoCheckInfo);
        body.Children.Add(autoCheckRow);

        return card;
    }

    private static TextBlock CreateSubLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        return tb;
    }

    private static Color ColorFromArgb(uint argb)
    {
        return Color.FromArgb(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF));
    }

    private static Canvas BuildSmallPatternPreview(PaperBackground bg, double spacing, Brush lineBrush)
    {
        var c = new Canvas { Width = 54, Height = 42 };
        double step = spacing switch { <= 20 => 5.5, <= 28 => 7.5, <= 42 => 10.5, _ => 14.0 };
        if (bg == PaperBackground.Ruled)
        {
            for (double y = step; y < 41; y += step)
                c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 54, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
            c.Children.Add(new Line { X1 = 9, Y1 = 0, X2 = 9, Y2 = 42, Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)), StrokeThickness = 1 });
        }
        else if (bg == PaperBackground.Grid)
        {
            for (double x = step; x < 53; x += step)
                c.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = 42, Stroke = lineBrush, StrokeThickness = 1 });
            for (double y = step; y < 41; y += step)
                c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 54, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
        }
        else if (bg == PaperBackground.Dots)
        {
            for (double y = step; y < 41; y += step)
                for (double x = step; x < 53; x += step)
                {
                    var d = new Ellipse { Width = 2, Height = 2, Fill = lineBrush };
                    Canvas.SetLeft(d, x - 1);
                    Canvas.SetTop(d, y - 1);
                    c.Children.Add(d);
                }
        }
        return c;
    }

    private static Canvas BuildLargePatternPreview(PaperBackground bg, double spacing, Brush lineBrush)
    {
        var c = new Canvas { Width = 152, Height = 104 };
        if (bg == PaperBackground.Blank) return c;

        double step = Math.Clamp(spacing * 0.55, 8.0, 32.0);
        if (bg == PaperBackground.Ruled)
        {
            for (double y = step; y < 103; y += step)
                c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 152, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
            c.Children.Add(new Line { X1 = 22, Y1 = 0, X2 = 22, Y2 = 104, Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)), StrokeThickness = 1.2 });
        }
        else if (bg == PaperBackground.Grid)
        {
            for (double x = step; x < 151; x += step)
                c.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = 104, Stroke = lineBrush, StrokeThickness = 1 });
            for (double y = step; y < 103; y += step)
                c.Children.Add(new Line { X1 = 0, Y1 = y, X2 = 152, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
        }
        else if (bg == PaperBackground.Dots)
        {
            for (double y = step; y < 103; y += step)
                for (double x = step; x < 151; x += step)
                {
                    var d = new Ellipse { Width = 2.4, Height = 2.4, Fill = lineBrush };
                    Canvas.SetLeft(d, x - 1.2);
                    Canvas.SetTop(d, y - 1.2);
                    c.Children.Add(d);
                }
        }
        return c;
    }
}
