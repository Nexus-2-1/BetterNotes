using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;

namespace BetterNotes.App.Controls;

public enum ImportNotesMode
{
    ImportPagesIntoSection,
    ImportSectionsIntoNotebook,
    OpenAsStandaloneNotebook
}

/// <summary>
/// Modern, opaque theme-matched dialog asking where to import an exported .notes file
/// (Page -> Notebook & Section, Section -> Notebook or Section, Notebook -> Open or Import into Notebook).
/// </summary>
public sealed class ImportNotesDialog : Window
{
    private readonly NotesFileInfo _fileInfo;
    private readonly IReadOnlyList<Notebook> _notebooks;

    public ImportNotesMode SelectedMode { get; private set; }
    public Notebook? SelectedNotebook { get; private set; }
    public Section? SelectedSection { get; private set; }

    private Button? _btnModePrimary;
    private Button? _btnModeSecondary;
    private Border _targetListFrame = null!;
    private StackPanel _targetListPanel = null!;
    private TextBlock _txtTargetHint = null!;
    private Button _btnImport = null!;

    public ImportNotesDialog(
        Window? owner,
        NotesFileInfo fileInfo,
        IReadOnlyList<Notebook> notebooks,
        Notebook? currentNotebook,
        Section? currentSection)
    {
        Owner = owner;
        _fileInfo = fileInfo;
        _notebooks = notebooks;
        SelectedNotebook = currentNotebook ?? notebooks.FirstOrDefault();
        SelectedSection = currentSection ?? SelectedNotebook?.Sections.FirstOrDefault();

        SelectedMode = fileInfo.ExportScope switch
        {
            ExportScope.Page => ImportNotesMode.ImportPagesIntoSection,
            ExportScope.Section => ImportNotesMode.ImportSectionsIntoNotebook,
            _ => ImportNotesMode.OpenAsStandaloneNotebook
        };

        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        BuildUi();
        RefreshModeUi();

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

    private void BuildUi()
    {
        var outerHost = new Border { Padding = new Thickness(18), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 460,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.44
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var rootStack = new StackPanel();

        // Header (drag window from header only)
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
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnX.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var titleStack = new StackPanel();
        string headerTitle = _fileInfo.ExportScope switch
        {
            ExportScope.Page => "Import Page",
            ExportScope.Section => "Import Section",
            _ => "Import Notebook"
        };

        var titleTxt = new TextBlock
        {
            Text = headerTitle,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        titleStack.Children.Add(titleTxt);

        int pageCount = _fileInfo.PreviewNotebook.Sections.Sum(s => s.Pages.Count);
        int secCount = _fileInfo.PreviewNotebook.Sections.Count;
        string summaryLine = _fileInfo.ExportScope switch
        {
            ExportScope.Page => $"\"{_fileInfo.PreviewNotebook.Sections.FirstOrDefault()?.Pages.FirstOrDefault()?.Title ?? _fileInfo.PreviewNotebook.Name}\"",
            ExportScope.Section => $"\"{_fileInfo.PreviewNotebook.Sections.FirstOrDefault()?.Name ?? _fileInfo.PreviewNotebook.Name}\"  •  {pageCount} {(pageCount == 1 ? "page" : "pages")}",
            _ => $"\"{_fileInfo.PreviewNotebook.Name}\"  •  {secCount} {(secCount == 1 ? "section" : "sections")}, {pageCount} {(pageCount == 1 ? "page" : "pages")}"
        };

        var subTxt = new TextBlock
        {
            Text = summaryLine,
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        titleStack.Children.Add(subTxt);

        header.Children.Add(titleStack);
        rootStack.Children.Add(header);

        var body = new StackPanel { Margin = new Thickness(22, 0, 22, 16) };

        // Optional mode switch buttons for Section and Notebook scopes
        if (_fileInfo.ExportScope == ExportScope.Section)
        {
            var modeGrid = CreateTwoButtonGrid(
                "Add as New Section", ImportNotesMode.ImportSectionsIntoNotebook,
                "Add Pages to Section", ImportNotesMode.ImportPagesIntoSection);
            body.Children.Add(modeGrid);
        }
        else if (_fileInfo.ExportScope == ExportScope.Notebook)
        {
            var modeGrid = CreateTwoButtonGrid(
                "Open as Notebook", ImportNotesMode.OpenAsStandaloneNotebook,
                "Import into Notebook", ImportNotesMode.ImportSectionsIntoNotebook);
            body.Children.Add(modeGrid);
        }

        _txtTargetHint = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 2, 0, 8)
        };
        _txtTargetHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        body.Children.Add(_txtTargetHint);

        _targetListPanel = new StackPanel { Margin = new Thickness(4) };
        _targetListFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            MaxHeight = 250,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _targetListPanel
            }
        };
        _targetListFrame.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        _targetListFrame.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        body.Children.Add(_targetListFrame);

        rootStack.Children.Add(body);

        // Divider + Footer
        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        rootStack.Children.Add(divider);

        var footer = new Border
        {
            Padding = new Thickness(20, 13, 20, 13),
            CornerRadius = new CornerRadius(0, 0, 12, 12)
        };
        footer.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnCancel = new Button
        {
            Content = "Cancel",
            MinWidth = 84,
            Height = 34,
            Margin = new Thickness(0, 0, 10, 0),
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsCancel = true
        };
        btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

        _btnImport = new Button
        {
            Content = "Import",
            MinWidth = 112,
            Height = 34,
            Padding = new Thickness(16, 0, 16, 0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            IsDefault = true
        };
        ApplyPrimaryButtonTemplate(_btnImport);
        _btnImport.Click += (_, _) =>
        {
            DialogResult = true;
            Close();
        };

        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(_btnImport);
        footer.Child = btnRow;
        rootStack.Children.Add(footer);

        card.Child = rootStack;
        outerHost.Child = card;
        Content = outerHost;
    }

    private Grid CreateTwoButtonGrid(string leftText, ImportNotesMode leftMode, string rightText, ImportNotesMode rightMode)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _btnModePrimary = new Button
        {
            Content = leftText,
            Height = 34,
            FontSize = 12.5,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Tag = leftMode
        };
        _btnModePrimary.Click += (_, _) =>
        {
            SelectedMode = leftMode;
            RefreshModeUi();
        };

        _btnModeSecondary = new Button
        {
            Content = rightText,
            Height = 34,
            FontSize = 12.5,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Tag = rightMode
        };
        _btnModeSecondary.Click += (_, _) =>
        {
            SelectedMode = rightMode;
            RefreshModeUi();
        };

        Grid.SetColumn(_btnModePrimary, 0);
        Grid.SetColumn(_btnModeSecondary, 2);
        grid.Children.Add(_btnModePrimary);
        grid.Children.Add(_btnModeSecondary);
        return grid;
    }

    private void RefreshModeUi()
    {
        var activeStyle = (Style)Application.Current.FindResource("ActiveThemeOptionButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("ThemeOptionButtonStyle");

        if (_btnModePrimary?.Tag is ImportNotesMode m1)
        {
            _btnModePrimary.Style = SelectedMode == m1 ? activeStyle : normalStyle;
        }
        if (_btnModeSecondary?.Tag is ImportNotesMode m2)
        {
            _btnModeSecondary.Style = SelectedMode == m2 ? activeStyle : normalStyle;
        }

        _targetListPanel.Children.Clear();

        if (SelectedMode == ImportNotesMode.OpenAsStandaloneNotebook)
        {
            bool isOneNote = _fileInfo.FilePath.EndsWith(".one", StringComparison.OrdinalIgnoreCase) ||
                             _fileInfo.FilePath.EndsWith(".onepkg", StringComparison.OrdinalIgnoreCase);
            _txtTargetHint.Text = isOneNote
                ? "Next, choose where to save the imported .notes notebook and open it in your sidebar."
                : "This notebook will be opened directly in your Notebooks sidebar.";
            _targetListFrame.Visibility = Visibility.Collapsed;
            _btnImport.Content = isOneNote ? "Continue..." : "Open Notebook";
            _btnImport.IsEnabled = true;
            return;
        }

        _targetListFrame.Visibility = Visibility.Visible;

        if (SelectedMode == ImportNotesMode.ImportSectionsIntoNotebook)
        {
            _txtTargetHint.Text = "Choose destination notebook:";
            _btnImport.Content = _fileInfo.ExportScope == ExportScope.Section ? "Import Section" : "Import Sections";
            BuildNotebookPickerRows();
            _btnImport.IsEnabled = SelectedNotebook != null;
            return;
        }

        // ImportPagesIntoSection
        _txtTargetHint.Text = "Choose destination notebook and section:";
        _btnImport.Content = _fileInfo.ExportScope == ExportScope.Page ? "Import Page" : "Import Pages";
        BuildNotebookAndSectionPickerRows();
        _btnImport.IsEnabled = SelectedSection != null;
    }

    private void BuildNotebookPickerRows()
    {
        var activeBrush = (Brush)Application.Current.FindResource("BgActiveDark");
        var hoverBrush = (Brush)Application.Current.FindResource("BgHoverDark");
        var accentBrush = (Brush)Application.Current.FindResource("OneNotePurple");
        var primaryText = (Brush)Application.Current.FindResource("TextPrimaryDark");

        foreach (var nb in _notebooks)
        {
            bool isSel = SelectedNotebook?.Id == nb.Id;
            var row = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(2),
                Background = isSel ? activeBrush : Brushes.Transparent,
                BorderBrush = isSel ? accentBrush : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Border
            {
                Width = 12,
                Height = 14,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush(nb.ColorHex, "#3B82F6"),
                Margin = new Thickness(0, 0, 9, 0)
            });
            sp.Children.Add(new TextBlock
            {
                Text = nb.Name,
                Foreground = primaryText,
                FontSize = 13,
                FontWeight = isSel ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Child = sp;

            var capturedNb = nb;
            row.MouseEnter += (_, _) => { if (SelectedNotebook?.Id != capturedNb.Id) row.Background = hoverBrush; };
            row.MouseLeave += (_, _) => { row.Background = SelectedNotebook?.Id == capturedNb.Id ? activeBrush : Brushes.Transparent; };
            row.MouseLeftButtonDown += (_, e) =>
            {
                SelectedNotebook = capturedNb;
                SelectedSection = capturedNb.Sections.FirstOrDefault();
                e.Handled = true;
                RefreshModeUi();
            };

            _targetListPanel.Children.Add(row);
        }
    }

    private void BuildNotebookAndSectionPickerRows()
    {
        var activeBrush = (Brush)Application.Current.FindResource("BgActiveDark");
        var hoverBrush = (Brush)Application.Current.FindResource("BgHoverDark");
        var accentBrush = (Brush)Application.Current.FindResource("OneNotePurple");
        var primaryText = (Brush)Application.Current.FindResource("TextPrimaryDark");
        var mutedText = (Brush)Application.Current.FindResource("TextMutedDark");

        foreach (var nb in _notebooks)
        {
            // Notebook group header
            var nbHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 7, 8, 3)
            };
            nbHeader.Children.Add(new Border
            {
                Width = 11,
                Height = 13,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush(nb.ColorHex, "#3B82F6"),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            nbHeader.Children.Add(new TextBlock
            {
                Text = nb.Name,
                Foreground = mutedText,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            _targetListPanel.Children.Add(nbHeader);

            foreach (var sec in nb.Sections)
            {
                bool isSel = SelectedSection?.Id == sec.Id;
                var row = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(24, 6, 10, 6),
                    Margin = new Thickness(2, 1, 2, 1),
                    Background = isSel ? activeBrush : Brushes.Transparent,
                    BorderBrush = isSel ? accentBrush : Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand
                };

                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new Border
                {
                    Width = 4,
                    Height = 14,
                    CornerRadius = new CornerRadius(2),
                    Background = ParseBrush(sec.ColorHex, "#0EA5E9"),
                    Margin = new Thickness(0, 0, 9, 0)
                });
                sp.Children.Add(new TextBlock
                {
                    Text = sec.Name,
                    Foreground = primaryText,
                    FontSize = 12.5,
                    FontWeight = isSel ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Child = sp;

                var capturedNb = nb;
                var capturedSec = sec;
                row.MouseEnter += (_, _) => { if (SelectedSection?.Id != capturedSec.Id) row.Background = hoverBrush; };
                row.MouseLeave += (_, _) => { row.Background = SelectedSection?.Id == capturedSec.Id ? activeBrush : Brushes.Transparent; };
                row.MouseLeftButtonDown += (_, e) =>
                {
                    SelectedNotebook = capturedNb;
                    SelectedSection = capturedSec;
                    e.Handled = true;
                    RefreshModeUi();
                };

                _targetListPanel.Children.Add(row);
            }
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

    private static void ApplyPrimaryButtonTemplate(Button btn)
    {
        var normalBg = new SolidColorBrush(Color.FromRgb(124, 58, 237));
        var hoverBg = new SolidColorBrush(Color.FromRgb(139, 92, 246));
        var pressedBg = new SolidColorBrush(Color.FromRgb(109, 40, 217));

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

        btn.Template = template;
    }
}
