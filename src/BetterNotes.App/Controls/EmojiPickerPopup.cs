using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace BetterNotes.App.Controls;

/// <summary>
/// Sleek dark categorized searchable Emoji Picker popup for inserting emojis
/// directly into text notes or onto the canvas.
/// </summary>
public static class EmojiPickerPopup
{
    private static readonly (string Category, (string Emoji, string Keywords)[] Items)[] Categories =
    [
        ("Smileys", [
            ("😀", "smile happy grin"), ("😊", "blush smile"), ("😂", "laugh lol joy"), ("🤔", "think hmm"),
            ("😎", "cool sunglasses"), ("🥳", "party celebrate"), ("🤯", "mind blown"), ("😅", "sweat nervous"),
            ("😴", "sleep tired"), ("🙌", "hands yay"), ("👍", "thumbs up ok yes"), ("👎", "thumbs down no"),
            ("👏", "clap applause"), ("💪", "strong muscle"), ("🙏", "please thanks"), ("❤️", "heart love")
        ]),
        ("Study & Work", [
            ("📝", "memo note write"), ("📚", "books study"), ("📖", "book read"), ("✏️", "pencil edit"),
            ("📌", "pin important"), ("📎", "paperclip attach"), ("💡", "idea bulb tip"), ("🎯", "target goal"),
            ("📅", "calendar date"), ("⏰", "alarm clock time"), ("📊", "chart graph"), ("📈", "up trend"),
            ("📉", "down trend"), ("💻", "laptop code"), ("🔬", "microscope science"), ("🧮", "abacus math")
        ]),
        ("Status & Arrows", [
            ("✅", "check done ok"), ("❌", "cross wrong no"), ("⚠️", "warning alert"), ("❗", "exclamation important"),
            ("❓", "question help"), ("⭐", "star favorite"), ("🔥", "fire hot"), ("⚡", "lightning fast"),
            ("➡️", "right arrow"), ("⬅️", "left arrow"), ("⬆️", "up arrow"), ("⬇️", "down arrow"),
            ("🔄", "refresh cycle"), ("🔴", "red circle"), ("🟡", "yellow circle"), ("🟢", "green circle"),
            ("🔵", "blue circle"), ("🟣", "purple circle"), ("🏁", "flag finish"), ("🎉", "tada celebrate")
        ]),
        ("Symbols & Nature", [
            ("∑", "sum math"), ("∫", "integral"), ("π", "pi"), ("∞", "infinity"),
            ("≈", "approx"), ("≠", "not equal"), ("≤", "less equal"), ("≥", "greater equal"),
            ("±", "plus minus"), ("°", "degree"), ("☀️", "sun"), ("🌙", "moon"),
            ("☕", "coffee"), ("🚀", "rocket launch"), ("🏆", "trophy win"), ("🔑", "key")
        ])
    ];

    public static Border Build(Action<string> onSelectEmoji)
    {
        var root = new Border
        {
            Width = 310,
            Background = new SolidColorBrush(Color.FromRgb(34, 34, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10)
        };

        var stack = new StackPanel();
        var searchBox = new TextBox
        {
            FontSize = 12.5,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 8),
            Background = new SolidColorBrush(Color.FromRgb(44, 44, 50)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(74, 74, 84)),
            BorderThickness = new Thickness(1)
        };
        var searchPlaceholder = new TextBlock
        {
            Text = "Search emojis...",
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
            FontSize = 12,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 8)
        };
        var searchGrid = new Grid();
        searchGrid.Children.Add(searchBox);
        searchGrid.Children.Add(searchPlaceholder);
        stack.Children.Add(searchGrid);

        var listStack = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 250,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = listStack
        };
        stack.Children.Add(scroll);

        var btnStyle = (Style)Application.Current.FindResource("PopupOptionButtonStyle");
        var emojiFont = new FontFamily("Segoe UI Emoji, Segoe UI Symbol");

        void Populate(string query)
        {
            listStack.Children.Clear();
            string q = query.Trim();
            foreach (var (cat, items) in Categories)
            {
                var matching = string.IsNullOrEmpty(q)
                    ? items
                    : items.Where(i => i.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Emoji.Contains(q)).ToArray();

                if (matching.Length == 0) continue;

                listStack.Children.Add(new TextBlock
                {
                    Text = cat,
                    Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(2, 4, 2, 4)
                });

                var grid = new UniformGrid { Columns = 8, Margin = new Thickness(0, 0, 0, 4) };
                foreach (var (emoji, keywords) in matching)
                {
                    string cap = emoji;
                    var btn = new Button
                    {
                        Content = emoji,
                        FontFamily = emojiFont,
                        FontSize = 17,
                        Style = btnStyle,
                        Width = 34,
                        Height = 32,
                        Padding = new Thickness(0),
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        ToolTip = keywords,
                        Focusable = false
                    };
                    btn.Click += (_, _) => onSelectEmoji(cap);
                    grid.Children.Add(btn);
                }
                listStack.Children.Add(grid);
            }
        }

        searchBox.TextChanged += (_, _) =>
        {
            searchPlaceholder.Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            Populate(searchBox.Text);
        };

        Populate(string.Empty);
        root.Child = stack;
        return root;
    }
}
