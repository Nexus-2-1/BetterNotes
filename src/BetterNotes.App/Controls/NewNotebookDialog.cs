using System.IO;
using System.Windows;
using System.Windows.Controls;
using BetterNotes.Core.Storage;
using Microsoft.Win32;

namespace BetterNotes.App.Controls;

/// <summary>
/// Theme-matched dialog for creating a new standalone .notes notebook file in a user-selected folder.
/// </summary>
public sealed class NewNotebookDialog : Window
{
    private readonly TextBox _txtName;
    private readonly TextBox _txtFolder;
    private readonly TextBlock _txtPreview;

    public string NotebookName => _txtName.Text.Trim();
    public string FolderPath => _txtFolder.Text.Trim();

    public NewNotebookDialog(string defaultName, string defaultFolder)
    {
        Title = "New Notebook";
        Width = 460;
        Height = 250;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgCardDark");
        SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var stack = new StackPanel { Margin = new Thickness(18) };

        // Notebook Name
        var lblName = new TextBlock { Text = "Notebook name", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) };
        lblName.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        stack.Children.Add(lblName);

        _txtName = new TextBox
        {
            Text = defaultName,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(0, 0, 0, 12)
        };
        _txtName.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        _txtName.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        _txtName.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        _txtName.SetResourceReference(TextBox.BorderBrushProperty, "OneNotePurpleBorder");
        _txtName.TextChanged += (_, _) => UpdatePreview();
        stack.Children.Add(_txtName);

        // Save Folder + Browse
        var lblFolder = new TextBlock { Text = "Save folder", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) };
        lblFolder.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        stack.Children.Add(lblFolder);

        var folderRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _txtFolder = new TextBox
        {
            Text = defaultFolder,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0)
        };
        _txtFolder.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        _txtFolder.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        _txtFolder.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        _txtFolder.SetResourceReference(TextBox.BorderBrushProperty, "BorderDark");
        _txtFolder.TextChanged += (_, _) => UpdatePreview();

        var btnBrowse = new Button
        {
            Content = "Browse...",
            Width = 86,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
        btnBrowse.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Choose folder to save notebook (.notes)",
                InitialDirectory = Directory.Exists(_txtFolder.Text) ? _txtFolder.Text : defaultFolder
            };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                _txtFolder.Text = dlg.FolderName;
            }
        };
        DockPanel.SetDock(btnBrowse, Dock.Right);
        folderRow.Children.Add(btnBrowse);
        folderRow.Children.Add(_txtFolder);
        stack.Children.Add(folderRow);

        // Live .notes file preview
        _txtPreview = new TextBlock
        {
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 14)
        };
        _txtPreview.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(_txtPreview);

        // Action buttons
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Width = 82,
            Height = 30,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
        var btnCreate = new Button
        {
            Content = "Create",
            Width = 90,
            Height = 30,
            IsDefault = true,
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        btnCreate.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(NotebookName))
            {
                AppDialog.ShowWarning(this, "New Notebook", "Please enter a notebook name.");
                return;
            }
            if (string.IsNullOrWhiteSpace(FolderPath))
            {
                AppDialog.ShowWarning(this, "New Notebook", "Please choose a folder.");
                return;
            }
            DialogResult = true;
            Close();
        };
        buttons.Children.Add(btnCancel);
        buttons.Children.Add(btnCreate);
        stack.Children.Add(buttons);

        Content = stack;
        UpdatePreview();
        Loaded += (_, _) =>
        {
            _txtName.Focus();
            _txtName.SelectAll();
        };
    }

    private void UpdatePreview()
    {
        string folder = string.IsNullOrWhiteSpace(_txtFolder.Text) ? "" : _txtFolder.Text.Trim();
        string name = string.IsNullOrWhiteSpace(_txtName.Text) ? "Notebook" : _txtName.Text.Trim();
        try
        {
            string full = string.IsNullOrWhiteSpace(folder)
                ? $"{name}.notes"
                : NotebookFileStore.BuildSafeNotesFilePath(folder, name);
            _txtPreview.Text = $"File: {full}";
        }
        catch
        {
            _txtPreview.Text = $"File: {name}.notes";
        }
    }
}
