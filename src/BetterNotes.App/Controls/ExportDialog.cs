using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.App.Export;
using BetterNotes.App.Rendering;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Win32;

namespace BetterNotes.App.Controls;

/// <summary>
/// Modern, theme-matched Export dialog supporting Page / Section / Notebook scopes,
/// .pdf (with handwriting & clickable Table of Contents) and .notes formats,
/// plus checkboxes to deselect individual sections or pages.
/// </summary>
public sealed class ExportDialog : Window
{
    private readonly NotebookRepository _repository;
    private readonly Notebook _notebook;
    private readonly Section? _currentSection;
    private readonly NotePage? _currentPage;

    private ExportScope _scope;
    private ExportFormat _format;
    private bool _includeToc = true;
    private bool _isExporting;
    private bool _updatingCheckboxes;

    private readonly Dictionary<string, bool> _pageSelectedById = new();
    private readonly Dictionary<string, CheckBox> _sectionCheckBoxes = new();
    private readonly Dictionary<string, CheckBox> _pageCheckBoxes = new();

    private Button _btnScopePage = null!;
    private Button _btnScopeSection = null!;
    private Button _btnScopeNotebook = null!;
    private Button _btnFormatPdf = null!;
    private Button _btnFormatSvg = null!;
    private Button _btnFormatNotes = null!;
    private Button _btnFormatOneNote = null!;
    private CheckBox _chkToc = null!;
    private Border _selectionContainer = null!;
    private StackPanel _selectionList = null!;
    private TextBlock _txtSelectionCount = null!;
    private StackPanel _progressPanel = null!;
    private ProgressBar _progressBar = null!;
    private TextBlock _txtProgressStatus = null!;
    private Button _btnExport = null!;
    private Button _btnCancel = null!;

    public ExportDialog(
        Window? owner,
        NotebookRepository repository,
        Notebook notebook,
        Section? currentSection,
        NotePage? currentPage,
        ExportScope initialScope = ExportScope.Notebook,
        ExportFormat initialFormat = ExportFormat.Pdf)
    {
        Owner = owner;
        _repository = repository;
        _notebook = notebook;
        _currentSection = currentSection ?? notebook.Sections.FirstOrDefault();
        _currentPage = currentPage ?? _currentSection?.Pages.FirstOrDefault();
        _scope = initialScope;
        _format = initialFormat;

        // Default: every page in the notebook starts selected
        foreach (var sec in _notebook.Sections)
        {
            foreach (var page in sec.Pages)
            {
                _pageSelectedById[page.Id] = true;
            }
        }

        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        BuildUi();
        RefreshScopeAndFormatUi();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_isExporting)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        };
    }

    private void BuildUi()
    {
        var outerHost = new Border { Padding = new Thickness(18), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 540,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 28,
                ShadowDepth = 6,
                Opacity = 0.45
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var rootStack = new StackPanel();

        // Header (drag window from header only so dialog buttons/cards never lose clicks)
        var header = new DockPanel
        {
            Margin = new Thickness(22, 18, 18, 12),
            Background = Brushes.Transparent
        };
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
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            BorderThickness = new Thickness(0)
        };
        btnX.Click += (_, _) => { if (!_isExporting) { DialogResult = false; Close(); } };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var titleStack = new StackPanel();
        var titleTxt = new TextBlock
        {
            Text = "Export Notes",
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        titleStack.Children.Add(titleTxt);

        var subTxt = new TextBlock
        {
            Text = $"Notebook: {_notebook.Name}",
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        titleStack.Children.Add(subTxt);

        header.Children.Add(titleStack);
        rootStack.Children.Add(header);

        var body = new StackPanel { Margin = new Thickness(22, 0, 22, 16) };

        // 1. Scope selector (Page / Section / Notebook)
        body.Children.Add(CreateSectionLabel("1. What to export"));
        var scopeGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _btnScopePage = CreateScopeButton("Current Page", ExportScope.Page);
        _btnScopeSection = CreateScopeButton("Current Section", ExportScope.Section);
        _btnScopeNotebook = CreateScopeButton("Notebook", ExportScope.Notebook);

        _btnScopePage.IsEnabled = _currentPage != null;
        _btnScopeSection.IsEnabled = _currentSection != null;

        Grid.SetColumn(_btnScopePage, 0);
        Grid.SetColumn(_btnScopeSection, 2);
        Grid.SetColumn(_btnScopeNotebook, 4);
        scopeGrid.Children.Add(_btnScopePage);
        scopeGrid.Children.Add(_btnScopeSection);
        scopeGrid.Children.Add(_btnScopeNotebook);
        body.Children.Add(scopeGrid);

        // 2. Format selector (.pdf vs .svg vs .notes vs .one)
        body.Children.Add(CreateSectionLabel("2. Export format"));
        var formatGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        formatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _btnFormatPdf = CreateFormatButton("PDF (.pdf)", ExportFormat.Pdf);
        _btnFormatSvg = CreateFormatButton("SVG (.svg)", ExportFormat.Svg);
        _btnFormatNotes = CreateFormatButton("BetterNotes (.notes)", ExportFormat.Notes);
        _btnFormatOneNote = CreateFormatButton("OneNote (.one)", ExportFormat.OneNote);

        Grid.SetColumn(_btnFormatPdf, 0);
        Grid.SetColumn(_btnFormatSvg, 2);
        Grid.SetColumn(_btnFormatNotes, 4);
        Grid.SetColumn(_btnFormatOneNote, 6);
        formatGrid.Children.Add(_btnFormatPdf);
        formatGrid.Children.Add(_btnFormatSvg);
        formatGrid.Children.Add(_btnFormatNotes);
        formatGrid.Children.Add(_btnFormatOneNote);
        body.Children.Add(formatGrid);

        // PDF Table of Contents toggle switch slider
        _chkToc = new CheckBox
        {
            Content = "Include Table of Contents",
            Style = (Style)Application.Current.FindResource("ToggleSwitchStyle"),
            IsChecked = _includeToc,
            Margin = new Thickness(2, 2, 0, 12)
        };
        _chkToc.Checked += (_, _) => _includeToc = true;
        _chkToc.Unchecked += (_, _) => _includeToc = false;
        body.Children.Add(_chkToc);

        // 3. Section / Page selection checklist (shown for Section and Notebook scopes)
        _selectionContainer = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        _selectionContainer.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        _selectionContainer.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var selStack = new StackPanel();
        var selHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

        var btnNone = new Button
        {
            Content = "Deselect All",
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            FontSize = 11.5,
            Padding = new Thickness(7, 3, 7, 3)
        };
        btnNone.Click += (_, _) => SetAllVisiblePagesSelected(false);
        DockPanel.SetDock(btnNone, Dock.Right);
        selHeader.Children.Add(btnNone);

        var btnAll = new Button
        {
            Content = "Select All",
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            FontSize = 11.5,
            Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 0, 4, 0)
        };
        btnAll.Click += (_, _) => SetAllVisiblePagesSelected(true);
        DockPanel.SetDock(btnAll, Dock.Right);
        selHeader.Children.Add(btnAll);

        _txtSelectionCount = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtSelectionCount.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        selHeader.Children.Add(_txtSelectionCount);
        selStack.Children.Add(selHeader);

        var scroll = new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _selectionList = new StackPanel();
        scroll.Content = _selectionList;
        selStack.Children.Add(scroll);

        _selectionContainer.Child = selStack;
        body.Children.Add(_selectionContainer);

        // Live progress bar (hidden until exporting)
        _progressPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 2) };
        _txtProgressStatus = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        _txtProgressStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        _progressBar = new ProgressBar
        {
            Height = 7,
            Minimum = 0,
            Maximum = 100,
            Foreground = new SolidColorBrush(Color.FromRgb(139, 92, 246))
        };
        _progressBar.SetResourceReference(ProgressBar.BackgroundProperty, "BgInputDark");
        _progressPanel.Children.Add(_txtProgressStatus);
        _progressPanel.Children.Add(_progressBar);
        body.Children.Add(_progressPanel);

        rootStack.Children.Add(body);

        // Footer divider & actions
        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        rootStack.Children.Add(divider);

        var footer = new Border
        {
            Padding = new Thickness(20, 13, 20, 13),
            CornerRadius = new CornerRadius(0, 0, 12, 12)
        };
        footer.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");

        var footerBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        _btnCancel = new Button
        {
            Content = "Cancel",
            MinWidth = 86,
            Height = 34,
            Margin = new Thickness(0, 0, 10, 0),
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsCancel = true
        };
        _btnCancel.Click += (_, _) => { if (!_isExporting) { DialogResult = false; Close(); } };

        _btnExport = new Button
        {
            Content = "Export...",
            MinWidth = 112,
            Height = 34,
            Padding = new Thickness(18, 0, 18, 0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            IsDefault = true
        };
        ApplyPrimaryButtonTemplate(_btnExport);
        _btnExport.Click += BtnExport_Click;

        footerBtns.Children.Add(_btnCancel);
        footerBtns.Children.Add(_btnExport);
        footer.Child = footerBtns;
        rootStack.Children.Add(footer);

        card.Child = rootStack;
        outerHost.Child = card;
        Content = outerHost;
    }

    private TextBlock CreateSectionLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        return tb;
    }

    private Button CreateScopeButton(string label, ExportScope scope)
    {
        var btn = new Button
        {
            Content = label,
            Height = 34,
            FontSize = 12.5,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btn.Click += (_, _) =>
        {
            if (_isExporting) return;
            _scope = scope;
            RefreshScopeAndFormatUi();
        };
        return btn;
    }

    private Button CreateFormatButton(string title, ExportFormat format)
    {
        var btn = new Button
        {
            Content = title,
            Height = 38,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btn.Click += (_, _) =>
        {
            if (_isExporting) return;
            _format = format;
            RefreshScopeAndFormatUi();
        };
        return btn;
    }

    private void RefreshScopeAndFormatUi()
    {
        var activeStyle = (Style)Application.Current.FindResource("ActiveThemeOptionButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("ThemeOptionButtonStyle");

        _btnScopePage.Style = _scope == ExportScope.Page ? activeStyle : normalStyle;
        _btnScopeSection.Style = _scope == ExportScope.Section ? activeStyle : normalStyle;
        _btnScopeNotebook.Style = _scope == ExportScope.Notebook ? activeStyle : normalStyle;

        _btnFormatOneNote.Content = _scope == ExportScope.Notebook ? "OneNote (.onepkg)" : "OneNote (.one)";

        _btnFormatPdf.Style = _format == ExportFormat.Pdf ? activeStyle : normalStyle;
        _btnFormatSvg.Style = _format == ExportFormat.Svg ? activeStyle : normalStyle;
        _btnFormatNotes.Style = _format == ExportFormat.Notes ? activeStyle : normalStyle;
        _btnFormatOneNote.Style = _format == ExportFormat.OneNote ? activeStyle : normalStyle;

        _chkToc.Visibility = (_format == ExportFormat.Pdf && _scope != ExportScope.Page)
            ? Visibility.Visible
            : Visibility.Collapsed;

        _selectionContainer.Visibility = _scope == ExportScope.Page
            ? Visibility.Collapsed
            : Visibility.Visible;

        RebuildSelectionChecklist();
        UpdateExportButtonState();
    }

    private IEnumerable<Section> GetVisibleSectionsForScope()
    {
        if (_scope == ExportScope.Notebook)
        {
            return _notebook.Sections;
        }
        if (_scope == ExportScope.Section && _currentSection != null)
        {
            return [_currentSection];
        }
        return [];
    }

    private void RebuildSelectionChecklist()
    {
        _selectionList.Children.Clear();
        _sectionCheckBoxes.Clear();
        _pageCheckBoxes.Clear();

        if (_scope == ExportScope.Page) return;

        bool showSectionHeaders = _scope == ExportScope.Notebook;

        foreach (var sec in GetVisibleSectionsForScope())
        {
            if (showSectionHeaders)
            {
                var secRow = new DockPanel { Margin = new Thickness(0, 4, 0, 3) };
                var secChk = new CheckBox
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    IsThreeState = false,
                    Cursor = Cursors.Hand
                };
                var secContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                secContent.Children.Add(new Border
                {
                    Width = 4,
                    Height = 14,
                    CornerRadius = new CornerRadius(2),
                    Background = ParseBrush(sec.ColorHex, "#3B82F6"),
                    Margin = new Thickness(2, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var secTitle = new TextBlock
                {
                    Text = $"{sec.Name}  ({sec.Pages.Count})",
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                secTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
                secContent.Children.Add(secTitle);
                secChk.Content = secContent;

                var capturedSec = sec;
                secChk.Click += (_, _) =>
                {
                    if (_updatingCheckboxes) return;
                    bool isChecked = secChk.IsChecked == true;
                    _updatingCheckboxes = true;
                    try
                    {
                        foreach (var p in capturedSec.Pages)
                        {
                            _pageSelectedById[p.Id] = isChecked;
                            if (_pageCheckBoxes.TryGetValue(p.Id, out var pChk))
                            {
                                pChk.IsChecked = isChecked;
                            }
                        }
                    }
                    finally
                    {
                        _updatingCheckboxes = false;
                    }
                    UpdateExportButtonState();
                };

                _sectionCheckBoxes[sec.Id] = secChk;
                secRow.Children.Add(secChk);
                _selectionList.Children.Add(secRow);
            }

            foreach (var page in sec.Pages)
            {
                int baseIndent = showSectionHeaders ? 22 : 2;
                int subIndent = Math.Clamp(page.IndentLevel, 0, 2) * 16;

                var pageChk = new CheckBox
                {
                    Margin = new Thickness(baseIndent + subIndent, 2, 0, 2),
                    IsChecked = _pageSelectedById.GetValueOrDefault(page.Id, true),
                    Cursor = Cursors.Hand,
                    Content = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(page.Title) ? "Untitled page" : page.Title,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                ((TextBlock)pageChk.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

                var capturedSec = sec;
                var capturedPage = page;
                pageChk.Checked += (_, _) => OnPageCheckboxChanged(capturedSec, capturedPage, true);
                pageChk.Unchecked += (_, _) => OnPageCheckboxChanged(capturedSec, capturedPage, false);

                _pageCheckBoxes[page.Id] = pageChk;
                _selectionList.Children.Add(pageChk);
            }

            SyncSectionCheckBox(sec);
        }

        UpdateExportButtonState();
    }

    private void OnPageCheckboxChanged(Section sec, NotePage page, bool isChecked)
    {
        if (_updatingCheckboxes) return;
        _pageSelectedById[page.Id] = isChecked;
        SyncSectionCheckBox(sec);
        UpdateExportButtonState();
    }

    private void SyncSectionCheckBox(Section sec)
    {
        if (!_sectionCheckBoxes.TryGetValue(sec.Id, out var secChk)) return;
        int selected = sec.Pages.Count(p => _pageSelectedById.GetValueOrDefault(p.Id, true));

        _updatingCheckboxes = true;
        try
        {
            if (selected == 0) secChk.IsChecked = false;
            else if (selected == sec.Pages.Count) secChk.IsChecked = true;
            else secChk.IsChecked = null;
        }
        finally
        {
            _updatingCheckboxes = false;
        }
    }

    private void SetAllVisiblePagesSelected(bool selected)
    {
        if (_isExporting) return;
        _updatingCheckboxes = true;
        try
        {
            foreach (var sec in GetVisibleSectionsForScope())
            {
                foreach (var p in sec.Pages)
                {
                    _pageSelectedById[p.Id] = selected;
                    if (_pageCheckBoxes.TryGetValue(p.Id, out var pChk))
                    {
                        pChk.IsChecked = selected;
                    }
                }
                if (_sectionCheckBoxes.TryGetValue(sec.Id, out var sChk))
                {
                    sChk.IsChecked = selected;
                }
            }
        }
        finally
        {
            _updatingCheckboxes = false;
        }
        UpdateExportButtonState();
    }

    private void UpdateExportButtonState()
    {
        if (_scope == ExportScope.Page)
        {
            _btnExport.IsEnabled = !_isExporting && _currentPage != null;
            _btnExport.Content = _format switch
            {
                ExportFormat.Pdf => "Export PDF...",
                ExportFormat.Svg => "Export SVG...",
                ExportFormat.OneNote => "Export .one...",
                _ => "Export .notes..."
            };
            return;
        }

        int total = 0;
        int selected = 0;
        foreach (var sec in GetVisibleSectionsForScope())
        {
            total += sec.Pages.Count;
            selected += sec.Pages.Count(p => _pageSelectedById.GetValueOrDefault(p.Id, true));
        }

        _txtSelectionCount.Text = $"{selected} of {total} page(s) selected";
        _btnExport.IsEnabled = !_isExporting && selected > 0;
        _btnExport.Content = _format switch
        {
            ExportFormat.Pdf => "Export PDF...",
            ExportFormat.Svg => "Export SVG...",
            ExportFormat.OneNote => _scope == ExportScope.Notebook ? "Export .onepkg..." : "Export .one...",
            _ => "Export .notes..."
        };
    }

    private ExportRequest BuildExportRequest()
    {
        if (_scope == ExportScope.Page && _currentSection != null && _currentPage != null)
        {
            return new ExportRequest
            {
                Title = _currentPage.Title,
                AccentColorHex = _currentSection.ColorHex,
                Scope = ExportScope.Page,
                Format = _format,
                IncludeTableOfContents = false,
                Sections =
                [
                    new ExportSectionSpec
                    {
                        Section = _currentSection,
                        Pages = [_currentPage]
                    }
                ]
            };
        }

        var selectedSections = new List<ExportSectionSpec>();
        foreach (var sec in GetVisibleSectionsForScope())
        {
            var pages = sec.Pages.Where(p => _pageSelectedById.GetValueOrDefault(p.Id, true)).ToList();
            if (pages.Count > 0)
            {
                selectedSections.Add(new ExportSectionSpec { Section = sec, Pages = pages });
            }
        }

        string title = _scope == ExportScope.Section && _currentSection != null
            ? _currentSection.Name
            : _notebook.Name;
        string accent = _scope == ExportScope.Section && _currentSection != null
            ? _currentSection.ColorHex
            : _notebook.ColorHex;

        return new ExportRequest
        {
            Title = title,
            AccentColorHex = accent,
            Scope = _scope,
            Format = _format,
            IncludeTableOfContents = _includeToc,
            Sections = selectedSections
        };
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        var request = BuildExportRequest();
        if (request.TotalSelectedPages == 0)
        {
            AppDialog.ShowWarning(this, "Export Notes", "Please select at least one page to export.");
            return;
        }

        bool isOneNoteNotebookPkg = _format == ExportFormat.OneNote && _scope == ExportScope.Notebook;
        string ext = _format switch
        {
            ExportFormat.Pdf => ".pdf",
            ExportFormat.Svg => ".svg",
            ExportFormat.OneNote => isOneNoteNotebookPkg ? ".onepkg" : ".one",
            _ => ".notes"
        };
        string filter = _format switch
        {
            ExportFormat.Pdf => "PDF Document (*.pdf)|*.pdf",
            ExportFormat.Svg => "Scalable Vector Graphics (*.svg)|*.svg",
            ExportFormat.OneNote => isOneNoteNotebookPkg
                ? "OneNote Notebook Package (*.onepkg)|*.onepkg"
                : "OneNote Section (*.one)|*.one",
            _ => "BetterNotes Notebook (*.notes)|*.notes"
        };
        string safeBaseName = MakeSafeFileName(request.Title);

        var saveDlg = new SaveFileDialog
        {
            Title = _format switch
            {
                ExportFormat.Pdf => "Export as PDF",
                ExportFormat.Svg => "Export as SVG",
                ExportFormat.OneNote => isOneNoteNotebookPkg
                    ? "Export as OneNote Notebook Package (.onepkg)"
                    : "Export as OneNote Section (.one)",
                _ => "Export as BetterNotes (.notes)"
            },
            Filter = filter,
            DefaultExt = ext,
            FileName = $"{safeBaseName}{ext}",
            InitialDirectory = Directory.Exists(_repository.DefaultNotebooksFolder) ? _repository.DefaultNotebooksFolder : null
        };

        if (saveDlg.ShowDialog(this) != true)
        {
            return;
        }

        string outputPath = saveDlg.FileName;
        if (request.Format == ExportFormat.Notes && _repository.IsMountedNotebookFile(outputPath))
        {
            AppDialog.ShowWarning(
                this,
                "Cannot Overwrite Open Notebook",
                "That file is currently open as a notebook in BetterNotes. Please choose a different filename or folder for your export.");
            return;
        }

        _isExporting = true;
        _btnExport.IsEnabled = false;
        _btnCancel.IsEnabled = false;
        _progressPanel.Visibility = Visibility.Visible;
        _progressBar.Value = 0;
        _txtProgressStatus.Text = "Preparing export...";

        var progress = new Progress<(int Current, int Total, string Status)>(p =>
        {
            _progressBar.Maximum = Math.Max(1, p.Total);
            _progressBar.Value = Math.Clamp(p.Current, 0, Math.Max(1, p.Total));
            _txtProgressStatus.Text = p.Status;
        });

        try
        {
            int exportedNotePages = request.TotalSelectedPages;
            int exportedPdfPages = 0;
            await Task.Run(() =>
            {
                if (request.Format == ExportFormat.Notes)
                {
                    _repository.ExportToNotesFile(request, outputPath, progress);
                }
                else if (request.Format == ExportFormat.Svg)
                {
                    var svgExporter = new SvgExportService();
                    (exportedNotePages, exportedPdfPages) = svgExporter.ExportToSvg(_repository, request, outputPath, progress);
                }
                else if (request.Format == ExportFormat.OneNote)
                {
                    var oneExporter = new OneNoteExportService();
                    exportedNotePages = oneExporter.ExportToOneNote(_repository, request, outputPath, progress);
                }
                else
                {
                    var exporter = new PdfExportService();
                    (exportedNotePages, exportedPdfPages) = exporter.ExportToPdf(_repository, request, outputPath, progress);
                }
            });

            _isExporting = false;
            int skippedEmpty = request.TotalSelectedPages - exportedNotePages;
            string skippedNote = skippedEmpty > 0 ? $" ({skippedEmpty} empty page(s) skipped)" : string.Empty;
            string summary = request.Format switch
            {
                ExportFormat.Pdf => $"Exported {exportedNotePages} note page(s){skippedNote} into a {exportedPdfPages}-page PDF:\n\n{outputPath}",
                ExportFormat.Svg => $"Exported {exportedNotePages} page(s) to SVG:\n\n{outputPath}",
                ExportFormat.OneNote => $"Exported {exportedNotePages} note page(s) to OneNote section:\n\n{outputPath}",
                _ => $"Exported {request.TotalSelectedPages} note page(s) to:\n\n{outputPath}"
            };

            AppDialog.ShowInfo(this, "Export Complete", summary);

            // Open Explorer with the newly exported file selected for convenience
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{outputPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch { }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _isExporting = false;
            _btnExport.IsEnabled = true;
            _btnCancel.IsEnabled = true;
            _progressPanel.Visibility = Visibility.Collapsed;
            AppDialog.ShowError(this, "Export Failed", $"Could not export file:\n{ex.Message}");
        }
    }

    private static string MakeSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string((name ?? string.Empty).Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "BetterNotesExport" : cleaned;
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

    private static void ApplyPrimaryButtonTemplate(Button btn)
    {
        var normalBg = new SolidColorBrush(Color.FromRgb(124, 58, 237));
        var hoverBg = new SolidColorBrush(Color.FromRgb(139, 92, 246));
        var pressedBg = new SolidColorBrush(Color.FromRgb(109, 40, 217));
        var disabledBg = new SolidColorBrush(Color.FromRgb(75, 75, 85));

        var template = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border), "bd");
        bdFactory.SetValue(Border.BackgroundProperty, normalBg);
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bdFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        template.VisualTree = bdFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bd"));
        template.Triggers.Add(hoverTrigger);

        var pressedTrigger = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressedBg, "bd"));
        template.Triggers.Add(pressedTrigger);

        var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(Border.BackgroundProperty, disabledBg, "bd"));
        disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.55, "bd"));
        template.Triggers.Add(disabledTrigger);

        btn.Template = template;
    }
}
