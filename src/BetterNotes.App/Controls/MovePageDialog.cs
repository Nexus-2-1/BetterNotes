using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Theme-matched dialog allowing the user to pick a destination Notebook & Section when moving a page.
/// </summary>
public sealed class MovePageDialog : Window
{
    public Notebook? SelectedNotebook { get; private set; }
    public Section? SelectedSection { get; private set; }

    private readonly List<(Border Row, Notebook Nb, Section Sec)> _rows = [];
    private readonly Button _btnMove;

    public MovePageDialog(
        IReadOnlyList<Notebook> notebooks,
        string pageTitle,
        string currentSectionId)
    {
        Title = "Move Page";
        Width = 380;
        Height = 460;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgCardDark");
        SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleTxt = new TextBlock
        {
            Text = $"Move \"{pageTitle}\"",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        header.Children.Add(titleTxt);

        var subTxt = new TextBlock
        {
            Text = "Select the destination notebook and section:",
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        header.Children.Add(subTxt);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Notebooks & Sections scrollable tree
        var treeStack = new StackPanel { Margin = new Thickness(4) };
        var listFrame = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = treeStack
            }
        };
        listFrame.SetResourceReference(Border.BackgroundProperty, "BgDarkest");
        listFrame.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        Grid.SetRow(listFrame, 1);
        root.Children.Add(listFrame);

        var activeBrush = (Brush)Application.Current.FindResource("BgActiveDark");
        var hoverBrush = (Brush)Application.Current.FindResource("BgHoverDark");
        var accentBrush = (Brush)Application.Current.FindResource("OneNotePurple");
        var primaryText = (Brush)Application.Current.FindResource("TextPrimaryDark");
        var mutedText = (Brush)Application.Current.FindResource("TextMutedDark");

        void SelectRow(Notebook nb, Section sec)
        {
            SelectedNotebook = nb;
            SelectedSection = sec;
            _btnMove!.IsEnabled = sec.Id != currentSectionId;

            foreach (var (r, _, s) in _rows)
            {
                bool isSel = s.Id == sec.Id;
                r.Background = isSel ? activeBrush : Brushes.Transparent;
                r.BorderBrush = isSel ? accentBrush : Brushes.Transparent;
            }
        }

        // Footer buttons
        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Width = 82,
            Height = 30,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
        _btnMove = new Button
        {
            Content = "Move Here",
            Width = 98,
            Height = 30,
            IsDefault = true,
            IsEnabled = false,
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        _btnMove.Click += (_, _) =>
        {
            if (SelectedSection != null && SelectedSection.Id != currentSectionId)
            {
                DialogResult = true;
                Close();
            }
        };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(_btnMove);
        Grid.SetRow(btnRow, 2);
        root.Children.Add(btnRow);

        foreach (var nb in notebooks)
        {
            // Notebook header row
            var nbPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 8, 8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            nbPanel.Children.Add(new Border
            {
                Width = 12,
                Height = 14,
                CornerRadius = new CornerRadius(2),
                Background = ParseBrush(nb.ColorHex, "#3B82F6"),
                Margin = new Thickness(0, 0, 8, 0)
            });
            nbPanel.Children.Add(new TextBlock
            {
                Text = nb.Name,
                Foreground = primaryText,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5
            });
            treeStack.Children.Add(nbPanel);

            foreach (var sec in nb.Sections)
            {
                bool isCurrent = sec.Id == currentSectionId;
                var secBorder = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(24, 6, 10, 6),
                    Margin = new Thickness(4, 1, 4, 1),
                    Background = Brushes.Transparent,
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    Cursor = isCurrent ? Cursors.Arrow : Cursors.Hand,
                    Opacity = isCurrent ? 0.55 : 1.0
                };

                var secDock = new DockPanel();
                if (isCurrent)
                {
                    var curTag = new TextBlock
                    {
                        Text = "(current)",
                        Foreground = mutedText,
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    DockPanel.SetDock(curTag, Dock.Right);
                    secDock.Children.Add(curTag);
                }

                var secLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                secLeft.Children.Add(new Border
                {
                    Width = 4,
                    Height = 14,
                    CornerRadius = new CornerRadius(2),
                    Background = ParseBrush(sec.ColorHex, "#0EA5E9"),
                    Margin = new Thickness(0, 0, 9, 0)
                });
                secLeft.Children.Add(new TextBlock
                {
                    Text = sec.Name,
                    Foreground = primaryText,
                    FontSize = 12.5
                });
                secDock.Children.Add(secLeft);
                secBorder.Child = secDock;

                var capturedNb = nb;
                var capturedSec = sec;
                if (!isCurrent)
                {
                    secBorder.MouseEnter += (_, _) =>
                    {
                        if (SelectedSection?.Id != capturedSec.Id) secBorder.Background = hoverBrush;
                    };
                    secBorder.MouseLeave += (_, _) =>
                    {
                        if (SelectedSection?.Id != capturedSec.Id) secBorder.Background = Brushes.Transparent;
                    };
                    secBorder.MouseLeftButtonDown += (_, e) =>
                    {
                        SelectRow(capturedNb, capturedSec);
                        if (e.ClickCount >= 2)
                        {
                            DialogResult = true;
                            Close();
                        }
                    };
                }

                _rows.Add((secBorder, nb, sec));
                treeStack.Children.Add(secBorder);
            }
        }

        Content = root;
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
}
