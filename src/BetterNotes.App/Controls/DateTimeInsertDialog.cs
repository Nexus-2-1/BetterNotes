using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BetterNotes.App.Services;

namespace BetterNotes.App.Controls;

/// <summary>
/// Structured Date/Time format picker dialog with category tabs (Date & Time, Date Only, Time Only, Single Part),
/// theme-matched dropdown, live-ticking preview, and Live Auto-Update toggle.
/// Used both when inserting a new stamp and when changing the format of an existing stamp.
/// </summary>
public sealed class DateTimeInsertDialog : Window
{
    private enum FormatCategory
    {
        DateAndTime,
        DateOnly,
        TimeOnly,
        SinglePart
    }

    private static readonly Dictionary<FormatCategory, (string Label, string Format)[]> FormatsByCategory = new()
    {
        [FormatCategory.DateAndTime] =
        [
            ("Short Date & Time", "g"),
            ("Date & Time (with seconds)", "G"),
            ("Long Date & Time", "f"),
            ("ISO 8601 (yyyy-MM-dd HH:mm)", "yyyy-MM-dd HH:mm"),
            ("ISO 8601 (with seconds)", "yyyy-MM-dd HH:mm:ss")
        ],
        [FormatCategory.DateOnly] =
        [
            ("Short Date", "d"),
            ("Long Date", "D"),
            ("ISO Date (yyyy-MM-dd)", "yyyy-MM-dd"),
            ("Day & Month", "M"),
            ("Year & Month", "Y")
        ],
        [FormatCategory.TimeOnly] =
        [
            ("Time (HH:mm)", "t"),
            ("Time with seconds (HH:mm:ss)", "T"),
            ("24-Hour (HH:mm)", "HH:mm"),
            ("24-Hour with seconds", "HH:mm:ss"),
            ("12-Hour (hh:mm tt)", "hh:mm tt")
        ],
        [FormatCategory.SinglePart] =
        [
            ("Year (yyyy)", "yyyy"),
            ("Month (MMMM)", "MMMM"),
            ("Weekday (dddd)", "dddd"),
            ("Day of Month (dd)", "dd"),
            ("Hours only (HH)", "HH"),
            ("Minutes only (mm)", "mm"),
            ("Seconds only (ss)", "ss")
        ]
    };

    public bool Confirmed { get; private set; }
    public string SelectedFormat { get; private set; }
    public bool AutoUpdateLive { get; private set; }

    private FormatCategory _category;
    private readonly List<(Button Btn, FormatCategory Cat)> _categoryButtons = [];
    private readonly ComboBox _formatCombo;
    private readonly TextBlock _previewTxt;
    private readonly DispatcherTimer _previewTimer;

    public DateTimeInsertDialog(
        Window owner,
        string? initialFormat = null,
        bool initialAutoUpdateLive = false,
        bool isEditingExisting = false)
    {
        Owner = owner;
        SelectedFormat = string.IsNullOrWhiteSpace(initialFormat) ? "g" : initialFormat;
        AutoUpdateLive = initialAutoUpdateLive;
        _category = DetectCategory(SelectedFormat);

        Title = isEditingExisting ? "Change Date / Time Format" : "Insert Date / Time";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "BgCardDark");
        SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var root = new StackPanel { Margin = new Thickness(20) };

        var titleTxt = new TextBlock
        {
            Text = isEditingExisting ? "Change Date / Time Format" : "Insert Date / Time",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        root.Children.Add(titleTxt);

        var subTxt = new TextBlock
        {
            Text = "Choose a category and format:",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 12)
        };
        subTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        root.Children.Add(subTxt);

        // Structured Category Tabs
        var catGrid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 4,
            Margin = new Thickness(0, 0, 0, 12)
        };
        foreach (var (cat, label) in new (FormatCategory, string)[]
        {
            (FormatCategory.DateAndTime, "Date & Time"),
            (FormatCategory.DateOnly, "Date Only"),
            (FormatCategory.TimeOnly, "Time Only"),
            (FormatCategory.SinglePart, "Part Only")
        })
        {
            var captured = cat;
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(6, 7, 6, 7),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11.5,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            btn.Click += (_, _) =>
            {
                _category = captured;
                RefreshCategoryButtons();
                PopulateFormatsForCategory(selectFormat: null);
            };
            _categoryButtons.Add((btn, cat));
            catGrid.Children.Add(btn);
        }
        root.Children.Add(catGrid);

        // Format Dropdown (theme-matched!)
        var fmtLbl = new TextBlock
        {
            Text = "Format",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        };
        fmtLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        root.Children.Add(fmtLbl);

        _formatCombo = new ComboBox
        {
            Height = 36,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 12),
            Style = (Style)Application.Current.FindResource("DarkComboBoxStyle")
        };
        _formatCombo.SelectionChanged += (_, _) =>
        {
            if (_formatCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string fmt)
            {
                SelectedFormat = fmt;
                UpdatePreview();
            }
        };
        root.Children.Add(_formatCombo);

        // Live preview box
        var previewBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };
        previewBorder.SetResourceReference(Border.BackgroundProperty, "BgInputDark");
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        _previewTxt = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _previewTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        previewBorder.Child = _previewTxt;
        root.Children.Add(previewBorder);

        var chkLive = new CheckBox
        {
            Content = "Update live automatically",
            IsChecked = AutoUpdateLive,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 16)
        };
        chkLive.SetResourceReference(CheckBox.ForegroundProperty, "TextPrimaryDark");
        root.Children.Add(chkLive);

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnCancel = new Button
        {
            Content = "Cancel",
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) => Close();

        var btnInsert = new Button
        {
            Content = isEditingExisting ? "Apply" : "Insert",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(18, 7, 18, 7),
            IsDefault = true
        };
        btnInsert.Click += (_, _) =>
        {
            AutoUpdateLive = chkLive.IsChecked == true;
            Confirmed = true;
            Close();
        };

        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnInsert);
        root.Children.Add(btnRow);

        Content = root;
        RefreshCategoryButtons();
        PopulateFormatsForCategory(SelectedFormat);
        AppLocalization.TranslateVisualTree(this);

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _previewTimer.Tick += (_, _) => UpdatePreview();
        _previewTimer.Start();
        Closed += (_, _) => _previewTimer.Stop();
    }

    private static FormatCategory DetectCategory(string fmt)
    {
        foreach (var kv in FormatsByCategory)
        {
            if (kv.Value.Any(item => string.Equals(item.Format, fmt, StringComparison.Ordinal)))
            {
                return kv.Key;
            }
        }
        return FormatCategory.DateAndTime;
    }

    private void RefreshCategoryButtons()
    {
        var activeStyle = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle");
        var normalStyle = (Style)Application.Current.FindResource("RibbonToolButtonStyle");
        foreach (var (btn, cat) in _categoryButtons)
        {
            btn.Style = cat == _category ? activeStyle : normalStyle;
        }
    }

    private void PopulateFormatsForCategory(string? selectFormat)
    {
        _formatCombo.Items.Clear();
        var items = FormatsByCategory[_category];
        var now = DateTime.Now;
        int matchIdx = 0;

        for (int i = 0; i < items.Length; i++)
        {
            var (label, fmt) = items[i];
            string sample = now.ToString(fmt, AppLocalization.CurrentCulture);
            _formatCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{AppLocalization.L(label)}   —   {sample}",
                Tag = fmt
            });
            if (!string.IsNullOrEmpty(selectFormat) && string.Equals(fmt, selectFormat, StringComparison.Ordinal))
            {
                matchIdx = i;
            }
        }

        _formatCombo.SelectedIndex = matchIdx;
        if (_formatCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string chosen)
        {
            SelectedFormat = chosen;
        }
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        try
        {
            _previewTxt.Text = DateTime.Now.ToString(SelectedFormat, AppLocalization.CurrentCulture);
        }
        catch
        {
            _previewTxt.Text = DateTime.Now.ToString("g", AppLocalization.CurrentCulture);
        }
    }
}
