using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Dark modal dialog for inserting either a Website URL link or an internal link
/// to any Notebook / Section / Page (with optional PDF page or canvas position).
/// </summary>
public sealed class InsertLinkDialog : Window
{
    private readonly IReadOnlyList<Notebook> _notebooks;
    private double? _pickedWorldX;
    private double? _pickedWorldY;

    private CanvasLinkKind _activeKind = CanvasLinkKind.WebUrl;
    private readonly Button _btnTabWeb;
    private readonly Button _btnTabPage;
    private readonly StackPanel _webPanel;
    private readonly StackPanel _pagePanel;

    private readonly TextBox _txtDisplayText;
    private readonly TextBox _txtUrl;
    private readonly ComboBox _cmbNotebook;
    private readonly ComboBox _cmbSection;
    private readonly ComboBox _cmbPage;
    private readonly TextBlock _txtPositionStatus;
    private readonly Button _btnClearPosition;

    public CanvasLink? ResultLink { get; private set; }
    public bool PickPositionRequested { get; private set; }
    public (string NotebookId, string SectionId, string PageId, string DisplayText)? PickPositionTarget { get; private set; }

    public InsertLinkDialog(
        Window? owner,
        IReadOnlyList<Notebook> notebooks,
        Notebook? currentNotebook,
        Section? currentSection,
        NotePage? currentPage,
        CanvasLink? existingLink = null)
    {
        Owner = owner;
        _notebooks = notebooks;
        _pickedWorldX = existingLink?.TargetWorldX;
        _pickedWorldY = existingLink?.TargetWorldY;

        if (existingLink != null)
        {
            _activeKind = existingLink.Kind;
        }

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
            Width = 460,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 16, 20, 16),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.45
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var root = new StackPanel();

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };
        var btnX = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnX.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var title = new TextBlock
        {
            Text = existingLink == null ? "Insert Link" : "Edit Link",
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        header.Children.Add(title);
        root.Children.Add(header);

        // Tab Switcher: Website vs Page / Position
        var tabGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _btnTabWeb = new Button { Content = "🌐  Website URL", Padding = new Thickness(10, 7, 10, 7), HorizontalContentAlignment = HorizontalAlignment.Center };
        _btnTabPage = new Button { Content = "📄  Page / Position", Padding = new Thickness(10, 7, 10, 7), HorizontalContentAlignment = HorizontalAlignment.Center };
        _btnTabWeb.Click += (_, _) => { _activeKind = CanvasLinkKind.WebUrl; RefreshTabs(); };
        _btnTabPage.Click += (_, _) => { _activeKind = CanvasLinkKind.InternalPage; RefreshTabs(); };

        Grid.SetColumn(_btnTabWeb, 0);
        Grid.SetColumn(_btnTabPage, 2);
        tabGrid.Children.Add(_btnTabWeb);
        tabGrid.Children.Add(_btnTabPage);
        root.Children.Add(tabGrid);

        // Display Text
        root.Children.Add(CreateFieldLabel("Display Text"));
        _txtDisplayText = CreateInputBox(existingLink?.DisplayText ?? string.Empty);
        _txtDisplayText.Margin = new Thickness(0, 0, 0, 12);
        root.Children.Add(_txtDisplayText);

        // Tab 1: Website URL
        _webPanel = new StackPanel();
        _webPanel.Children.Add(CreateFieldLabel("Website Address (URL)"));
        _txtUrl = CreateInputBox(existingLink?.Url ?? "https://");
        _txtUrl.Margin = new Thickness(0, 0, 0, 12);
        _webPanel.Children.Add(_txtUrl);
        root.Children.Add(_webPanel);

        // Tab 2: Page / Position
        _pagePanel = new StackPanel();
        _pagePanel.Children.Add(CreateFieldLabel("Notebook"));
        _cmbNotebook = CreateCombo();
        _pagePanel.Children.Add(_cmbNotebook);

        _pagePanel.Children.Add(CreateFieldLabel("Section"));
        _cmbSection = CreateCombo();
        _pagePanel.Children.Add(_cmbSection);

        _pagePanel.Children.Add(CreateFieldLabel("Page"));
        _cmbPage = CreateCombo();
        _pagePanel.Children.Add(_cmbPage);

        _pagePanel.Children.Add(CreateFieldLabel("Position on Page (optional)"));
        var posRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };

        _btnClearPosition = new Button
        {
            Content = "✕",
            ToolTip = "Clear chosen position (link to whole page)",
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(6, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            Visibility = _pickedWorldY.HasValue ? Visibility.Visible : Visibility.Collapsed
        };
        _btnClearPosition.Click += (_, _) =>
        {
            _pickedWorldX = null;
            _pickedWorldY = null;
            RefreshPositionStatus();
        };
        DockPanel.SetDock(_btnClearPosition, Dock.Right);
        posRow.Children.Add(_btnClearPosition);

        var btnPickPosition = new Button
        {
            Content = "📍  Pick Position on Page...",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        btnPickPosition.Click += (_, _) =>
        {
            if (_cmbNotebook.SelectedItem is not Notebook nb ||
                _cmbSection.SelectedItem is not Section sec ||
                _cmbPage.SelectedItem is not NotePage pg)
            {
                return;
            }
            string display = string.IsNullOrWhiteSpace(_txtDisplayText.Text) ? pg.Title : _txtDisplayText.Text.Trim();
            PickPositionRequested = true;
            PickPositionTarget = (nb.Id, sec.Id, pg.Id, display);
            DialogResult = true;
            Close();
        };
        DockPanel.SetDock(btnPickPosition, Dock.Left);
        posRow.Children.Add(btnPickPosition);

        _txtPositionStatus = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _txtPositionStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        posRow.Children.Add(_txtPositionStatus);

        _pagePanel.Children.Add(posRow);
        root.Children.Add(_pagePanel);
        RefreshPositionStatus();

        // Populate dropdowns
        _cmbNotebook.ItemsSource = _notebooks;
        _cmbNotebook.DisplayMemberPath = nameof(Notebook.Name);
        _cmbNotebook.SelectionChanged += (_, _) => PopulateSections(null);
        _cmbSection.SelectionChanged += (_, _) => PopulatePages(null);
        _cmbPage.SelectionChanged += (_, _) =>
        {
            if (_activeKind == CanvasLinkKind.InternalPage &&
                string.IsNullOrWhiteSpace(_txtDisplayText.Text) &&
                _cmbPage.SelectedItem is NotePage pg)
            {
                _txtDisplayText.Text = pg.Title;
            }
        };

        var targetNb = _notebooks.FirstOrDefault(n => n.Id == existingLink?.TargetNotebookId)
                       ?? currentNotebook
                       ?? _notebooks.FirstOrDefault();
        _cmbNotebook.SelectedItem = targetNb;
        PopulateSections(existingLink?.TargetSectionId ?? currentSection?.Id);
        PopulatePages(existingLink?.TargetPageId ?? currentPage?.Id);

        // Footer
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var btnOk = new Button
        {
            Content = existingLink == null ? "Insert Link" : "Save Link",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold,
            IsDefault = true
        };
        btnOk.Click += (_, _) => CommitAndClose(existingLink);

        footer.Children.Add(btnCancel);
        footer.Children.Add(btnOk);
        root.Children.Add(footer);

        card.Child = root;
        outerHost.Child = card;
        Content = outerHost;

        RefreshTabs();
    }

    private void PopulateSections(string? selectSectionId)
    {
        if (_cmbNotebook.SelectedItem is not Notebook nb)
        {
            _cmbSection.ItemsSource = null;
            return;
        }
        _cmbSection.ItemsSource = nb.Sections;
        _cmbSection.DisplayMemberPath = nameof(Section.Name);
        _cmbSection.SelectedItem = nb.Sections.FirstOrDefault(s => s.Id == selectSectionId) ?? nb.Sections.FirstOrDefault();
    }

    private void PopulatePages(string? selectPageId)
    {
        if (_cmbSection.SelectedItem is not Section sec)
        {
            _cmbPage.ItemsSource = null;
            return;
        }
        _cmbPage.ItemsSource = sec.Pages;
        _cmbPage.DisplayMemberPath = nameof(NotePage.Title);
        _cmbPage.SelectedItem = sec.Pages.FirstOrDefault(p => p.Id == selectPageId) ?? sec.Pages.FirstOrDefault();
    }

    private void RefreshTabs()
    {
        var activeStyle = (Style)Application.Current.FindResource("ActiveThemeOptionButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("ThemeOptionButtonStyle");
        _btnTabWeb.Style = _activeKind == CanvasLinkKind.WebUrl ? activeStyle : normalStyle;
        _btnTabPage.Style = _activeKind == CanvasLinkKind.InternalPage ? activeStyle : normalStyle;
        _webPanel.Visibility = _activeKind == CanvasLinkKind.WebUrl ? Visibility.Visible : Visibility.Collapsed;
        _pagePanel.Visibility = _activeKind == CanvasLinkKind.InternalPage ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CommitAndClose(CanvasLink? existing)
    {
        if (_activeKind == CanvasLinkKind.WebUrl)
        {
            string rawUrl = _txtUrl.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl == "https://") return;
            if (!rawUrl.Contains("://", StringComparison.Ordinal))
            {
                rawUrl = "https://" + rawUrl;
            }
            string display = string.IsNullOrWhiteSpace(_txtDisplayText.Text) ? rawUrl : _txtDisplayText.Text.Trim();

            ResultLink = new CanvasLink
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Kind = CanvasLinkKind.WebUrl,
                DisplayText = display,
                Url = rawUrl,
                ColorArgb = existing?.ColorArgb ?? 0xFF2563EB
            };
        }
        else
        {
            if (_cmbNotebook.SelectedItem is not Notebook nb ||
                _cmbSection.SelectedItem is not Section sec ||
                _cmbPage.SelectedItem is not NotePage pg)
            {
                return;
            }

            string display = string.IsNullOrWhiteSpace(_txtDisplayText.Text) ? pg.Title : _txtDisplayText.Text.Trim();

            ResultLink = new CanvasLink
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Kind = CanvasLinkKind.InternalPage,
                DisplayText = display,
                TargetNotebookId = nb.Id,
                TargetSectionId = sec.Id,
                TargetPageId = pg.Id,
                TargetPdfPageIndex = null,
                TargetWorldX = _pickedWorldX,
                TargetWorldY = _pickedWorldY,
                ColorArgb = existing?.ColorArgb ?? 0xFF7C3AED
            };
        }

        DialogResult = true;
        Close();
    }

    private void RefreshPositionStatus()
    {
        if (_pickedWorldX.HasValue || _pickedWorldY.HasValue)
        {
            _txtPositionStatus.Text = "Position selected ✓";
            _btnClearPosition.Visibility = Visibility.Visible;
        }
        else
        {
            _txtPositionStatus.Text = "Whole page";
            _btnClearPosition.Visibility = Visibility.Collapsed;
        }
    }

    private static TextBlock CreateFieldLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        return tb;
    }

    private static TextBox CreateInputBox(string text)
    {
        var tb = new TextBox
        {
            Text = text,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1)
        };
        tb.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        tb.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        tb.SetResourceReference(TextBox.BorderBrushProperty, "BorderDark");
        return tb;
    }

    private static ComboBox CreateCombo()
    {
        return new ComboBox
        {
            Height = 30,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 10)
        };
    }
}
