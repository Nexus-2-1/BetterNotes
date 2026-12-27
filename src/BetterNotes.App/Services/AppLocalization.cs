using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BetterNotes.App.Services;

public sealed record AppLanguageOption(string Code, string NativeName, string EnglishName, string CultureName)
{
    public string DisplayName => string.Equals(NativeName, EnglishName, StringComparison.OrdinalIgnoreCase)
        ? NativeName
        : $"{NativeName} ({EnglishName})";
}

/// <summary>
/// Live UI localization service supporting European languages + Simplified Chinese, Japanese, and Korean.
/// Falls back cleanly to English if any key is missing.
/// </summary>
public static partial class AppLocalization
{
    private static readonly DependencyProperty OriginalTextProperty = DependencyProperty.RegisterAttached(
        "OriginalText", typeof(string), typeof(AppLocalization), new PropertyMetadata(null));
    private static readonly DependencyProperty OriginalContentProperty = DependencyProperty.RegisterAttached(
        "OriginalContent", typeof(string), typeof(AppLocalization), new PropertyMetadata(null));
    private static readonly DependencyProperty OriginalHeaderProperty = DependencyProperty.RegisterAttached(
        "OriginalHeader", typeof(string), typeof(AppLocalization), new PropertyMetadata(null));
    private static readonly DependencyProperty OriginalToolTipProperty = DependencyProperty.RegisterAttached(
        "OriginalToolTip", typeof(string), typeof(AppLocalization), new PropertyMetadata(null));
    private static readonly DependencyProperty OriginalTitleProperty = DependencyProperty.RegisterAttached(
        "OriginalTitle", typeof(string), typeof(AppLocalization), new PropertyMetadata(null));
    public static readonly IReadOnlyList<AppLanguageOption> SupportedLanguages =
    [
        new("en", "English", "English", "en-US"),
        new("de", "Deutsch", "German", "de-DE"),
        new("fr", "Français", "French", "fr-FR"),
        new("it", "Italiano", "Italian", "it-IT"),
        new("es", "Español", "Spanish", "es-ES"),
        new("pt", "Português", "Portuguese", "pt-PT"),
        new("nl", "Nederlands", "Dutch", "nl-NL"),
        new("pl", "Polski", "Polish", "pl-PL"),
        new("sv", "Svenska", "Swedish", "sv-SE"),
        new("nb", "Norsk", "Norwegian", "nb-NO"),
        new("da", "Dansk", "Danish", "da-DK"),
        new("fi", "Suomi", "Finnish", "fi-FI"),
        new("cs", "Čeština", "Czech", "cs-CZ"),
        new("zh-Hans", "中文 (简体)", "Chinese Simplified", "zh-CN"),
        new("ja", "日本語", "Japanese", "ja-JP"),
        new("ko", "한국어", "Korean", "ko-KR")
    ];

    public static string CurrentLanguageCode { get; private set; } = "en";
    public static CultureInfo CurrentCulture { get; private set; } = CultureInfo.GetCultureInfo("en-US");
    public static event Action? LanguageChanged;

    public static void SetLanguage(string? code)
    {
        var opt = SupportedLanguages.FirstOrDefault(l =>
                      string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase))
                  ?? SupportedLanguages[0];

        CurrentLanguageCode = opt.Code;
        try { CurrentCulture = CultureInfo.GetCultureInfo(opt.CultureName); }
        catch { CurrentCulture = CultureInfo.InvariantCulture; }

        LanguageChanged?.Invoke();
    }

    public static string T(string key)
    {
        if (Translations.TryGetValue(CurrentLanguageCode, out var dict) &&
            dict.TryGetValue(key, out var val) &&
            !string.IsNullOrEmpty(val))
        {
            return val;
        }
        if (English.TryGetValue(key, out var enVal))
        {
            return enVal;
        }
        return key;
    }

    /// <summary>
    /// Translates an English UI phrase into the active language, falling back cleanly to the English source.
    /// </summary>
    public static string L(string english)
    {
        if (string.IsNullOrWhiteSpace(english) || string.Equals(CurrentLanguageCode, "en", StringComparison.OrdinalIgnoreCase))
        {
            return english;
        }

        if (PhraseMap.TryGetValue(CurrentLanguageCode, out var map) &&
            map.TryGetValue(english, out var translated) &&
            !string.IsNullOrEmpty(translated))
        {
            return translated;
        }

        return english;
    }

    public static string LFmt(string englishFormat, params object[] args)
    {
        string fmt = L(englishFormat);
        try { return string.Format(CurrentCulture, fmt, args); }
        catch { return string.Format(CultureInfo.InvariantCulture, englishFormat, args); }
    }

    private static HashSet<string>? _knownEnglishPhrases;

    private static bool IsKnownEnglishPhrase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        _knownEnglishPhrases ??= PhraseMap.TryGetValue("de", out var deMap)
            ? new HashSet<string>(deMap.Keys, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        return _knownEnglishPhrases.Contains(text);
    }

    /// <summary>
    /// Recursively translates all WPF UI text, headers, window titles, and tooltips under <paramref name="root"/>,
    /// caching original English phrases in attached properties so switching languages live always stays accurate
    /// without clobbering controls driven directly by <see cref="T(string)"/>.
    /// </summary>
    public static void TranslateVisualTree(DependencyObject? root)
    {
        if (root == null) return;

        if (root is Window win && !string.IsNullOrWhiteSpace(win.Title))
        {
            string? cached = (string?)win.GetValue(OriginalTitleProperty);
            if (cached == null && IsKnownEnglishPhrase(win.Title))
            {
                cached = win.Title;
                win.SetValue(OriginalTitleProperty, cached);
            }
            if (cached != null && !cached.Contains(" - BetterNotes", StringComparison.Ordinal) && !string.Equals(cached, "BetterNotes", StringComparison.Ordinal))
            {
                win.Title = L(cached);
            }
        }

        if (root is FrameworkElement fe)
        {
            if (fe.ToolTip is string tipStr && !string.IsNullOrWhiteSpace(tipStr))
            {
                string? cached = (string?)fe.GetValue(OriginalToolTipProperty);
                if (cached == null && IsKnownEnglishPhrase(tipStr))
                {
                    cached = tipStr;
                    fe.SetValue(OriginalToolTipProperty, cached);
                }
                if (cached != null)
                {
                    fe.ToolTip = L(cached);
                }
            }
            if (fe.ContextMenu != null)
            {
                TranslateVisualTree(fe.ContextMenu);
            }
        }

        if (root is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
        {
            string? cached = (string?)tb.GetValue(OriginalTextProperty);
            if (cached == null && IsKnownEnglishPhrase(tb.Text))
            {
                cached = tb.Text;
                tb.SetValue(OriginalTextProperty, cached);
            }
            if (cached != null)
            {
                string translated = L(cached);
                if (!string.Equals(tb.Text, translated, StringComparison.Ordinal))
                {
                    tb.Text = translated;
                }
            }
        }
        else if (root is HeaderedItemsControl hic && hic.Header is string hdrStr && !string.IsNullOrWhiteSpace(hdrStr))
        {
            string? cached = (string?)hic.GetValue(OriginalHeaderProperty);
            if (cached == null && IsKnownEnglishPhrase(hdrStr))
            {
                cached = hdrStr;
                hic.SetValue(OriginalHeaderProperty, cached);
            }
            if (cached != null)
            {
                hic.Header = L(cached);
            }
        }
        else if (root is ContentControl cc && cc.Content is string contentStr && !string.IsNullOrWhiteSpace(contentStr))
        {
            string? cached = (string?)cc.GetValue(OriginalContentProperty);
            if (cached == null && IsKnownEnglishPhrase(contentStr))
            {
                cached = contentStr;
                cc.SetValue(OriginalContentProperty, cached);
            }
            if (cached != null)
            {
                cc.Content = L(cached);
            }
        }

        if (root is ItemsControl ic)
        {
            foreach (object? item in ic.Items)
            {
                if (item is DependencyObject itemDep)
                {
                    TranslateVisualTree(itemDep);
                }
            }
        }

        if (root is ContentControl ccChild && ccChild.Content is DependencyObject contentDep)
        {
            TranslateVisualTree(contentDep);
        }

        if (root is Decorator dec && dec.Child != null)
        {
            TranslateVisualTree(dec.Child);
        }

        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                TranslateVisualTree(child);
            }
        }
        else if (root is Visual)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                TranslateVisualTree(VisualTreeHelper.GetChild(root, i));
            }
        }
    }

    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        // Tabs
        ["tab.home"] = "Home",
        ["tab.insert"] = "Insert",
        ["tab.draw"] = "Draw",
        ["tab.view"] = "View",
        ["tab.text"] = "Text",

        // Search
        ["search.page"] = "Page",
        ["search.section"] = "Section",
        ["search.notebook"] = "Notebook",
        ["search.placeholder.page"] = "Search page (PDF, text & handwriting)...",
        ["search.placeholder.section"] = "Search section (PDF, text & handwriting)...",
        ["search.placeholder.notebook"] = "Search notebook (PDF, text & handwriting)...",

        // Status
        ["status.saved"] = "Saved",
        ["status.saving"] = "Saving...",
        ["status.synced"] = "Synced",
        ["status.loading"] = "Loading notebook...",
        ["status.ready"] = "Ready",
        ["status.readonly"] = "Read-only (update required)",

        // Ribbon tools
        ["tool.select"] = "Select",
        ["tool.pan"] = "✋ Pan",
        ["tool.select_pdf_text"] = "I Select PDF Text",
        ["tool.text"] = "T Text",
        ["tool.focus_pdf"] = "Focus PDF",
        ["tool.insert_pdf_quick"] = "+ Insert PDF",
        ["tool.insert_pdf"] = "📄 Insert PDF",
        ["tool.text_note"] = "T Text Note",
        ["tool.image"] = "🖼 Image...",
        ["tool.equation"] = "∑ Equation",
        ["tool.link"] = "🔗 Link...",
        ["tool.emoji"] = "😊 Emoji",
        ["tool.snapshot"] = "📷 Snapshot",
        ["tool.todo"] = "☑ To-Do List",
        ["tool.stopwatch"] = "⏱ Stopwatch",
        ["tool.add_page_short"] = "+ Page",
        ["tool.add_section_short"] = "+ Section",
        ["tool.add_notebook_short"] = "+ Notebook",
        ["tool.undo"] = "↶ Undo",
        ["tool.redo"] = "↷ Redo",
        ["tool.type_text"] = "T Type Text",
        ["tool.pen"] = "✎ Pen",
        ["tool.add_page"] = "+ Add Page",
        ["tool.import"] = "Import...",
        ["tool.export"] = "Export...",
        ["tool.full_page"] = "⤢ Full Page View",
        ["tool.toggle_panes"] = "☰ Toggle Navigation Panes",
        ["tool.layout"] = "⊞ Layout ⌄",
        ["tool.format_bg"] = "Format Background ⌄",
        ["tool.zoom_in"] = "Zoom In (+)",
        ["tool.zoom_out"] = "Zoom Out (−)",
        ["tool.reset_view"] = "Reset View (100%)",

        // Navigation & sidebars
        ["nav.open"] = "Open",
        ["nav.new"] = "+ New",
        ["nav.new_section"] = "+  New Section",
        ["nav.settings"] = "Settings",
        ["nav.add_page"] = "Add Page",
        ["nav.notebooks"] = "☰ Notebooks",

        // Context menus
        ["ctx.new_section"] = "New Section",
        ["ctx.change_color"] = "Change Colour...",
        ["ctx.show_explorer"] = "Show in Explorer",
        ["ctx.export_notebook"] = "Export Notebook...",
        ["ctx.rename_notebook"] = "Rename Notebook",
        ["ctx.remove_list"] = "Remove from List",
        ["ctx.delete_notebook"] = "Delete Notebook File",
        ["ctx.new_page"] = "New Page",
        ["ctx.export_section"] = "Export Section...",
        ["ctx.rename_section"] = "Rename Section",
        ["ctx.delete_section"] = "Delete Section",
        ["ctx.rename"] = "Rename",
        ["ctx.duplicate"] = "Duplicate",
        ["ctx.copy"] = "Copy",
        ["ctx.cut"] = "Cut",
        ["ctx.paste"] = "Paste",
        ["ctx.export_page"] = "Export Page...",
        ["ctx.delete_page"] = "Delete Page",
        ["ctx.make_subpage"] = "Make Subpage",
        ["ctx.promote_subpage"] = "Promote Subpage",

        // Settings
        ["settings.title"] = "Settings",
        ["settings.subtitle"] = "Language, themes, page defaults, search, gestures, and updates.",
        ["settings.back"] = "← Back to Note",
        ["settings.language.title"] = "Language",
        ["settings.language.subtitle"] = "Choose the display language for menus, settings, and dates.",
        ["settings.language.label"] = "Interface Language",
        ["settings.language.hint"] = "Applies immediately without restarting BetterNotes.",
        ["settings.appearance.title"] = "Appearance",
        ["settings.appearance.subtitle"] = "Choose a theme.",
        ["settings.appearance.active"] = "✓ Active",
        ["settings.layout.title"] = "Layout",
        ["settings.layout.subtitle"] = "Position notebooks/sections and pages independently.",
        ["settings.layout.sections"] = "Notebooks & Sections",
        ["settings.layout.pages"] = "Pages List",
        ["settings.layout.left"] = "Left",
        ["settings.layout.right"] = "Right",
        ["settings.layout.top_tabs"] = "Top Tabs",
        ["settings.bg.title"] = "Default Page Background",
        ["settings.bg.subtitle"] = "Used for new pages.",
        ["settings.bg.paper_color"] = "Default Paper Colour",
        ["settings.bg.line_color"] = "Default Rule / Grid Line Colour",
        ["settings.bg.pattern"] = "Default Pattern & Spacing",
        ["settings.bg.custom"] = "Custom...",
        ["settings.bg.none"] = "None",
        ["settings.bg.apply_current"] = "Apply to Currently Open Page",
        ["settings.bg.reset"] = "Reset Defaults to Pure White",
        ["settings.search.title"] = "Search",
        ["settings.search.subtitle"] = "Handwriting recognition in search.",
        ["settings.search.hw_title"] = "Search inside handwriting",
        ["settings.search.hw_desc"] = "Include handwritten notes in search results.",
        ["settings.gestures.title"] = "Pen Gestures",
        ["settings.gestures.subtitle"] = "Quick pen actions while drawing.",
        ["settings.gestures.scratch_title"] = "Scratch-out to erase",
        ["settings.gestures.scratch_desc"] = "Scribble over ink with a pen to erase it.",
        ["settings.gestures.hold_title"] = "Hold to snap shape",
        ["settings.gestures.hold_desc"] = "Draw a shape and hold to snap it cleanly.",
        ["settings.gestures.axis_title"] = "Separate X / Y scrolling",
        ["settings.gestures.axis_desc"] = "Lock panning to either horizontal or vertical.",
        ["settings.about.title"] = "About & Updates",
        ["settings.about.subtitle"] = "App version and automatic GitHub Releases update checker.",
        ["settings.about.installed_version"] = "Installed Version",
        ["settings.about.installed_mode"] = "Installed",
        ["settings.about.portable_mode"] = "Portable",
        ["settings.about.installed_desc"] = "Installed via Windows Setup — updates automatically upgrade your installation in place.",
        ["settings.about.portable_desc"] = "Running in Portable mode — updates download the newest portable executable.",
        ["settings.about.repo_label"] = "GitHub Repository (owner/repo or URL)",
        ["settings.about.check_updates"] = "Check for Updates",
        ["settings.about.checking"] = "Checking...",
        ["settings.about.auto_check_title"] = "Check for GitHub updates on startup",
        ["settings.about.auto_check_desc"] = "Checks in the background after startup and always asks before downloading a new version.",

        // Widgets
        ["widget.todo"] = "To-Do List",
        ["widget.stopwatch"] = "Stopwatch",
        ["widget.start"] = "▶ Start",
        ["widget.pause"] = "⏸ Pause",
        ["widget.round"] = "+ Round",
        ["widget.reset"] = "↺ Reset",
        ["widget.save"] = "💾 Save",
        ["widget.add_task"] = "+ Add task..."
    };

    private static readonly Dictionary<string, Dictionary<string, string>> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = English,

        ["de"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Start", ["tab.insert"] = "Einfügen", ["tab.draw"] = "Zeichnen", ["tab.view"] = "Ansicht", ["tab.text"] = "Text",
            ["search.page"] = "Seite", ["search.section"] = "Abschnitt", ["search.notebook"] = "Notizbuch",
            ["search.placeholder.page"] = "Seite durchsuchen (PDF, Text & Handschrift)...",
            ["search.placeholder.section"] = "Abschnitt durchsuchen (PDF, Text & Handschrift)...",
            ["search.placeholder.notebook"] = "Notizbuch durchsuchen (PDF, Text & Handschrift)...",
            ["status.saved"] = "Gespeichert", ["status.saving"] = "Speichert...", ["status.synced"] = "Synchronisiert",
            ["status.loading"] = "Notizbuch wird geladen...", ["status.ready"] = "Bereit", ["status.readonly"] = "Schreibgeschützt (Update erforderlich)",
            ["tool.select"] = "Auswählen", ["tool.pan"] = "✋ Verschieben", ["tool.select_pdf_text"] = "I PDF-Text", ["tool.text"] = "T Text",
            ["tool.focus_pdf"] = "PDF fokussieren", ["tool.insert_pdf_quick"] = "+ PDF einfügen", ["tool.insert_pdf"] = "📄 PDF einfügen",
            ["tool.text_note"] = "T Textnotiz", ["tool.image"] = "🖼 Bild...", ["tool.equation"] = "∑ Formel", ["tool.link"] = "🔗 Link...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Ausschnitt", ["tool.todo"] = "☑ Aufgabenliste", ["tool.stopwatch"] = "⏱ Stoppuhr",
            ["tool.add_page_short"] = "+ Seite", ["tool.add_section_short"] = "+ Abschnitt", ["tool.add_notebook_short"] = "+ Notizbuch",
            ["tool.undo"] = "↶ Rückgängig", ["tool.redo"] = "↷ Wiederholen", ["tool.type_text"] = "T Text tippen", ["tool.pen"] = "✎ Stift",
            ["tool.add_page"] = "+ Neue Seite", ["tool.import"] = "Importieren...", ["tool.export"] = "Exportieren...",
            ["tool.full_page"] = "⤢ Vollbildseite", ["tool.toggle_panes"] = "☰ Seitenleisten", ["tool.layout"] = "⊞ Layout ⌄",
            ["tool.format_bg"] = "Hintergrund ⌄", ["tool.zoom_in"] = "Vergrößern (+)", ["tool.zoom_out"] = "Verkleinern (−)", ["tool.reset_view"] = "Ansicht 100%",
            ["nav.open"] = "Öffnen", ["nav.new"] = "+ Neu", ["nav.new_section"] = "+  Neuer Abschnitt", ["nav.settings"] = "Einstellungen", ["nav.add_page"] = "Seite hinzufügen", ["nav.notebooks"] = "☰ Notizbücher",
            ["ctx.new_section"] = "Neuer Abschnitt", ["ctx.change_color"] = "Farbe ändern...", ["ctx.show_explorer"] = "Im Explorer anzeigen",
            ["ctx.export_notebook"] = "Notizbuch exportieren...", ["ctx.rename_notebook"] = "Notizbuch umbenennen", ["ctx.remove_list"] = "Aus Liste entfernen",
            ["ctx.delete_notebook"] = "Notizbuchdatei löschen", ["ctx.new_page"] = "Neue Seite", ["ctx.export_section"] = "Abschnitt exportieren...",
            ["ctx.rename_section"] = "Abschnitt umbenennen", ["ctx.delete_section"] = "Abschnitt löschen", ["ctx.rename"] = "Umbenennen",
            ["ctx.duplicate"] = "Duplizieren", ["ctx.copy"] = "Kopieren", ["ctx.cut"] = "Ausschneiden", ["ctx.paste"] = "Einfügen",
            ["ctx.export_page"] = "Seite exportieren...", ["ctx.delete_page"] = "Seite löschen", ["ctx.make_subpage"] = "Als Unterseite", ["ctx.promote_subpage"] = "Ebene höher",
            ["settings.title"] = "Einstellungen", ["settings.subtitle"] = "Sprache, Designs, Seitenvorlagen, Suche, Gesten und Updates.", ["settings.back"] = "← Zurück zur Notiz",
            ["settings.language.title"] = "Sprache", ["settings.language.subtitle"] = "Wähle die Anzeigesprache für Menüs, Einstellungen und Daten.",
            ["settings.language.label"] = "Oberflächensprache", ["settings.language.hint"] = "Wird sofort ohne Neustart angewendet.",
            ["settings.appearance.title"] = "Erscheinungsbild", ["settings.appearance.subtitle"] = "Design auswählen.", ["settings.appearance.active"] = "✓ Aktiv",
            ["settings.layout.title"] = "Layout", ["settings.layout.subtitle"] = "Notizbücher/Abschnitte und Seiten unabhängig positionieren.",
            ["settings.layout.sections"] = "Notizbücher & Abschnitte", ["settings.layout.pages"] = "Seitenliste",
            ["settings.layout.left"] = "Links", ["settings.layout.right"] = "Rechts", ["settings.layout.top_tabs"] = "Tabs oben",
            ["settings.bg.title"] = "Standard-Seitenhintergrund", ["settings.bg.subtitle"] = "Wird für neue Seiten verwendet.",
            ["settings.bg.paper_color"] = "Standard-Papierfarbe", ["settings.bg.line_color"] = "Standard-Linien-/Rasterfarbe",
            ["settings.bg.pattern"] = "Standard-Muster & Abstand", ["settings.bg.custom"] = "Benutzerdefiniert...", ["settings.bg.none"] = "Leer",
            ["settings.bg.apply_current"] = "Auf aktuelle Seite anwenden", ["settings.bg.reset"] = "Auf Reinweiß zurücksetzen",
            ["settings.search.title"] = "Suche", ["settings.search.subtitle"] = "Handschrifterkennung bei der Suche.",
            ["settings.search.hw_title"] = "In Handschrift suchen", ["settings.search.hw_desc"] = "Handgeschriebene Notizen in Suchergebnissen einbeziehen.",
            ["settings.gestures.title"] = "Stiftgesten", ["settings.gestures.subtitle"] = "Schnelle Stiftaktionen beim Zeichnen.",
            ["settings.gestures.scratch_title"] = "Durchstreichen zum Radieren", ["settings.gestures.scratch_desc"] = "Über Tinte kritzeln, um sie zu löschen.",
            ["settings.gestures.hold_title"] = "Halten für Formen", ["settings.gestures.hold_desc"] = "Form zeichnen und kurz halten, um sie sauber einzurasten.",
            ["settings.gestures.axis_title"] = "Getrenntes X/Y-Scrollen", ["settings.gestures.axis_desc"] = "Verschieben auf horizontal oder vertikal beschränken.",
            ["settings.about.title"] = "Info & Updates", ["settings.about.subtitle"] = "App-Version und automatische GitHub-Updateprüfung.",
            ["settings.about.installed_version"] = "Installierte Version", ["settings.about.installed_mode"] = "Installiert", ["settings.about.portable_mode"] = "Portabel",
            ["settings.about.installed_desc"] = "Über Windows-Setup installiert — Updates aktualisieren direkt.", ["settings.about.portable_desc"] = "Portabler Modus — Updates laden die neueste portable EXE herunter.",
            ["settings.about.repo_label"] = "GitHub-Repository (owner/repo oder URL)", ["settings.about.check_updates"] = "Nach Updates suchen", ["settings.about.checking"] = "Prüfe...",
            ["settings.about.auto_check_title"] = "Beim Start nach Updates suchen", ["settings.about.auto_check_desc"] = "Prüft nach dem Start im Hintergrund und fragt immer vor dem Herunterladen.",
            ["widget.todo"] = "Aufgabenliste", ["widget.stopwatch"] = "Stoppuhr", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pause",
            ["widget.round"] = "+ Runde", ["widget.reset"] = "↺ Reset", ["widget.save"] = "💾 Speichern", ["widget.add_task"] = "+ Aufgabe hinzufügen..."
        },

        ["fr"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Accueil", ["tab.insert"] = "Insertion", ["tab.draw"] = "Dessin", ["tab.view"] = "Affichage", ["tab.text"] = "Texte",
            ["search.page"] = "Page", ["search.section"] = "Section", ["search.notebook"] = "Bloc-notes",
            ["search.placeholder.page"] = "Rechercher dans la page (PDF, texte & manuscrit)...",
            ["search.placeholder.section"] = "Rechercher dans la section...", ["search.placeholder.notebook"] = "Rechercher dans le bloc-notes...",
            ["status.saved"] = "Enregistré", ["status.saving"] = "Enregistrement...", ["status.synced"] = "Synchronisé",
            ["status.loading"] = "Chargement...", ["status.ready"] = "Prêt", ["status.readonly"] = "Lecture seule (mise à jour requise)",
            ["tool.select"] = "Sélection", ["tool.pan"] = "✋ Déplacer", ["tool.select_pdf_text"] = "I Texte PDF", ["tool.text"] = "T Texte",
            ["tool.focus_pdf"] = "Centrer PDF", ["tool.insert_pdf_quick"] = "+ Insérer PDF", ["tool.insert_pdf"] = "📄 Insérer PDF",
            ["tool.text_note"] = "T Zone de texte", ["tool.image"] = "🖼 Image...", ["tool.equation"] = "∑ Équation", ["tool.link"] = "🔗 Lien...",
            ["tool.emoji"] = "😊 Émoji", ["tool.snapshot"] = "📷 Capture", ["tool.todo"] = "☑ Tâches", ["tool.stopwatch"] = "⏱ Chronomètre",
            ["tool.add_page_short"] = "+ Page", ["tool.add_section_short"] = "+ Section", ["tool.add_notebook_short"] = "+ Bloc-notes",
            ["tool.undo"] = "↶ Annuler", ["tool.redo"] = "↷ Rétablir", ["tool.type_text"] = "T Saisir texte", ["tool.pen"] = "✎ Stylo",
            ["tool.add_page"] = "+ Nouvelle page", ["tool.import"] = "Importer...", ["tool.export"] = "Exporter...",
            ["tool.full_page"] = "⤢ Pleine page", ["tool.toggle_panes"] = "☰ Panneaux", ["tool.layout"] = "⊞ Disposition ⌄",
            ["tool.format_bg"] = "Arrière-plan ⌄", ["tool.zoom_in"] = "Zoom +", ["tool.zoom_out"] = "Zoom −", ["tool.reset_view"] = "Réinitialiser (100%)",
            ["nav.open"] = "Ouvrir", ["nav.new"] = "+ Nouveau", ["nav.new_section"] = "+  Nouvelle section", ["nav.settings"] = "Paramètres", ["nav.add_page"] = "Ajouter une page", ["nav.notebooks"] = "☰ Blocs-notes",
            ["ctx.new_section"] = "Nouvelle section", ["ctx.change_color"] = "Changer la couleur...", ["ctx.show_explorer"] = "Afficher dans l'Explorateur",
            ["ctx.export_notebook"] = "Exporter le bloc-notes...", ["ctx.rename_notebook"] = "Renommer", ["ctx.remove_list"] = "Retirer de la liste",
            ["ctx.delete_notebook"] = "Supprimer le fichier", ["ctx.new_page"] = "Nouvelle page", ["ctx.export_section"] = "Exporter la section...",
            ["ctx.rename_section"] = "Renommer la section", ["ctx.delete_section"] = "Supprimer la section", ["ctx.rename"] = "Renommer",
            ["ctx.duplicate"] = "Dupliquer", ["ctx.copy"] = "Copier", ["ctx.cut"] = "Couper", ["ctx.paste"] = "Coller",
            ["ctx.export_page"] = "Exporter la page...", ["ctx.delete_page"] = "Supprimer la page", ["ctx.make_subpage"] = "Créer une sous-page", ["ctx.promote_subpage"] = "Promouvoir la sous-page",
            ["settings.title"] = "Paramètres", ["settings.subtitle"] = "Langue, thèmes, mise en page, recherche, gestes et mises à jour.", ["settings.back"] = "← Retour à la note",
            ["settings.language.title"] = "Langue", ["settings.language.subtitle"] = "Choisissez la langue de l'interface et des dates.",
            ["settings.language.label"] = "Langue d'affichage", ["settings.language.hint"] = "Appliqué immédiatement sans redémarrer.",
            ["settings.appearance.title"] = "Apparence", ["settings.appearance.subtitle"] = "Choisissez un thème.", ["settings.appearance.active"] = "✓ Actif",
            ["settings.layout.title"] = "Disposition", ["settings.layout.subtitle"] = "Positionnez les sections et les pages librement.",
            ["settings.layout.sections"] = "Blocs-notes & Sections", ["settings.layout.pages"] = "Liste des pages",
            ["settings.layout.left"] = "Gauche", ["settings.layout.right"] = "Droite", ["settings.layout.top_tabs"] = "Onglets en haut",
            ["settings.bg.title"] = "Arrière-plan par défaut", ["settings.bg.subtitle"] = "Utilisé pour les nouvelles pages.",
            ["settings.bg.paper_color"] = "Couleur du papier", ["settings.bg.line_color"] = "Couleur des lignes / grille",
            ["settings.bg.pattern"] = "Motif et espacement", ["settings.bg.custom"] = "Personnalisé...", ["settings.bg.none"] = "Aucun",
            ["settings.bg.apply_current"] = "Appliquer à la page actuelle", ["settings.bg.reset"] = "Réinitialiser en blanc",
            ["settings.search.title"] = "Recherche", ["settings.search.subtitle"] = "Reconnaissance d'écriture manuscrite.",
            ["settings.search.hw_title"] = "Rechercher dans l'écriture manuscrite", ["settings.search.hw_desc"] = "Inclure les notes manuscrites dans la recherche.",
            ["settings.gestures.title"] = "Gestes du stylet", ["settings.gestures.subtitle"] = "Actions rapides pendant le dessin.",
            ["settings.gestures.scratch_title"] = "Gribouiller pour effacer", ["settings.gestures.scratch_desc"] = "Raturez l'encre avec le stylet pour l'effacer.",
            ["settings.gestures.hold_title"] = "Maintenir pour lisser une forme", ["settings.gestures.hold_desc"] = "Tracez une forme et maintenez pour l'aligner.",
            ["settings.gestures.axis_title"] = "Défilement X / Y séparé", ["settings.gestures.axis_desc"] = "Verrouille le déplacement horizontal ou vertical.",
            ["settings.about.title"] = "À propos & Mises à jour", ["settings.about.subtitle"] = "Version et vérificateur de mises à jour GitHub.",
            ["settings.about.installed_version"] = "Version installée", ["settings.about.installed_mode"] = "Installé", ["settings.about.portable_mode"] = "Portable",
            ["settings.about.installed_desc"] = "Installé via Windows — les mises à jour s'installent automatiquement.", ["settings.about.portable_desc"] = "Mode portable — télécharge le dernier exécutable portable.",
            ["settings.about.repo_label"] = "Dépôt GitHub (owner/repo ou URL)", ["settings.about.check_updates"] = "Vérifier les mises à jour", ["settings.about.checking"] = "Vérification...",
            ["settings.about.auto_check_title"] = "Vérifier les mises à jour au démarrage", ["settings.about.auto_check_desc"] = "Vérifie en arrière-plan et demande avant de télécharger.",
            ["widget.todo"] = "Liste de tâches", ["widget.stopwatch"] = "Chronomètre", ["widget.start"] = "▶ Démarrer", ["widget.pause"] = "⏸ Pause",
            ["widget.round"] = "+ Tour", ["widget.reset"] = "↺ Réinit.", ["widget.save"] = "💾 Enreg.", ["widget.add_task"] = "+ Ajouter une tâche..."
        },

        ["it"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Home", ["tab.insert"] = "Inserisci", ["tab.draw"] = "Disegna", ["tab.view"] = "Visualizza", ["tab.text"] = "Testo",
            ["search.page"] = "Pagina", ["search.section"] = "Sezione", ["search.notebook"] = "Blocco",
            ["search.placeholder.page"] = "Cerca nella pagina (PDF, testo e grafia)...",
            ["search.placeholder.section"] = "Cerca nella sezione...", ["search.placeholder.notebook"] = "Cerca nel blocco appunti...",
            ["status.saved"] = "Salvato", ["status.saving"] = "Salvataggio...", ["status.synced"] = "Sincronizzato",
            ["status.loading"] = "Caricamento...", ["status.ready"] = "Pronto", ["status.readonly"] = "Sola lettura (aggiornamento richiesto)",
            ["tool.select"] = "Seleziona", ["tool.pan"] = "✋ Sposta", ["tool.select_pdf_text"] = "I Testo PDF", ["tool.text"] = "T Testo",
            ["tool.focus_pdf"] = "Focus PDF", ["tool.insert_pdf_quick"] = "+ Inserisci PDF", ["tool.insert_pdf"] = "📄 Inserisci PDF",
            ["tool.text_note"] = "T Nota di testo", ["tool.image"] = "🖼 Immagine...", ["tool.equation"] = "∑ Equazione", ["tool.link"] = "🔗 Link...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Istantanea", ["tool.todo"] = "☑ Lista attività", ["tool.stopwatch"] = "⏱ Cronometro",
            ["tool.add_page_short"] = "+ Pagina", ["tool.add_section_short"] = "+ Sezione", ["tool.add_notebook_short"] = "+ Blocco",
            ["tool.undo"] = "↶ Annulla", ["tool.redo"] = "↷ Ripeti", ["tool.type_text"] = "T Scrivi testo", ["tool.pen"] = "✎ Penna",
            ["tool.add_page"] = "+ Nuova pagina", ["tool.import"] = "Importa...", ["tool.export"] = "Esporta...",
            ["tool.full_page"] = "⤢ Pagina intera", ["tool.toggle_panes"] = "☰ Pannelli", ["tool.layout"] = "⊞ Layout ⌄",
            ["tool.format_bg"] = "Sfondo ⌄", ["tool.zoom_in"] = "Zoom +", ["tool.zoom_out"] = "Zoom −", ["tool.reset_view"] = "Vista 100%",
            ["nav.open"] = "Apri", ["nav.new"] = "+ Nuovo", ["nav.new_section"] = "+  Nuova sezione", ["nav.settings"] = "Impostazioni", ["nav.add_page"] = "Aggiungi pagina", ["nav.notebooks"] = "☰ Blocchi appunti",
            ["ctx.new_section"] = "Nuova sezione", ["ctx.change_color"] = "Cambia colore...", ["ctx.show_explorer"] = "Mostra in Esplora file",
            ["ctx.export_notebook"] = "Esporta blocco...", ["ctx.rename_notebook"] = "Rinomina blocco", ["ctx.remove_list"] = "Rimuovi dall'elenco",
            ["ctx.delete_notebook"] = "Elimina file blocco", ["ctx.new_page"] = "Nuova pagina", ["ctx.export_section"] = "Esporta sezione...",
            ["ctx.rename_section"] = "Rinomina sezione", ["ctx.delete_section"] = "Elimina sezione", ["ctx.rename"] = "Rinomina",
            ["ctx.duplicate"] = "Duplica", ["ctx.copy"] = "Copia", ["ctx.cut"] = "Taglia", ["ctx.paste"] = "Incolla",
            ["ctx.export_page"] = "Esporta pagina...", ["ctx.delete_page"] = "Elimina pagina", ["ctx.make_subpage"] = "Rendi sottopagina", ["ctx.promote_subpage"] = "Promuovi sottopagina",
            ["settings.title"] = "Impostazioni", ["settings.subtitle"] = "Lingua, temi, sfondi, ricerca, gesti e aggiornamenti.", ["settings.back"] = "← Torna alla nota",
            ["settings.language.title"] = "Lingua", ["settings.language.subtitle"] = "Scegli la lingua dell'interfaccia e delle date.",
            ["settings.language.label"] = "Lingua interfaccia", ["settings.language.hint"] = "Applicata subito senza riavviare.",
            ["settings.appearance.title"] = "Aspetto", ["settings.appearance.subtitle"] = "Scegli un tema.", ["settings.appearance.active"] = "✓ Attivo",
            ["settings.layout.title"] = "Layout", ["settings.layout.subtitle"] = "Posiziona sezioni e pagine indipendentemente.",
            ["settings.layout.sections"] = "Blocchi e Sezioni", ["settings.layout.pages"] = "Elenco pagine",
            ["settings.layout.left"] = "Sinistra", ["settings.layout.right"] = "Destra", ["settings.layout.top_tabs"] = "Schede in alto",
            ["settings.bg.title"] = "Sfondo pagina predefinito", ["settings.bg.subtitle"] = "Usato per le nuove pagine.",
            ["settings.bg.paper_color"] = "Colore carta", ["settings.bg.line_color"] = "Colore righe / griglia",
            ["settings.bg.pattern"] = "Motivo e spaziatura", ["settings.bg.custom"] = "Personalizzato...", ["settings.bg.none"] = "Nessuno",
            ["settings.bg.apply_current"] = "Applica alla pagina corrente", ["settings.bg.reset"] = "Ripristina bianco puro",
            ["settings.search.title"] = "Ricerca", ["settings.search.subtitle"] = "Riconoscimento grafia nella ricerca.",
            ["settings.search.hw_title"] = "Cerca nella scrittura a mano", ["settings.search.hw_desc"] = "Includi note scritte a mano nei risultati.",
            ["settings.gestures.title"] = "Gesti della penna", ["settings.gestures.subtitle"] = "Azioni rapide durante il disegno.",
            ["settings.gestures.scratch_title"] = "Scarabocchia per cancellare", ["settings.gestures.scratch_desc"] = "Cancella l'inchiostro scarabocchiandoci sopra.",
            ["settings.gestures.hold_title"] = "Tieni premuto per forme", ["settings.gestures.hold_desc"] = "Disegna una forma e tieni fermo per perfezionarla.",
            ["settings.gestures.axis_title"] = "Scorrimento X / Y separato", ["settings.gestures.axis_desc"] = "Blocca lo scorrimento su orizzontale o verticale.",
            ["settings.about.title"] = "Info e Aggiornamenti", ["settings.about.subtitle"] = "Versione app e aggiornamenti GitHub.",
            ["settings.about.installed_version"] = "Versione installata", ["settings.about.installed_mode"] = "Installato", ["settings.about.portable_mode"] = "Portatile",
            ["settings.about.installed_desc"] = "Installato con Setup — gli aggiornamenti vengono applicati automaticamente.", ["settings.about.portable_desc"] = "Modalità portatile — scarica l'eseguibile aggiornato.",
            ["settings.about.repo_label"] = "Repository GitHub", ["settings.about.check_updates"] = "Controlla aggiornamenti", ["settings.about.checking"] = "Controllo...",
            ["settings.about.auto_check_title"] = "Controlla aggiornamenti all'avvio", ["settings.about.auto_check_desc"] = "Controlla in background e chiede sempre prima di scaricare.",
            ["widget.todo"] = "Lista attività", ["widget.stopwatch"] = "Cronometro", ["widget.start"] = "▶ Avvia", ["widget.pause"] = "⏸ Pausa",
            ["widget.round"] = "+ Giro", ["widget.reset"] = "↺ Reset", ["widget.save"] = "💾 Salva", ["widget.add_task"] = "+ Aggiungi attività..."
        },

        ["es"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Inicio", ["tab.insert"] = "Insertar", ["tab.draw"] = "Dibujar", ["tab.view"] = "Vista", ["tab.text"] = "Texto",
            ["search.page"] = "Página", ["search.section"] = "Sección", ["search.notebook"] = "Bloc",
            ["search.placeholder.page"] = "Buscar en la página (PDF, texto y escritura)...",
            ["search.placeholder.section"] = "Buscar en la sección...", ["search.placeholder.notebook"] = "Buscar en el bloc...",
            ["status.saved"] = "Guardado", ["status.saving"] = "Guardando...", ["status.synced"] = "Sincronizado",
            ["status.loading"] = "Cargando...", ["status.ready"] = "Listo", ["status.readonly"] = "Solo lectura (actualización necesaria)",
            ["tool.select"] = "Seleccionar", ["tool.pan"] = "✋ Mover", ["tool.select_pdf_text"] = "I Texto PDF", ["tool.text"] = "T Texto",
            ["tool.focus_pdf"] = "Enfocar PDF", ["tool.insert_pdf_quick"] = "+ Insertar PDF", ["tool.insert_pdf"] = "📄 Insertar PDF",
            ["tool.text_note"] = "T Nota de texto", ["tool.image"] = "🖼 Imagen...", ["tool.equation"] = "∑ Ecuación", ["tool.link"] = "🔗 Enlace...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Captura", ["tool.todo"] = "☑ Lista de tareas", ["tool.stopwatch"] = "⏱ Cronómetro",
            ["tool.add_page_short"] = "+ Página", ["tool.add_section_short"] = "+ Sección", ["tool.add_notebook_short"] = "+ Bloc",
            ["tool.undo"] = "↶ Deshacer", ["tool.redo"] = "↷ Rehacer", ["tool.type_text"] = "T Escribir texto", ["tool.pen"] = "✎ Lápiz",
            ["tool.add_page"] = "+ Añadir página", ["tool.import"] = "Importar...", ["tool.export"] = "Exportar...",
            ["tool.full_page"] = "⤢ Pantalla completa", ["tool.toggle_panes"] = "☰ Paneles", ["tool.layout"] = "⊞ Diseño ⌄",
            ["tool.format_bg"] = "Fondo ⌄", ["tool.zoom_in"] = "Acercar (+)", ["tool.zoom_out"] = "Alejar (−)", ["tool.reset_view"] = "Vista 100%",
            ["nav.open"] = "Abrir", ["nav.new"] = "+ Nuevo", ["nav.new_section"] = "+  Nueva sección", ["nav.settings"] = "Configuración", ["nav.add_page"] = "Añadir página", ["nav.notebooks"] = "☰ Blocs",
            ["ctx.new_section"] = "Nueva sección", ["ctx.change_color"] = "Cambiar color...", ["ctx.show_explorer"] = "Mostrar en el Explorador",
            ["ctx.export_notebook"] = "Exportar bloc...", ["ctx.rename_notebook"] = "Renombrar bloc", ["ctx.remove_list"] = "Quitar de la lista",
            ["ctx.delete_notebook"] = "Eliminar archivo", ["ctx.new_page"] = "Nueva página", ["ctx.export_section"] = "Exportar sección...",
            ["ctx.rename_section"] = "Renombrar sección", ["ctx.delete_section"] = "Eliminar sección", ["ctx.rename"] = "Renombrar",
            ["ctx.duplicate"] = "Duplicar", ["ctx.copy"] = "Copiar", ["ctx.cut"] = "Cortar", ["ctx.paste"] = "Pegar",
            ["ctx.export_page"] = "Exportar página...", ["ctx.delete_page"] = "Eliminar página", ["ctx.make_subpage"] = "Convertir en subpágina", ["ctx.promote_subpage"] = "Subir nivel",
            ["settings.title"] = "Configuración", ["settings.subtitle"] = "Idioma, temas, páginas, búsqueda, gestos y actualizaciones.", ["settings.back"] = "← Volver a la nota",
            ["settings.language.title"] = "Idioma", ["settings.language.subtitle"] = "Elige el idioma de los menús, ajustes y fechas.",
            ["settings.language.label"] = "Idioma de la interfaz", ["settings.language.hint"] = "Se aplica al instante sin reiniciar.",
            ["settings.appearance.title"] = "Apariencia", ["settings.appearance.subtitle"] = "Elige un tema.", ["settings.appearance.active"] = "✓ Activo",
            ["settings.layout.title"] = "Diseño", ["settings.layout.subtitle"] = "Posiciona secciones y páginas de forma independiente.",
            ["settings.layout.sections"] = "Blocs y Secciones", ["settings.layout.pages"] = "Lista de páginas",
            ["settings.layout.left"] = "Izquierda", ["settings.layout.right"] = "Derecha", ["settings.layout.top_tabs"] = "Pestañas arriba",
            ["settings.bg.title"] = "Fondo de página predeterminado", ["settings.bg.subtitle"] = "Usado para nuevas páginas.",
            ["settings.bg.paper_color"] = "Color del papel", ["settings.bg.line_color"] = "Color de líneas / cuadrícula",
            ["settings.bg.pattern"] = "Patrón y espaciado", ["settings.bg.custom"] = "Personalizado...", ["settings.bg.none"] = "Ninguno",
            ["settings.bg.apply_current"] = "Aplicar a la página actual", ["settings.bg.reset"] = "Restablecer a blanco puro",
            ["settings.search.title"] = "Búsqueda", ["settings.search.subtitle"] = "Reconocimiento de escritura a mano.",
            ["settings.search.hw_title"] = "Buscar en escritura a mano", ["settings.search.hw_desc"] = "Incluir notas manuscritas en los resultados.",
            ["settings.gestures.title"] = "Gestos del lápiz", ["settings.gestures.subtitle"] = "Acciones rápidas al dibujar.",
            ["settings.gestures.scratch_title"] = "Tachar para borrar", ["settings.gestures.scratch_desc"] = "Garabatea sobre la tinta para borrarla.",
            ["settings.gestures.hold_title"] = "Mantener para ajustar forma", ["settings.gestures.hold_desc"] = "Dibuja una forma y mantén para ajustarla.",
            ["settings.gestures.axis_title"] = "Desplazamiento X / Y separado", ["settings.gestures.axis_desc"] = "Bloquea el desplazamiento horizontal o vertical.",
            ["settings.about.title"] = "Acerca de y Actualizaciones", ["settings.about.subtitle"] = "Versión y comprobador de actualizaciones de GitHub.",
            ["settings.about.installed_version"] = "Versión instalada", ["settings.about.installed_mode"] = "Instalado", ["settings.about.portable_mode"] = "Portátil",
            ["settings.about.installed_desc"] = "Instalado con el instalador — actualiza automáticamente.", ["settings.about.portable_desc"] = "Modo portátil — descarga el último ejecutable portátil.",
            ["settings.about.repo_label"] = "Repositorio GitHub", ["settings.about.check_updates"] = "Buscar actualizaciones", ["settings.about.checking"] = "Buscando...",
            ["settings.about.auto_check_title"] = "Buscar actualizaciones al iniciar", ["settings.about.auto_check_desc"] = "Comprueba en segundo plano y siempre pregunta antes de descargar.",
            ["widget.todo"] = "Lista de tareas", ["widget.stopwatch"] = "Cronómetro", ["widget.start"] = "▶ Iniciar", ["widget.pause"] = "⏸ Pausa",
            ["widget.round"] = "+ Vuelta", ["widget.reset"] = "↺ Reinic.", ["widget.save"] = "💾 Guardar", ["widget.add_task"] = "+ Añadir tarea..."
        },

        ["pt"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Início", ["tab.insert"] = "Inserir", ["tab.draw"] = "Desenhar", ["tab.view"] = "Ver", ["tab.text"] = "Texto",
            ["search.page"] = "Página", ["search.section"] = "Secção", ["search.notebook"] = "Caderno",
            ["search.placeholder.page"] = "Pesquisar na página...", ["search.placeholder.section"] = "Pesquisar na secção...", ["search.placeholder.notebook"] = "Pesquisar no caderno...",
            ["status.saved"] = "Guardado", ["status.saving"] = "A guardar...", ["status.synced"] = "Sincronizado",
            ["status.loading"] = "A carregar...", ["status.ready"] = "Pronto", ["status.readonly"] = "Só de leitura (atualização necessária)",
            ["tool.select"] = "Selecionar", ["tool.pan"] = "✋ Mover", ["tool.select_pdf_text"] = "I Texto PDF", ["tool.text"] = "T Texto",
            ["tool.focus_pdf"] = "Focar PDF", ["tool.insert_pdf_quick"] = "+ Inserir PDF", ["tool.insert_pdf"] = "📄 Inserir PDF",
            ["tool.text_note"] = "T Nota de texto", ["tool.image"] = "🖼 Imagem...", ["tool.equation"] = "∑ Equação", ["tool.link"] = "🔗 Ligação...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Captura", ["tool.todo"] = "☑ Tarefas", ["tool.stopwatch"] = "⏱ Cronómetro",
            ["tool.add_page_short"] = "+ Página", ["tool.add_section_short"] = "+ Secção", ["tool.add_notebook_short"] = "+ Caderno",
            ["tool.undo"] = "↶ Desfazer", ["tool.redo"] = "↷ Refazer", ["tool.type_text"] = "T Escrever", ["tool.pen"] = "✎ Caneta",
            ["tool.add_page"] = "+ Adicionar página", ["tool.import"] = "Importar...", ["tool.export"] = "Exportar...",
            ["tool.full_page"] = "⤢ Página inteira", ["tool.toggle_panes"] = "☰ Painéis", ["tool.layout"] = "⊞ Esquema ⌄",
            ["tool.format_bg"] = "Fundo ⌄", ["tool.zoom_in"] = "Ampliar (+)", ["tool.zoom_out"] = "Reduzir (−)", ["tool.reset_view"] = "Repor (100%)",
            ["nav.open"] = "Abrir", ["nav.new"] = "+ Novo", ["nav.new_section"] = "+  Nova secção", ["nav.settings"] = "Definições", ["nav.add_page"] = "Adicionar página", ["nav.notebooks"] = "☰ Cadernos",
            ["ctx.new_section"] = "Nova secção", ["ctx.change_color"] = "Mudar cor...", ["ctx.show_explorer"] = "Mostrar no Explorador",
            ["ctx.export_notebook"] = "Exportar caderno...", ["ctx.rename_notebook"] = "Renomear caderno", ["ctx.remove_list"] = "Remover da lista",
            ["ctx.delete_notebook"] = "Eliminar ficheiro", ["ctx.new_page"] = "Nova página", ["ctx.export_section"] = "Exportar secção...",
            ["ctx.rename_section"] = "Renomear secção", ["ctx.delete_section"] = "Eliminar secção", ["ctx.rename"] = "Renomear",
            ["ctx.duplicate"] = "Duplicar", ["ctx.copy"] = "Copiar", ["ctx.cut"] = "Cortar", ["ctx.paste"] = "Colar",
            ["ctx.export_page"] = "Exportar página...", ["ctx.delete_page"] = "Eliminar página", ["ctx.make_subpage"] = "Tornar subpágina", ["ctx.promote_subpage"] = "Promover subpágina",
            ["settings.title"] = "Definições", ["settings.subtitle"] = "Idioma, temas, páginas, pesquisa, gestos e atualizações.", ["settings.back"] = "← Voltar à nota",
            ["settings.language.title"] = "Idioma", ["settings.language.subtitle"] = "Escolha o idioma dos menus, definições e datas.",
            ["settings.language.label"] = "Idioma da interface", ["settings.language.hint"] = "Aplicado de imediato sem reiniciar.",
            ["settings.appearance.title"] = "Aspeto", ["settings.appearance.subtitle"] = "Escolha um tema.", ["settings.appearance.active"] = "✓ Ativo",
            ["settings.layout.title"] = "Esquema", ["settings.layout.subtitle"] = "Posicione secções e páginas livremente.",
            ["settings.layout.sections"] = "Cadernos e Secções", ["settings.layout.pages"] = "Lista de páginas",
            ["settings.layout.left"] = "Esquerda", ["settings.layout.right"] = "Direita", ["settings.layout.top_tabs"] = "Separadores no topo",
            ["settings.bg.title"] = "Fundo de página predefinido", ["settings.bg.subtitle"] = "Usado para novas páginas.",
            ["settings.bg.paper_color"] = "Cor do papel", ["settings.bg.line_color"] = "Cor das linhas / grelha",
            ["settings.bg.pattern"] = "Padrão e espaçamento", ["settings.bg.custom"] = "Personalizado...", ["settings.bg.none"] = "Nenhum",
            ["settings.bg.apply_current"] = "Aplicar à página atual", ["settings.bg.reset"] = "Repor branco puro",
            ["settings.search.title"] = "Pesquisa", ["settings.search.subtitle"] = "Reconhecimento de caligrafia na pesquisa.",
            ["settings.search.hw_title"] = "Pesquisar na escrita à mão", ["settings.search.hw_desc"] = "Incluir notas manuscritas nos resultados.",
            ["settings.gestures.title"] = "Gestos da caneta", ["settings.gestures.subtitle"] = "Ações rápidas ao desenhar.",
            ["settings.gestures.scratch_title"] = "Riscar para apagar", ["settings.gestures.scratch_desc"] = "Rabisque sobre a tinta para a apagar.",
            ["settings.gestures.hold_title"] = "Manter para ajustar forma", ["settings.gestures.hold_desc"] = "Desenhe uma forma e mantenha para ajustar.",
            ["settings.gestures.axis_title"] = "Deslocação X / Y separada", ["settings.gestures.axis_desc"] = "Bloqueia o deslocamento na horizontal ou vertical.",
            ["settings.about.title"] = "Acerca e Atualizações", ["settings.about.subtitle"] = "Versão e atualizações via GitHub.",
            ["settings.about.installed_version"] = "Versão instalada", ["settings.about.installed_mode"] = "Instalado", ["settings.about.portable_mode"] = "Portátil",
            ["settings.about.installed_desc"] = "Instalado no Windows — atualiza automaticamente.", ["settings.about.portable_desc"] = "Modo portátil — transfere o novo executável.",
            ["settings.about.repo_label"] = "Repositório GitHub", ["settings.about.check_updates"] = "Procurar atualizações", ["settings.about.checking"] = "A verificar...",
            ["settings.about.auto_check_title"] = "Procurar atualizações ao iniciar", ["settings.about.auto_check_desc"] = "Verifica em segundo plano e pergunta antes de transferir.",
            ["widget.todo"] = "Lista de tarefas", ["widget.stopwatch"] = "Cronómetro", ["widget.start"] = "▶ Iniciar", ["widget.pause"] = "⏸ Pausa",
            ["widget.round"] = "+ Volta", ["widget.reset"] = "↺ Repor", ["widget.save"] = "💾 Guardar", ["widget.add_task"] = "+ Adicionar tarefa..."
        },

        ["nl"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Start", ["tab.insert"] = "Invoegen", ["tab.draw"] = "Tekenen", ["tab.view"] = "Beeld", ["tab.text"] = "Tekst",
            ["search.page"] = "Pagina", ["search.section"] = "Sectie", ["search.notebook"] = "Notitieblok",
            ["search.placeholder.page"] = "Zoek op pagina (PDF, tekst & handschrift)...",
            ["search.placeholder.section"] = "Zoek in sectie...", ["search.placeholder.notebook"] = "Zoek in notitieblok...",
            ["status.saved"] = "Opgeslagen", ["status.saving"] = "Opslaan...", ["status.synced"] = "Gesynchroniseerd",
            ["status.loading"] = "Laden...", ["status.ready"] = "Gereed", ["status.readonly"] = "Alleen-lezen (update vereist)",
            ["tool.select"] = "Selecteren", ["tool.pan"] = "✋ Verschuiven", ["tool.select_pdf_text"] = "I PDF-tekst", ["tool.text"] = "T Tekst",
            ["tool.focus_pdf"] = "Focus PDF", ["tool.insert_pdf_quick"] = "+ PDF invoegen", ["tool.insert_pdf"] = "📄 PDF invoegen",
            ["tool.text_note"] = "T Tekstnotitie", ["tool.image"] = "🖼 Afbeelding...", ["tool.equation"] = "∑ Formule", ["tool.link"] = "🔗 Link...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Knipsel", ["tool.todo"] = "☑ Takenlijst", ["tool.stopwatch"] = "⏱ Stopwatch",
            ["tool.add_page_short"] = "+ Pagina", ["tool.add_section_short"] = "+ Sectie", ["tool.add_notebook_short"] = "+ Blok",
            ["tool.undo"] = "↶ Ongedaan", ["tool.redo"] = "↷ Opnieuw", ["tool.type_text"] = "T Typen", ["tool.pen"] = "✎ Pen",
            ["tool.add_page"] = "+ Pagina toevoegen", ["tool.import"] = "Importeren...", ["tool.export"] = "Exporteren...",
            ["tool.full_page"] = "⤢ Volledige pagina", ["tool.toggle_panes"] = "☰ Zijbalken", ["tool.layout"] = "⊞ Indeling ⌄",
            ["tool.format_bg"] = "Achtergrond ⌄", ["tool.zoom_in"] = "Inzoomen (+)", ["tool.zoom_out"] = "Uitzoomen (−)", ["tool.reset_view"] = "Reset (100%)",
            ["nav.open"] = "Openen", ["nav.new"] = "+ Nieuw", ["nav.new_section"] = "+  Nieuwe sectie", ["nav.settings"] = "Instellingen", ["nav.add_page"] = "Pagina toevoegen", ["nav.notebooks"] = "☰ Notitieblokken",
            ["ctx.new_section"] = "Nieuwe sectie", ["ctx.change_color"] = "Kleur wijzigen...", ["ctx.show_explorer"] = "Tonen in Verkenner",
            ["ctx.export_notebook"] = "Notitieblok exporteren...", ["ctx.rename_notebook"] = "Naam wijzigen", ["ctx.remove_list"] = "Uit lijst verwijderen",
            ["ctx.delete_notebook"] = "Bestand verwijderen", ["ctx.new_page"] = "Nieuwe pagina", ["ctx.export_section"] = "Sectie exporteren...",
            ["ctx.rename_section"] = "Sectie hernoemen", ["ctx.delete_section"] = "Sectie verwijderen", ["ctx.rename"] = "Hernoemen",
            ["ctx.duplicate"] = "Dupliceren", ["ctx.copy"] = "Kopiëren", ["ctx.cut"] = "Knippen", ["ctx.paste"] = "Plakken",
            ["ctx.export_page"] = "Pagina exporteren...", ["ctx.delete_page"] = "Pagina verwijderen", ["ctx.make_subpage"] = "Subpagina maken", ["ctx.promote_subpage"] = "Niveau omhoog",
            ["settings.title"] = "Instellingen", ["settings.subtitle"] = "Taal, thema's, achtergronden, zoeken, gebaren en updates.", ["settings.back"] = "← Terug naar notitie",
            ["settings.language.title"] = "Taal", ["settings.language.subtitle"] = "Kies de weergavetaal voor menu's, instellingen en datums.",
            ["settings.language.label"] = "Interfacetaal", ["settings.language.hint"] = "Direct toegepast zonder opnieuw op te starten.",
            ["settings.appearance.title"] = "Weergave", ["settings.appearance.subtitle"] = "Kies een thema.", ["settings.appearance.active"] = "✓ Actief",
            ["settings.layout.title"] = "Indeling", ["settings.layout.subtitle"] = "Plaats secties en pagina's onafhankelijk.",
            ["settings.layout.sections"] = "Notitieblokken & Secties", ["settings.layout.pages"] = "Paginalijst",
            ["settings.layout.left"] = "Links", ["settings.layout.right"] = "Rechts", ["settings.layout.top_tabs"] = "Tabbladen boven",
            ["settings.bg.title"] = "Standaard pagina-achtergrond", ["settings.bg.subtitle"] = "Gebruikt voor nieuwe pagina's.",
            ["settings.bg.paper_color"] = "Papierkleur", ["settings.bg.line_color"] = "Lijn- / rasterkleur",
            ["settings.bg.pattern"] = "Patroon & afstand", ["settings.bg.custom"] = "Aangepast...", ["settings.bg.none"] = "Geen",
            ["settings.bg.apply_current"] = "Toepassen op huidige pagina", ["settings.bg.reset"] = "Herstellen naar wit",
            ["settings.search.title"] = "Zoeken", ["settings.search.subtitle"] = "Handschriftherkenning bij zoeken.",
            ["settings.search.hw_title"] = "Zoeken in handschrift", ["settings.search.hw_desc"] = "Handgeschreven notities opnemen in zoekresultaten.",
            ["settings.gestures.title"] = "Pengebaren", ["settings.gestures.subtitle"] = "Snelle penacties tijdens het tekenen.",
            ["settings.gestures.scratch_title"] = "Doorhalen om te wissen", ["settings.gestures.scratch_desc"] = "Krabbel over inkt om deze te wissen.",
            ["settings.gestures.hold_title"] = "Vasthouden voor vormen", ["settings.gestures.hold_desc"] = "Teken een vorm en houd vast om strak te maken.",
            ["settings.gestures.axis_title"] = "Gescheiden X / Y scrollen", ["settings.gestures.axis_desc"] = "Vergrendel verschuiven op horizontaal of verticaal.",
            ["settings.about.title"] = "Over & Updates", ["settings.about.subtitle"] = "App-versie en automatische GitHub-updates.",
            ["settings.about.installed_version"] = "Geïnstalleerde versie", ["settings.about.installed_mode"] = "Geïnstalleerd", ["settings.about.portable_mode"] = "Portable",
            ["settings.about.installed_desc"] = "Geïnstalleerd via Setup — updates worden automatisch toegepast.", ["settings.about.portable_desc"] = "Portable-modus — downloadt het nieuwste uitvoerbare bestand.",
            ["settings.about.repo_label"] = "GitHub-repository", ["settings.about.check_updates"] = "Controleren op updates", ["settings.about.checking"] = "Controleren...",
            ["settings.about.auto_check_title"] = "Bij opstarten controleren op updates", ["settings.about.auto_check_desc"] = "Controleert op de achtergrond en vraagt voor downloaden.",
            ["widget.todo"] = "Takenlijst", ["widget.stopwatch"] = "Stopwatch", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pauze",
            ["widget.round"] = "+ Ronde", ["widget.reset"] = "↺ Reset", ["widget.save"] = "💾 Opslaan", ["widget.add_task"] = "+ Taak toevoegen..."
        },

        ["pl"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Start", ["tab.insert"] = "Wstaw", ["tab.draw"] = "Rysuj", ["tab.view"] = "Widok", ["tab.text"] = "Tekst",
            ["search.page"] = "Strona", ["search.section"] = "Sekcja", ["search.notebook"] = "Notes",
            ["search.placeholder.page"] = "Szukaj na stronie...", ["search.placeholder.section"] = "Szukaj w sekcji...", ["search.placeholder.notebook"] = "Szukaj w notesie...",
            ["status.saved"] = "Zapisano", ["status.saving"] = "Zapisywanie...", ["status.synced"] = "Zsynchronizowano",
            ["status.loading"] = "Ładowanie...", ["status.ready"] = "Gotowe", ["status.readonly"] = "Tylko do odczytu (wymagana aktualizacja)",
            ["tool.select"] = "Zaznacz", ["tool.pan"] = "✋ Przesuń", ["tool.select_pdf_text"] = "I Tekst PDF", ["tool.text"] = "T Tekst",
            ["tool.focus_pdf"] = "Skup PDF", ["tool.insert_pdf_quick"] = "+ Wstaw PDF", ["tool.insert_pdf"] = "📄 Wstaw PDF",
            ["tool.text_note"] = "T Notatka", ["tool.image"] = "🖼 Obraz...", ["tool.equation"] = "∑ Równanie", ["tool.link"] = "🔗 Link...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Wycinek", ["tool.todo"] = "☑ Lista zadań", ["tool.stopwatch"] = "⏱ Stoper",
            ["tool.add_page_short"] = "+ Strona", ["tool.add_section_short"] = "+ Sekcja", ["tool.add_notebook_short"] = "+ Notes",
            ["tool.undo"] = "↶ Cofnij", ["tool.redo"] = "↷ Ponów", ["tool.type_text"] = "T Pisz tekst", ["tool.pen"] = "✎ Pióro",
            ["tool.add_page"] = "+ Dodaj stronę", ["tool.import"] = "Importuj...", ["tool.export"] = "Eksportuj...",
            ["tool.full_page"] = "⤢ Pełna strona", ["tool.toggle_panes"] = "☰ Panele", ["tool.layout"] = "⊞ Układ ⌄",
            ["tool.format_bg"] = "Tło ⌄", ["tool.zoom_in"] = "Powiększ (+)", ["tool.zoom_out"] = "Pomniejsz (−)", ["tool.reset_view"] = "Widok 100%",
            ["nav.open"] = "Otwórz", ["nav.new"] = "+ Nowy", ["nav.new_section"] = "+  Nowa sekcja", ["nav.settings"] = "Ustawienia", ["nav.add_page"] = "Dodaj stronę", ["nav.notebooks"] = "☰ Notesy",
            ["ctx.new_section"] = "Nowa sekcja", ["ctx.change_color"] = "Zmień kolor...", ["ctx.show_explorer"] = "Pokaż w Eksploratorze",
            ["ctx.export_notebook"] = "Eksportuj notes...", ["ctx.rename_notebook"] = "Zmień nazwę", ["ctx.remove_list"] = "Usuń z listy",
            ["ctx.delete_notebook"] = "Usuń plik notesu", ["ctx.new_page"] = "Nowa strona", ["ctx.export_section"] = "Eksportuj sekcję...",
            ["ctx.rename_section"] = "Zmień nazwę sekcji", ["ctx.delete_section"] = "Usuń sekcję", ["ctx.rename"] = "Zmień nazwę",
            ["ctx.duplicate"] = "Duplikuj", ["ctx.copy"] = "Kopiuj", ["ctx.cut"] = "Wytnij", ["ctx.paste"] = "Wklej",
            ["ctx.export_page"] = "Eksportuj stronę...", ["ctx.delete_page"] = "Usuń stronę", ["ctx.make_subpage"] = "Utwórz podstronę", ["ctx.promote_subpage"] = "Podnieś poziom",
            ["settings.title"] = "Ustawienia", ["settings.subtitle"] = "Język, motywy, tło, wyszukiwanie, gesty i aktualizacje.", ["settings.back"] = "← Wróć do notatki",
            ["settings.language.title"] = "Język", ["settings.language.subtitle"] = "Wybierz język interfejsu i dat.",
            ["settings.language.label"] = "Język interfejsu", ["settings.language.hint"] = "Działa natychmiast bez ponownego uruchamiania.",
            ["settings.appearance.title"] = "Wygląd", ["settings.appearance.subtitle"] = "Wybierz motyw.", ["settings.appearance.active"] = "✓ Aktywny",
            ["settings.layout.title"] = "Układ", ["settings.layout.subtitle"] = "Ustaw położenie sekcji i stron niezależnie.",
            ["settings.layout.sections"] = "Notesy i Sekcje", ["settings.layout.pages"] = "Lista stron",
            ["settings.layout.left"] = "Lewo", ["settings.layout.right"] = "Prawo", ["settings.layout.top_tabs"] = "Karty na górze",
            ["settings.bg.title"] = "Domyślne tło strony", ["settings.bg.subtitle"] = "Używane dla nowych stron.",
            ["settings.bg.paper_color"] = "Kolor papieru", ["settings.bg.line_color"] = "Kolor linii / siatki",
            ["settings.bg.pattern"] = "Wzór i odstęp", ["settings.bg.custom"] = "Własny...", ["settings.bg.none"] = "Brak",
            ["settings.bg.apply_current"] = "Zastosuj do bieżącej strony", ["settings.bg.reset"] = "Przywróć czystą biel",
            ["settings.search.title"] = "Wyszukiwanie", ["settings.search.subtitle"] = "Rozpoznawanie pisma ręcznego.",
            ["settings.search.hw_title"] = "Szukaj w piśmie ręcznym", ["settings.search.hw_desc"] = "Uwzględnij notatki odręczne w wynikach.",
            ["settings.gestures.title"] = "Gesty pióra", ["settings.gestures.subtitle"] = "Szybkie akcje podczas rysowania.",
            ["settings.gestures.scratch_title"] = "Zamaż, aby wymazać", ["settings.gestures.scratch_desc"] = "Zamaż pismo piórem, aby je usunąć.",
            ["settings.gestures.hold_title"] = "Przytrzymaj dla kształtu", ["settings.gestures.hold_desc"] = "Narysuj kształt i przytrzymaj, aby go wyrównać.",
            ["settings.gestures.axis_title"] = "Oddzielne przewijanie X / Y", ["settings.gestures.axis_desc"] = "Blokuj przesuwanie w pionie lub poziomie.",
            ["settings.about.title"] = "O programie i Aktualizacje", ["settings.about.subtitle"] = "Wersja aplikacji i aktualizacje GitHub.",
            ["settings.about.installed_version"] = "Zainstalowana wersja", ["settings.about.installed_mode"] = "Zainstalowano", ["settings.about.portable_mode"] = "Przenośna",
            ["settings.about.installed_desc"] = "Zainstalowano przez instalator — automatyczne aktualizacje.", ["settings.about.portable_desc"] = "Tryb przenośny — pobiera najnowszy plik przenośny.",
            ["settings.about.repo_label"] = "Repozytorium GitHub", ["settings.about.check_updates"] = "Sprawdź aktualizacje", ["settings.about.checking"] = "Sprawdzanie...",
            ["settings.about.auto_check_title"] = "Sprawdzaj aktualizacje przy starcie", ["settings.about.auto_check_desc"] = "Sprawdza w tle i zawsze pyta przed pobraniem.",
            ["widget.todo"] = "Lista zadań", ["widget.stopwatch"] = "Stoper", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pauza",
            ["widget.round"] = "+ Runda", ["widget.reset"] = "↺ Reset", ["widget.save"] = "💾 Zapisz", ["widget.add_task"] = "+ Dodaj zadanie..."
        },

        ["sv"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Start", ["tab.insert"] = "Infoga", ["tab.draw"] = "Rita", ["tab.view"] = "Visa", ["tab.text"] = "Text",
            ["search.page"] = "Sida", ["search.section"] = "Avsnitt", ["search.notebook"] = "Anteckningsbok",
            ["search.placeholder.page"] = "Sök på sidan...", ["search.placeholder.section"] = "Sök i avsnittet...", ["search.placeholder.notebook"] = "Sök i anteckningsboken...",
            ["status.saved"] = "Sparad", ["status.saving"] = "Sparar...", ["status.synced"] = "Synkroniserad",
            ["status.loading"] = "Laddar...", ["status.ready"] = "Klar", ["status.readonly"] = "Skrivskyddad (uppdatering krävs)",
            ["tool.select"] = "Markera", ["tool.pan"] = "✋ Panorera", ["tool.select_pdf_text"] = "I PDF-text", ["tool.text"] = "T Text",
            ["tool.focus_pdf"] = "Fokusera PDF", ["tool.insert_pdf_quick"] = "+ Infoga PDF", ["tool.insert_pdf"] = "📄 Infoga PDF",
            ["tool.text_note"] = "T Textruta", ["tool.image"] = "🖼 Bild...", ["tool.equation"] = "∑ Ekvation", ["tool.link"] = "🔗 Länk...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Urklipp", ["tool.todo"] = "☑ Att göra", ["tool.stopwatch"] = "⏱ Stoppur",
            ["tool.add_page_short"] = "+ Sida", ["tool.add_section_short"] = "+ Avsnitt", ["tool.add_notebook_short"] = "+ Bok",
            ["tool.undo"] = "↶ Ångra", ["tool.redo"] = "↷ Gör om", ["tool.type_text"] = "T Skriv text", ["tool.pen"] = "✎ Penna",
            ["tool.add_page"] = "+ Lägg till sida", ["tool.import"] = "Importera...", ["tool.export"] = "Exportera...",
            ["tool.full_page"] = "⤢ Helsida", ["tool.toggle_panes"] = "☰ Paneler", ["tool.layout"] = "⊞ Layout ⌄",
            ["tool.format_bg"] = "Bakgrund ⌄", ["tool.zoom_in"] = "Zooma in (+)", ["tool.zoom_out"] = "Zooma ut (−)", ["tool.reset_view"] = "Återställ (100%)",
            ["nav.open"] = "Öppna", ["nav.new"] = "+ Ny", ["nav.new_section"] = "+  Nytt avsnitt", ["nav.settings"] = "Inställningar", ["nav.add_page"] = "Lägg till sida", ["nav.notebooks"] = "☰ Anteckningsböcker",
            ["ctx.new_section"] = "Nytt avsnitt", ["ctx.change_color"] = "Ändra färg...", ["ctx.show_explorer"] = "Visa i Utforskaren",
            ["ctx.export_notebook"] = "Exportera bok...", ["ctx.rename_notebook"] = "Byt namn", ["ctx.remove_list"] = "Ta bort från listan",
            ["ctx.delete_notebook"] = "Radera fil", ["ctx.new_page"] = "Ny sida", ["ctx.export_section"] = "Exportera avsnitt...",
            ["ctx.rename_section"] = "Byt namn på avsnitt", ["ctx.delete_section"] = "Radera avsnitt", ["ctx.rename"] = "Byt namn",
            ["ctx.duplicate"] = "Duplicera", ["ctx.copy"] = "Kopiera", ["ctx.cut"] = "Klipp ut", ["ctx.paste"] = "Klistra in",
            ["ctx.export_page"] = "Exportera sida...", ["ctx.delete_page"] = "Radera sida", ["ctx.make_subpage"] = "Gör till undersida", ["ctx.promote_subpage"] = "Flytta upp nivå",
            ["settings.title"] = "Inställningar", ["settings.subtitle"] = "Språk, teman, bakgrunder, sökning, gester och uppdateringar.", ["settings.back"] = "← Tillbaka till anteckning",
            ["settings.language.title"] = "Språk", ["settings.language.subtitle"] = "Välj språk för menyer, inställningar och datum.",
            ["settings.language.label"] = "Visningsspråk", ["settings.language.hint"] = "Tillämpas direkt utan omstart.",
            ["settings.appearance.title"] = "Utseende", ["settings.appearance.subtitle"] = "Välj ett tema.", ["settings.appearance.active"] = "✓ Aktivt",
            ["settings.layout.title"] = "Layout", ["settings.layout.subtitle"] = "Placera avsnitt och sidor oberoende.",
            ["settings.layout.sections"] = "Böcker & Avsnitt", ["settings.layout.pages"] = "Sidlista",
            ["settings.layout.left"] = "Vänster", ["settings.layout.right"] = "Höger", ["settings.layout.top_tabs"] = "Flikar upptill",
            ["settings.bg.title"] = "Standardbakgrund", ["settings.bg.subtitle"] = "Används för nya sidor.",
            ["settings.bg.paper_color"] = "Pappersfärg", ["settings.bg.line_color"] = "Linje- / rutnätsfärg",
            ["settings.bg.pattern"] = "Mönster & avstånd", ["settings.bg.custom"] = "Anpassad...", ["settings.bg.none"] = "Ingen",
            ["settings.bg.apply_current"] = "Tillämpa på aktuell sida", ["settings.bg.reset"] = "Återställ till vitt",
            ["settings.search.title"] = "Sök", ["settings.search.subtitle"] = "Handstilsigenkänning i sökning.",
            ["settings.search.hw_title"] = "Sök i handskrift", ["settings.search.hw_desc"] = "Inkludera handskrivna anteckningar i sökresultat.",
            ["settings.gestures.title"] = "Penngester", ["settings.gestures.subtitle"] = "Snabbåtgärder när du ritar.",
            ["settings.gestures.scratch_title"] = "Stryk över för att radera", ["settings.gestures.scratch_desc"] = "Kludda över bläck för att sudda ut det.",
            ["settings.gestures.hold_title"] = "Håll för att fästa form", ["settings.gestures.hold_desc"] = "Rita en form och håll kvar för att räta upp den.",
            ["settings.gestures.axis_title"] = "Separat X / Y-skrollning", ["settings.gestures.axis_desc"] = "Lås panorering till horisontellt eller vertikalt.",
            ["settings.about.title"] = "Om & Uppdateringar", ["settings.about.subtitle"] = "Appversion och automatiska GitHub-uppdateringar.",
            ["settings.about.installed_version"] = "Installerad version", ["settings.about.installed_mode"] = "Installerad", ["settings.about.portable_mode"] = "Portabel",
            ["settings.about.installed_desc"] = "Installerad via Setup — uppdateras automatiskt.", ["settings.about.portable_desc"] = "Portabelt läge — laddar ned senaste portabla filen.",
            ["settings.about.repo_label"] = "GitHub-arkiv", ["settings.about.check_updates"] = "Sök efter uppdateringar", ["settings.about.checking"] = "Söker...",
            ["settings.about.auto_check_title"] = "Sök efter uppdateringar vid start", ["settings.about.auto_check_desc"] = "Söker i bakgrunden och frågar alltid före nedladdning.",
            ["widget.todo"] = "Att göra", ["widget.stopwatch"] = "Stoppur", ["widget.start"] = "▶ Starta", ["widget.pause"] = "⏸ Pausa",
            ["widget.round"] = "+ Varv", ["widget.reset"] = "↺ Nollställ", ["widget.save"] = "💾 Spara", ["widget.add_task"] = "+ Lägg till uppgift..."
        },

        ["nb"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Hjem", ["tab.insert"] = "Sett inn", ["tab.draw"] = "Tegn", ["tab.view"] = "Visning", ["tab.text"] = "Tekst",
            ["search.page"] = "Side", ["search.section"] = "Inndeling", ["search.notebook"] = "Notatblokk",
            ["search.placeholder.page"] = "Søk på siden...", ["search.placeholder.section"] = "Søk i inndelingen...", ["search.placeholder.notebook"] = "Søk i notatblokken...",
            ["status.saved"] = "Lagret", ["status.saving"] = "Lagrer...", ["status.synced"] = "Synkronisert",
            ["status.loading"] = "Laster...", ["status.ready"] = "Klar", ["status.readonly"] = "Skrivebeskyttet (oppdatering kreves)",
            ["tool.select"] = "Velg", ["tool.pan"] = "✋ Panorer", ["tool.select_pdf_text"] = "I PDF-tekst", ["tool.text"] = "T Tekst",
            ["tool.focus_pdf"] = "Fokuser PDF", ["tool.insert_pdf_quick"] = "+ Sett inn PDF", ["tool.insert_pdf"] = "📄 Sett inn PDF",
            ["tool.text_note"] = "T Tekstnotat", ["tool.image"] = "🖼 Bilde...", ["tool.equation"] = "∑ Ligning", ["tool.link"] = "🔗 Lenke...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Utklipp", ["tool.todo"] = "☑ Gjøremål", ["tool.stopwatch"] = "⏱ Stoppeklokke",
            ["tool.add_page_short"] = "+ Side", ["tool.add_section_short"] = "+ Inndeling", ["tool.add_notebook_short"] = "+ Blokk",
            ["tool.undo"] = "↶ Angre", ["tool.redo"] = "↷ Gjør om", ["tool.type_text"] = "T Skriv tekst", ["tool.pen"] = "✎ Penn",
            ["tool.add_page"] = "+ Legg til side", ["tool.import"] = "Importer...", ["tool.export"] = "Eksporter...",
            ["tool.full_page"] = "⤢ Fullside", ["tool.toggle_panes"] = "☰ Paneler", ["tool.layout"] = "⊞ Oppsett ⌄",
            ["tool.format_bg"] = "Bakgrunn ⌄", ["tool.zoom_in"] = "Zoom inn (+)", ["tool.zoom_out"] = "Zoom ut (−)", ["tool.reset_view"] = "Tilbakestill (100%)",
            ["nav.open"] = "Åpne", ["nav.new"] = "+ Ny", ["nav.new_section"] = "+  Ny inndeling", ["nav.settings"] = "Innstillinger", ["nav.add_page"] = "Legg til side", ["nav.notebooks"] = "☰ Notatblokker",
            ["ctx.new_section"] = "Ny inndeling", ["ctx.change_color"] = "Endre farge...", ["ctx.show_explorer"] = "Vis i Utforsker",
            ["ctx.export_notebook"] = "Eksporter blokk...", ["ctx.rename_notebook"] = "Gi nytt navn", ["ctx.remove_list"] = "Fjern fra liste",
            ["ctx.delete_notebook"] = "Slett fil", ["ctx.new_page"] = "Ny side", ["ctx.export_section"] = "Eksporter inndeling...",
            ["ctx.rename_section"] = "Gi inndeling nytt navn", ["ctx.delete_section"] = "Slett inndeling", ["ctx.rename"] = "Gi nytt navn",
            ["ctx.duplicate"] = "Dupliser", ["ctx.copy"] = "Kopier", ["ctx.cut"] = "Klipp ut", ["ctx.paste"] = "Lim inn",
            ["ctx.export_page"] = "Eksporter side...", ["ctx.delete_page"] = "Slett side", ["ctx.make_subpage"] = "Gjør til underside", ["ctx.promote_subpage"] = "Hev nivå",
            ["settings.title"] = "Innstillinger", ["settings.subtitle"] = "Språk, temaer, bakgrunn, søk, bevegelser og oppdateringer.", ["settings.back"] = "← Tilbake til notat",
            ["settings.language.title"] = "Språk", ["settings.language.subtitle"] = "Velg språk for menyer, innstillinger og datoer.",
            ["settings.language.label"] = "Visningsspråk", ["settings.language.hint"] = "Trer i kraft umiddelbart uten omstart.",
            ["settings.appearance.title"] = "Utseende", ["settings.appearance.subtitle"] = "Velg et tema.", ["settings.appearance.active"] = "✓ Aktivt",
            ["settings.layout.title"] = "Oppsett", ["settings.layout.subtitle"] = "Plasser inndelinger og sider uavhengig.",
            ["settings.layout.sections"] = "Notatblokker & Inndelinger", ["settings.layout.pages"] = "Sideliste",
            ["settings.layout.left"] = "Venstre", ["settings.layout.right"] = "Høyre", ["settings.layout.top_tabs"] = "Faner øverst",
            ["settings.bg.title"] = "Standard sidebakgrunn", ["settings.bg.subtitle"] = "Brukes for nye sider.",
            ["settings.bg.paper_color"] = "Papirfarge", ["settings.bg.line_color"] = "Linje- / rutenettfarge",
            ["settings.bg.pattern"] = "Mønster & avstand", ["settings.bg.custom"] = "Egendefinert...", ["settings.bg.none"] = "Ingen",
            ["settings.bg.apply_current"] = "Bruk på gjeldende side", ["settings.bg.reset"] = "Tilbakestill til hvitt",
            ["settings.search.title"] = "Søk", ["settings.search.subtitle"] = "Håndskriftgjenkjenning i søk.",
            ["settings.search.hw_title"] = "Søk i håndskrift", ["settings.search.hw_desc"] = "Ta med håndskrevne notater i søkeresultater.",
            ["settings.gestures.title"] = "Pennebevegelser", ["settings.gestures.subtitle"] = "Hurtighandlinger mens du tegner.",
            ["settings.gestures.scratch_title"] = "Skrible for å slette", ["settings.gestures.scratch_desc"] = "Skrible over blekk for å viske det ut.",
            ["settings.gestures.hold_title"] = "Hold for å rette form", ["settings.gestures.hold_desc"] = "Tegn en form og hold for å rette den opp.",
            ["settings.gestures.axis_title"] = "Separat X / Y-rulling", ["settings.gestures.axis_desc"] = "Lås panorering til vannrett eller loddrett.",
            ["settings.about.title"] = "Om & Oppdateringer", ["settings.about.subtitle"] = "Appversjon og automatiske GitHub-oppdateringer.",
            ["settings.about.installed_version"] = "Installert versjon", ["settings.about.installed_mode"] = "Installert", ["settings.about.portable_mode"] = "Portabel",
            ["settings.about.installed_desc"] = "Installert via Setup — oppdateres automatisk.", ["settings.about.portable_desc"] = "Portabel modus — laster ned nyeste portable fil.",
            ["settings.about.repo_label"] = "GitHub-repositorium", ["settings.about.check_updates"] = "Se etter oppdateringer", ["settings.about.checking"] = "Sjekker...",
            ["settings.about.auto_check_title"] = "Se etter oppdateringer ved oppstart", ["settings.about.auto_check_desc"] = "Sjekker i bakgrunnen og spør alltid før nedlasting.",
            ["widget.todo"] = "Gjøremålsliste", ["widget.stopwatch"] = "Stoppeklokke", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pause",
            ["widget.round"] = "+ Runde", ["widget.reset"] = "↺ Nullstill", ["widget.save"] = "💾 Lagre", ["widget.add_task"] = "+ Legg til oppgave..."
        },

        ["da"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Hjem", ["tab.insert"] = "Indsæt", ["tab.draw"] = "Tegn", ["tab.view"] = "Vis", ["tab.text"] = "Tekst",
            ["search.page"] = "Side", ["search.section"] = "Sektion", ["search.notebook"] = "Notesbog",
            ["search.placeholder.page"] = "Søg på siden...", ["search.placeholder.section"] = "Søg i sektionen...", ["search.placeholder.notebook"] = "Søg i notesbogen...",
            ["status.saved"] = "Gemt", ["status.saving"] = "Gemmer...", ["status.synced"] = "Synkroniseret",
            ["status.loading"] = "Indlæser...", ["status.ready"] = "Klar", ["status.readonly"] = "Skrivebeskyttet (opdatering påkrævet)",
            ["tool.select"] = "Vælg", ["tool.pan"] = "✋ Panorer", ["tool.select_pdf_text"] = "I PDF-tekst", ["tool.text"] = "T Tekst",
            ["tool.focus_pdf"] = "Fokuser PDF", ["tool.insert_pdf_quick"] = "+ Indsæt PDF", ["tool.insert_pdf"] = "📄 Indsæt PDF",
            ["tool.text_note"] = "T Tekstnote", ["tool.image"] = "🖼 Billede...", ["tool.equation"] = "∑ Ligning", ["tool.link"] = "🔗 Link...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Udklip", ["tool.todo"] = "☑ Opgaveliste", ["tool.stopwatch"] = "⏱ Stopur",
            ["tool.add_page_short"] = "+ Side", ["tool.add_section_short"] = "+ Sektion", ["tool.add_notebook_short"] = "+ Notesbog",
            ["tool.undo"] = "↶ Fortryd", ["tool.redo"] = "↷ Annuller fortryd", ["tool.type_text"] = "T Skriv tekst", ["tool.pen"] = "✎ Pen",
            ["tool.add_page"] = "+ Tilføj side", ["tool.import"] = "Importer...", ["tool.export"] = "Eksporter...",
            ["tool.full_page"] = "⤢ Fuld side", ["tool.toggle_panes"] = "☰ Paneler", ["tool.layout"] = "⊞ Layout ⌄",
            ["tool.format_bg"] = "Baggrund ⌄", ["tool.zoom_in"] = "Zoom ind (+)", ["tool.zoom_out"] = "Zoom ud (−)", ["tool.reset_view"] = "Nulstil (100%)",
            ["nav.open"] = "Åbn", ["nav.new"] = "+ Ny", ["nav.new_section"] = "+  Ny sektion", ["nav.settings"] = "Indstillinger", ["nav.add_page"] = "Tilføj side", ["nav.notebooks"] = "☰ Notesbøger",
            ["ctx.new_section"] = "Ny sektion", ["ctx.change_color"] = "Skift farve...", ["ctx.show_explorer"] = "Vis i Stifinder",
            ["ctx.export_notebook"] = "Eksporter notesbog...", ["ctx.rename_notebook"] = "Omdøb", ["ctx.remove_list"] = "Fjern fra liste",
            ["ctx.delete_notebook"] = "Slet fil", ["ctx.new_page"] = "Ny side", ["ctx.export_section"] = "Eksporter sektion...",
            ["ctx.rename_section"] = "Omdøb sektion", ["ctx.delete_section"] = "Slet sektion", ["ctx.rename"] = "Omdøb",
            ["ctx.duplicate"] = "Dupliker", ["ctx.copy"] = "Kopier", ["ctx.cut"] = "Klip", ["ctx.paste"] = "Sæt ind",
            ["ctx.export_page"] = "Eksporter side...", ["ctx.delete_page"] = "Slet side", ["ctx.make_subpage"] = "Gør til underside", ["ctx.promote_subpage"] = "Hæv niveau",
            ["settings.title"] = "Indstillinger", ["settings.subtitle"] = "Sprog, temaer, baggrund, søgning, bevægelser og opdateringer.", ["settings.back"] = "← Tilbage til note",
            ["settings.language.title"] = "Sprog", ["settings.language.subtitle"] = "Vælg sprog for menuer, indstillinger og datoer.",
            ["settings.language.label"] = "Visningssprog", ["settings.language.hint"] = "Træder i kraft med det samme uden genstart.",
            ["settings.appearance.title"] = "Udseende", ["settings.appearance.subtitle"] = "Vælg et tema.", ["settings.appearance.active"] = "✓ Aktiv",
            ["settings.layout.title"] = "Layout", ["settings.layout.subtitle"] = "Placer sektioner og sider uafhængigt.",
            ["settings.layout.sections"] = "Notesbøger & Sektioner", ["settings.layout.pages"] = "Sideliste",
            ["settings.layout.left"] = "Venstre", ["settings.layout.right"] = "Højre", ["settings.layout.top_tabs"] = "Faner øverst",
            ["settings.bg.title"] = "Standard sidebaggrund", ["settings.bg.subtitle"] = "Bruges til nye sider.",
            ["settings.bg.paper_color"] = "Papirfarve", ["settings.bg.line_color"] = "Linje- / gitterfarve",
            ["settings.bg.pattern"] = "Mønster & afstand", ["settings.bg.custom"] = "Tilpasset...", ["settings.bg.none"] = "Ingen",
            ["settings.bg.apply_current"] = "Anvend på aktuel side", ["settings.bg.reset"] = "Nulstil til hvid",
            ["settings.search.title"] = "Søgning", ["settings.search.subtitle"] = "Håndskriftsgenkendelse i søgning.",
            ["settings.search.hw_title"] = "Søg i håndskrift", ["settings.search.hw_desc"] = "Medtag håndskrevne noter i søgeresultater.",
            ["settings.gestures.title"] = "Pennebevægelser", ["settings.gestures.subtitle"] = "Hurtige handlinger mens du tegner.",
            ["settings.gestures.scratch_title"] = "Kradse ud for at slette", ["settings.gestures.scratch_desc"] = "Skribl over blæk for at slette det.",
            ["settings.gestures.hold_title"] = "Hold for at rette form", ["settings.gestures.hold_desc"] = "Tegn en form og hold for at rette den til.",
            ["settings.gestures.axis_title"] = "Separat X / Y-rulning", ["settings.gestures.axis_desc"] = "Lås panorering til vandret eller lodret.",
            ["settings.about.title"] = "Om & Opdateringer", ["settings.about.subtitle"] = "Appversion og automatiske GitHub-opdateringer.",
            ["settings.about.installed_version"] = "Installeret version", ["settings.about.installed_mode"] = "Installeret", ["settings.about.portable_mode"] = "Portabel",
            ["settings.about.installed_desc"] = "Installeret via Setup — opdaterer automatisk.", ["settings.about.portable_desc"] = "Portabel tilstand — henter nyeste portable fil.",
            ["settings.about.repo_label"] = "GitHub-arkiv", ["settings.about.check_updates"] = "Søg efter opdateringer", ["settings.about.checking"] = "Søger...",
            ["settings.about.auto_check_title"] = "Søg efter opdateringer ved opstart", ["settings.about.auto_check_desc"] = "Tjekker i baggrunden og spørger altid før download.",
            ["widget.todo"] = "Opgaveliste", ["widget.stopwatch"] = "Stopur", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pause",
            ["widget.round"] = "+ Runde", ["widget.reset"] = "↺ Nulstil", ["widget.save"] = "💾 Gem", ["widget.add_task"] = "+ Tilføj opgave..."
        },

        ["fi"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Aloitus", ["tab.insert"] = "Lisää", ["tab.draw"] = "Piirrä", ["tab.view"] = "Näytä", ["tab.text"] = "Teksti",
            ["search.page"] = "Sivu", ["search.section"] = "Osio", ["search.notebook"] = "Muistikirja",
            ["search.placeholder.page"] = "Hae sivulta (PDF, teksti & käsinkirjoitus)...",
            ["search.placeholder.section"] = "Hae osiosta...", ["search.placeholder.notebook"] = "Hae muistikirjasta...",
            ["status.saved"] = "Tallennettu", ["status.saving"] = "Tallennetaan...", ["status.synced"] = "Synkronoitu",
            ["status.loading"] = "Ladataan...", ["status.ready"] = "Valmis", ["status.readonly"] = "Vain luku (päivitys vaaditaan)",
            ["tool.select"] = "Valitse", ["tool.pan"] = "✋ Vieritä", ["tool.select_pdf_text"] = "I PDF-teksti", ["tool.text"] = "T Teksti",
            ["tool.focus_pdf"] = "Kohdista PDF", ["tool.insert_pdf_quick"] = "+ Lisää PDF", ["tool.insert_pdf"] = "📄 Lisää PDF",
            ["tool.text_note"] = "T Tekstimuistiinpano", ["tool.image"] = "🖼 Kuva...", ["tool.equation"] = "∑ Kaava", ["tool.link"] = "🔗 Linkki...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Kuvakaappaus", ["tool.todo"] = "☑ Tehtävälista", ["tool.stopwatch"] = "⏱ Sekuntikello",
            ["tool.add_page_short"] = "+ Sivu", ["tool.add_section_short"] = "+ Osio", ["tool.add_notebook_short"] = "+ Muistikirja",
            ["tool.undo"] = "↶ Kumoa", ["tool.redo"] = "↷ Tee uudelleen", ["tool.type_text"] = "T Kirjoita", ["tool.pen"] = "✎ Kynä",
            ["tool.add_page"] = "+ Lisää sivu", ["tool.import"] = "Tuo...", ["tool.export"] = "Vie...",
            ["tool.full_page"] = "⤢ Koko sivu", ["tool.toggle_panes"] = "☰ Sivupalkit", ["tool.layout"] = "⊞ Asettelu ⌄",
            ["tool.format_bg"] = "Tausta ⌄", ["tool.zoom_in"] = "Lähennä (+)", ["tool.zoom_out"] = "Loitonna (−)", ["tool.reset_view"] = "Palauta (100%)",
            ["nav.open"] = "Avaa", ["nav.new"] = "+ Uusi", ["nav.new_section"] = "+  Uusi osio", ["nav.settings"] = "Asetukset", ["nav.add_page"] = "Lisää sivu", ["nav.notebooks"] = "☰ Muistikirjat",
            ["ctx.new_section"] = "Uusi osio", ["ctx.change_color"] = "Vaihda väriä...", ["ctx.show_explorer"] = "Näytä Resurssienhallinnassa",
            ["ctx.export_notebook"] = "Vie muistikirja...", ["ctx.rename_notebook"] = "Nimeä uudelleen", ["ctx.remove_list"] = "Poista luettelosta",
            ["ctx.delete_notebook"] = "Poista tiedosto", ["ctx.new_page"] = "Uusi sivu", ["ctx.export_section"] = "Vie osio...",
            ["ctx.rename_section"] = "Nimeä osio uudelleen", ["ctx.delete_section"] = "Poista osio", ["ctx.rename"] = "Nimeä uudelleen",
            ["ctx.duplicate"] = "Monista", ["ctx.copy"] = "Kopioi", ["ctx.cut"] = "Leikkaa", ["ctx.paste"] = "Liitä",
            ["ctx.export_page"] = "Vie sivu...", ["ctx.delete_page"] = "Poista sivu", ["ctx.make_subpage"] = "Tee alasivuksi", ["ctx.promote_subpage"] = "Nosta tasoa",
            ["settings.title"] = "Asetukset", ["settings.subtitle"] = "Kieli, teemat, taustat, haku, eleet ja päivitykset.", ["settings.back"] = "← Takaisin muistiinpanoon",
            ["settings.language.title"] = "Kieli", ["settings.language.subtitle"] = "Valitse käyttöliittymän ja päivämäärien kieli.",
            ["settings.language.label"] = "Käyttöliittymän kieli", ["settings.language.hint"] = "Tulee käyttöön heti ilman uudelleenkäynnistystä.",
            ["settings.appearance.title"] = "Ulkoasu", ["settings.appearance.subtitle"] = "Valitse teema.", ["settings.appearance.active"] = "✓ Käytössä",
            ["settings.layout.title"] = "Asettelu", ["settings.layout.subtitle"] = "Sijoita osiot ja sivut vapaasti.",
            ["settings.layout.sections"] = "Muistikirjat & Osiot", ["settings.layout.pages"] = "Sivuluettelo",
            ["settings.layout.left"] = "Vasen", ["settings.layout.right"] = "Oikea", ["settings.layout.top_tabs"] = "Välilehdet ylhäällä",
            ["settings.bg.title"] = "Oletussivun tausta", ["settings.bg.subtitle"] = "Käytetään uusilla sivuilla.",
            ["settings.bg.paper_color"] = "Paperin väri", ["settings.bg.line_color"] = "Viivojen / ruudukon väri",
            ["settings.bg.pattern"] = "Kuvio ja väli", ["settings.bg.custom"] = "Mukautettu...", ["settings.bg.none"] = "Ei mitään",
            ["settings.bg.apply_current"] = "Käytä nykyiselle sivulle", ["settings.bg.reset"] = "Palauta puhtaan valkoiseksi",
            ["settings.search.title"] = "Haku", ["settings.search.subtitle"] = "Käsinkirjoituksen tunnistus haussa.",
            ["settings.search.hw_title"] = "Hae käsinkirjoituksesta", ["settings.search.hw_desc"] = "Sisällytä käsinkirjoitetut muistiinpanot hakutuloksiin.",
            ["settings.gestures.title"] = "Kynäeleet", ["settings.gestures.subtitle"] = "Pikatoiminnot piirtäessä.",
            ["settings.gestures.scratch_title"] = "Pyyhi yli vetämällä", ["settings.gestures.scratch_desc"] = "Suttaa musteen yli poistaaksesi sen.",
            ["settings.gestures.hold_title"] = "Pidä paikallaan muotoon", ["settings.gestures.hold_desc"] = "Piirrä muoto ja pidä hetki siistiäksesi sen.",
            ["settings.gestures.axis_title"] = "Erillinen X / Y-vieritys", ["settings.gestures.axis_desc"] = "Lukitse vieritys vaaka- tai pystysuuntaan.",
            ["settings.about.title"] = "Tietoja & Päivitykset", ["settings.about.subtitle"] = "Sovelluksen versio ja GitHub-päivitykset.",
            ["settings.about.installed_version"] = "Asennettu versio", ["settings.about.installed_mode"] = "Asennettu", ["settings.about.portable_mode"] = "Kannettava",
            ["settings.about.installed_desc"] = "Asennettu asennusohjelmalla — päivittyy automaattisesti.", ["settings.about.portable_desc"] = "Kannettava tila — lataa uusimman kannettavan tiedoston.",
            ["settings.about.repo_label"] = "GitHub-arkisto", ["settings.about.check_updates"] = "Tarkista päivitykset", ["settings.about.checking"] = "Tarkistetaan...",
            ["settings.about.auto_check_title"] = "Tarkista päivitykset käynnistyksessä", ["settings.about.auto_check_desc"] = "Tarkistaa taustalla ja kysyy aina ennen lataamista.",
            ["widget.todo"] = "Tehtävälista", ["widget.stopwatch"] = "Sekuntikello", ["widget.start"] = "▶ Käynnistä", ["widget.pause"] = "⏸ Tauko",
            ["widget.round"] = "+ Kierros", ["widget.reset"] = "↺ Nollaa", ["widget.save"] = "💾 Tallenna", ["widget.add_task"] = "+ Lisää tehtävä..."
        },

        ["cs"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "Domů", ["tab.insert"] = "Vložit", ["tab.draw"] = "Kreslit", ["tab.view"] = "Zobrazení", ["tab.text"] = "Text",
            ["search.page"] = "Stránka", ["search.section"] = "Oddíl", ["search.notebook"] = "Poznámkový blok",
            ["search.placeholder.page"] = "Hledat na stránce...", ["search.placeholder.section"] = "Hledat v oddílu...", ["search.placeholder.notebook"] = "Hledat v bloku...",
            ["status.saved"] = "Uloženo", ["status.saving"] = "Ukládání...", ["status.synced"] = "Synchronizováno",
            ["status.loading"] = "Načítání...", ["status.ready"] = "Připraveno", ["status.readonly"] = "Jen pro čtení (vyžadována aktualizace)",
            ["tool.select"] = "Vybrat", ["tool.pan"] = "✋ Posun", ["tool.select_pdf_text"] = "I Text PDF", ["tool.text"] = "T Text",
            ["tool.focus_pdf"] = "Zaměřit PDF", ["tool.insert_pdf_quick"] = "+ Vložit PDF", ["tool.insert_pdf"] = "📄 Vložit PDF",
            ["tool.text_note"] = "T Textová poznámka", ["tool.image"] = "🖼 Obrázek...", ["tool.equation"] = "∑ Rovnice", ["tool.link"] = "🔗 Odkaz...",
            ["tool.emoji"] = "😊 Emoji", ["tool.snapshot"] = "📷 Výstřižek", ["tool.todo"] = "☑ Úkoly", ["tool.stopwatch"] = "⏱ Stopky",
            ["tool.add_page_short"] = "+ Stránka", ["tool.add_section_short"] = "+ Oddíl", ["tool.add_notebook_short"] = "+ Blok",
            ["tool.undo"] = "↶ Zpět", ["tool.redo"] = "↷ Znovu", ["tool.type_text"] = "T Psát text", ["tool.pen"] = "✎ Pero",
            ["tool.add_page"] = "+ Přidat stránku", ["tool.import"] = "Importovat...", ["tool.export"] = "Exportovat...",
            ["tool.full_page"] = "⤢ Celá stránka", ["tool.toggle_panes"] = "☰ Panely", ["tool.layout"] = "⊞ Rozvržení ⌄",
            ["tool.format_bg"] = "Pozadí ⌄", ["tool.zoom_in"] = "Přiblížit (+)", ["tool.zoom_out"] = "Oddálit (−)", ["tool.reset_view"] = "Reset (100%)",
            ["nav.open"] = "Otevřít", ["nav.new"] = "+ Nový", ["nav.new_section"] = "+  Nový oddíl", ["nav.settings"] = "Nastavení", ["nav.add_page"] = "Přidat stránku", ["nav.notebooks"] = "☰ Bloky",
            ["ctx.new_section"] = "Nový oddíl", ["ctx.change_color"] = "Změnit barvu...", ["ctx.show_explorer"] = "Zobrazit v Průzkumníku",
            ["ctx.export_notebook"] = "Exportovat blok...", ["ctx.rename_notebook"] = "Přejmenovat", ["ctx.remove_list"] = "Odebrat ze seznamu",
            ["ctx.delete_notebook"] = "Smazat soubor", ["ctx.new_page"] = "Nová stránka", ["ctx.export_section"] = "Exportovat oddíl...",
            ["ctx.rename_section"] = "Přejmenovat oddíl", ["ctx.delete_section"] = "Smazat oddíl", ["ctx.rename"] = "Přejmenovat",
            ["ctx.duplicate"] = "Duplikovat", ["ctx.copy"] = "Kopírovat", ["ctx.cut"] = "Vyjmout", ["ctx.paste"] = "Vložit",
            ["ctx.export_page"] = "Exportovat stránku...", ["ctx.delete_page"] = "Smazat stránku", ["ctx.make_subpage"] = "Vytvořit podstránku", ["ctx.promote_subpage"] = "Zvýšit úroveň",
            ["settings.title"] = "Nastavení", ["settings.subtitle"] = "Jazyk, motivy, pozadí, hledání, gesta a aktualizace.", ["settings.back"] = "← Zpět k poznámce",
            ["settings.language.title"] = "Jazyk", ["settings.language.subtitle"] = "Zvolte jazyk nabídek, nastavení a dat.",
            ["settings.language.label"] = "Jazyk rozhraní", ["settings.language.hint"] = "Použije se okamžitě bez restartu.",
            ["settings.appearance.title"] = "Vzhled", ["settings.appearance.subtitle"] = "Vyberte motiv.", ["settings.appearance.active"] = "✓ Aktivní",
            ["settings.layout.title"] = "Rozvržení", ["settings.layout.subtitle"] = "Umístěte oddíly a stránky nezávisle.",
            ["settings.layout.sections"] = "Bloky a Oddíly", ["settings.layout.pages"] = "Seznam stránek",
            ["settings.layout.left"] = "Vlevo", ["settings.layout.right"] = "Vpravo", ["settings.layout.top_tabs"] = "Karty nahoře",
            ["settings.bg.title"] = "Výchozí pozadí stránky", ["settings.bg.subtitle"] = "Používá se pro nové stránky.",
            ["settings.bg.paper_color"] = "Barva papíru", ["settings.bg.line_color"] = "Barva čar / mřížky",
            ["settings.bg.pattern"] = "Vzor a rozestup", ["settings.bg.custom"] = "Vlastní...", ["settings.bg.none"] = "Žádné",
            ["settings.bg.apply_current"] = "Použít na aktuální stránku", ["settings.bg.reset"] = "Obnovit čistě bílou",
            ["settings.search.title"] = "Hledání", ["settings.search.subtitle"] = "Rozpoznávání rukopisu při hledání.",
            ["settings.search.hw_title"] = "Hledat v rukopisu", ["settings.search.hw_desc"] = "Zahrnout ručně psané poznámky do výsledků.",
            ["settings.gestures.title"] = "Gesta pera", ["settings.gestures.subtitle"] = "Rychlé akce při kreslení.",
            ["settings.gestures.scratch_title"] = "Přeškrtnutím smazat", ["settings.gestures.scratch_desc"] = "Přeškrtněte tah perem pro jeho smazání.",
            ["settings.gestures.hold_title"] = "Podržením zarovnat tvar", ["settings.gestures.hold_desc"] = "Nakreslete tvar a podržte pro zarovnání.",
            ["settings.gestures.axis_title"] = "Oddělené posouvání X / Y", ["settings.gestures.axis_desc"] = "Uzamkne posouvání na vodorovné nebo svislé.",
            ["settings.about.title"] = "O aplikaci a Aktualizace", ["settings.about.subtitle"] = "Verze aplikace a aktualizace z GitHubu.",
            ["settings.about.installed_version"] = "Nainstalovaná verze", ["settings.about.installed_mode"] = "Nainstalováno", ["settings.about.portable_mode"] = "Přenosná",
            ["settings.about.installed_desc"] = "Nainstalováno instalátorem — automatické aktualizace.", ["settings.about.portable_desc"] = "Přenosný režim — stáhne nejnovější přenosný soubor.",
            ["settings.about.repo_label"] = "Repozitář GitHub", ["settings.about.check_updates"] = "Zkontrolovat aktualizace", ["settings.about.checking"] = "Kontroluji...",
            ["settings.about.auto_check_title"] = "Kontrolovat aktualizace při spuštění", ["settings.about.auto_check_desc"] = "Kontroluje na pozadí a vždy se zeptá před stažením.",
            ["widget.todo"] = "Seznam úkolů", ["widget.stopwatch"] = "Stopky", ["widget.start"] = "▶ Start", ["widget.pause"] = "⏸ Pauza",
            ["widget.round"] = "+ Kolo", ["widget.reset"] = "↺ Reset", ["widget.save"] = "💾 Uložit", ["widget.add_task"] = "+ Přidat úkol..."
        },

        ["zh-Hans"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "主页", ["tab.insert"] = "插入", ["tab.draw"] = "绘图", ["tab.view"] = "视图", ["tab.text"] = "文本",
            ["search.page"] = "页面", ["search.section"] = "分区", ["search.notebook"] = "笔记本",
            ["search.placeholder.page"] = "搜索页面（PDF、文本和手写）...",
            ["search.placeholder.section"] = "搜索当前分区...", ["search.placeholder.notebook"] = "搜索整个笔记本...",
            ["status.saved"] = "已保存", ["status.saving"] = "正在保存...", ["status.synced"] = "已同步",
            ["status.loading"] = "正在加载笔记本...", ["status.ready"] = "就绪", ["status.readonly"] = "只读（需要更新）",
            ["tool.select"] = "选择", ["tool.pan"] = "✋ 平移", ["tool.select_pdf_text"] = "I 选择PDF文本", ["tool.text"] = "T 文本",
            ["tool.focus_pdf"] = "聚焦PDF", ["tool.insert_pdf_quick"] = "+ 插入PDF", ["tool.insert_pdf"] = "📄 插入PDF",
            ["tool.text_note"] = "T 文本框", ["tool.image"] = "🖼 图片...", ["tool.equation"] = "∑ 公式", ["tool.link"] = "🔗 链接...",
            ["tool.emoji"] = "😊 表情", ["tool.snapshot"] = "📷 截图", ["tool.todo"] = "☑ 待办清单", ["tool.stopwatch"] = "⏱ 秒表",
            ["tool.add_page_short"] = "+ 页面", ["tool.add_section_short"] = "+ 分区", ["tool.add_notebook_short"] = "+ 笔记本",
            ["tool.undo"] = "↶ 撤销", ["tool.redo"] = "↷ 重做", ["tool.type_text"] = "T 输入文本", ["tool.pen"] = "✎ 钢笔",
            ["tool.add_page"] = "+ 添加页面", ["tool.import"] = "导入...", ["tool.export"] = "导出...",
            ["tool.full_page"] = "⤢ 全页视图", ["tool.toggle_panes"] = "☰ 切换导航栏", ["tool.layout"] = "⊞ 布局 ⌄",
            ["tool.format_bg"] = "页面背景 ⌄", ["tool.zoom_in"] = "放大 (+)", ["tool.zoom_out"] = "缩小 (−)", ["tool.reset_view"] = "重置视图 (100%)",
            ["nav.open"] = "打开", ["nav.new"] = "+ 新建", ["nav.new_section"] = "+  新建分区", ["nav.settings"] = "设置", ["nav.add_page"] = "添加页面", ["nav.notebooks"] = "☰ 笔记本",
            ["ctx.new_section"] = "新建分区", ["ctx.change_color"] = "更改颜色...", ["ctx.show_explorer"] = "在资源管理器中显示",
            ["ctx.export_notebook"] = "导出笔记本...", ["ctx.rename_notebook"] = "重命名笔记本", ["ctx.remove_list"] = "从列表中移除",
            ["ctx.delete_notebook"] = "删除笔记本文件", ["ctx.new_page"] = "新建页面", ["ctx.export_section"] = "导出分区...",
            ["ctx.rename_section"] = "重命名分区", ["ctx.delete_section"] = "删除分区", ["ctx.rename"] = "重命名",
            ["ctx.duplicate"] = "复制副本", ["ctx.copy"] = "复制", ["ctx.cut"] = "剪切", ["ctx.paste"] = "粘贴",
            ["ctx.export_page"] = "导出页面...", ["ctx.delete_page"] = "删除页面", ["ctx.make_subpage"] = "设为子页面", ["ctx.promote_subpage"] = "升级为父页面",
            ["settings.title"] = "设置", ["settings.subtitle"] = "语言、主题、页面默认设置、搜索、手势与更新。", ["settings.back"] = "← 返回笔记",
            ["settings.language.title"] = "语言", ["settings.language.subtitle"] = "选择菜单、设置和日期的显示语言。",
            ["settings.language.label"] = "界面语言", ["settings.language.hint"] = "立即生效，无需重启。",
            ["settings.appearance.title"] = "外观", ["settings.appearance.subtitle"] = "选择一个主题。", ["settings.appearance.active"] = "✓ 当前",
            ["settings.layout.title"] = "布局", ["settings.layout.subtitle"] = "自由排列分区栏和页面栏的位置。",
            ["settings.layout.sections"] = "笔记本与分区", ["settings.layout.pages"] = "页面列表",
            ["settings.layout.left"] = "左侧", ["settings.layout.right"] = "右侧", ["settings.layout.top_tabs"] = "顶部标签",
            ["settings.bg.title"] = "默认页面背景", ["settings.bg.subtitle"] = "用于新建页面。",
            ["settings.bg.paper_color"] = "默认纸张颜色", ["settings.bg.line_color"] = "默认线条/网格颜色",
            ["settings.bg.pattern"] = "默认样式与间距", ["settings.bg.custom"] = "自定义...", ["settings.bg.none"] = "空白",
            ["settings.bg.apply_current"] = "应用到当前页面", ["settings.bg.reset"] = "恢复为纯白默认",
            ["settings.search.title"] = "搜索", ["settings.search.subtitle"] = "搜索中的手写识别。",
            ["settings.search.hw_title"] = "搜索手写内容", ["settings.search.hw_desc"] = "在搜索结果中包含手写笔记。",
            ["settings.gestures.title"] = "触控笔手势", ["settings.gestures.subtitle"] = "书写时的快捷操作。",
            ["settings.gestures.scratch_title"] = "涂抹擦除", ["settings.gestures.scratch_desc"] = "用笔在墨迹上来回涂划即可擦除。",
            ["settings.gestures.hold_title"] = "长按吸附图形", ["settings.gestures.hold_desc"] = "画完图形后停顿片刻即可自动规整。",
            ["settings.gestures.axis_title"] = "分离 X / Y 滚动", ["settings.gestures.axis_desc"] = "平移时锁定水平或垂直方向。",
            ["settings.about.title"] = "关于与更新", ["settings.about.subtitle"] = "应用版本与 GitHub 自动更新检查。",
            ["settings.about.installed_version"] = "已安装版本", ["settings.about.installed_mode"] = "安装版", ["settings.about.portable_mode"] = "便携版",
            ["settings.about.installed_desc"] = "通过安装程序安装 — 更新将自动覆盖升级。", ["settings.about.portable_desc"] = "便携模式 — 更新将下载最新便携可执行文件。",
            ["settings.about.repo_label"] = "GitHub 仓库", ["settings.about.check_updates"] = "检查更新", ["settings.about.checking"] = "检查中...",
            ["settings.about.auto_check_title"] = "启动时检查 GitHub 更新", ["settings.about.auto_check_desc"] = "启动后在后台检查，下载前始终先询问您。",
            ["widget.todo"] = "待办清单", ["widget.stopwatch"] = "秒表", ["widget.start"] = "▶ 开始", ["widget.pause"] = "⏸ 暂停",
            ["widget.round"] = "+ 计次", ["widget.reset"] = "↺ 重置", ["widget.save"] = "💾 保存", ["widget.add_task"] = "+ 添加任务..."
        },

        ["ja"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "ホーム", ["tab.insert"] = "挿入", ["tab.draw"] = "描画", ["tab.view"] = "表示", ["tab.text"] = "テキスト",
            ["search.page"] = "ページ", ["search.section"] = "セクション", ["search.notebook"] = "ノート",
            ["search.placeholder.page"] = "ページ内を検索 (PDF・テキスト・手書き)...",
            ["search.placeholder.section"] = "セクション内を検索...", ["search.placeholder.notebook"] = "ノート全体を検索...",
            ["status.saved"] = "保存済み", ["status.saving"] = "保存中...", ["status.synced"] = "同期済み",
            ["status.loading"] = "読み込み中...", ["status.ready"] = "準備完了", ["status.readonly"] = "読み取り専用 (更新が必要)",
            ["tool.select"] = "選択", ["tool.pan"] = "✋ 移動", ["tool.select_pdf_text"] = "I PDFテキスト", ["tool.text"] = "T テキスト",
            ["tool.focus_pdf"] = "PDFに合わせる", ["tool.insert_pdf_quick"] = "+ PDF挿入", ["tool.insert_pdf"] = "📄 PDFを挿入",
            ["tool.text_note"] = "T テキストノート", ["tool.image"] = "🖼 画像...", ["tool.equation"] = "∑ 数式", ["tool.link"] = "🔗 リンク...",
            ["tool.emoji"] = "😊 絵文字", ["tool.snapshot"] = "📷 スナップショット", ["tool.todo"] = "☑ To-Do リスト", ["tool.stopwatch"] = "⏱ ストップウォッチ",
            ["tool.add_page_short"] = "+ ページ", ["tool.add_section_short"] = "+ セクション", ["tool.add_notebook_short"] = "+ ノート",
            ["tool.undo"] = "↶ 元に戻す", ["tool.redo"] = "↷ やり直し", ["tool.type_text"] = "T テキスト入力", ["tool.pen"] = "✎ ペン",
            ["tool.add_page"] = "+ ページを追加", ["tool.import"] = "インポート...", ["tool.export"] = "エクスポート...",
            ["tool.full_page"] = "⤢ 全画面ページ", ["tool.toggle_panes"] = "☰ サイドバー切替", ["tool.layout"] = "⊞ レイアウト ⌄",
            ["tool.format_bg"] = "背景書式 ⌄", ["tool.zoom_in"] = "拡大 (+)", ["tool.zoom_out"] = "縮小 (−)", ["tool.reset_view"] = "100%に戻す",
            ["nav.open"] = "開く", ["nav.new"] = "+ 新規", ["nav.new_section"] = "+  新しいセクション", ["nav.settings"] = "設定", ["nav.add_page"] = "ページを追加", ["nav.notebooks"] = "☰ ノートブック",
            ["ctx.new_section"] = "新しいセクション", ["ctx.change_color"] = "色を変更...", ["ctx.show_explorer"] = "エクスプローラーで表示",
            ["ctx.export_notebook"] = "ノートをエクスポート...", ["ctx.rename_notebook"] = "名前を変更", ["ctx.remove_list"] = "一覧から削除",
            ["ctx.delete_notebook"] = "ファイルを削除", ["ctx.new_page"] = "新しいページ", ["ctx.export_section"] = "セクションをエクスポート...",
            ["ctx.rename_section"] = "セクション名を変更", ["ctx.delete_section"] = "セクションを削除", ["ctx.rename"] = "名前を変更",
            ["ctx.duplicate"] = "複製", ["ctx.copy"] = "コピー", ["ctx.cut"] = "切り取り", ["ctx.paste"] = "貼り付け",
            ["ctx.export_page"] = "ページをエクスポート...", ["ctx.delete_page"] = "ページを削除", ["ctx.make_subpage"] = "サブページにする", ["ctx.promote_subpage"] = "階層を上げる",
            ["settings.title"] = "設定", ["settings.subtitle"] = "言語、テーマ、ページ既定値、検索、ジェスチャー、更新。", ["settings.back"] = "← ノートに戻る",
            ["settings.language.title"] = "言語", ["settings.language.subtitle"] = "メニュー、設定、日付の表示言語を選択します。",
            ["settings.language.label"] = "表示言語", ["settings.language.hint"] = "再起動なしですぐに適用されます。",
            ["settings.appearance.title"] = "外観", ["settings.appearance.subtitle"] = "テーマを選択します。", ["settings.appearance.active"] = "✓ 使用中",
            ["settings.layout.title"] = "レイアウト", ["settings.layout.subtitle"] = "セクションとページの配置を個別に設定します。",
            ["settings.layout.sections"] = "ノートブックとセクション", ["settings.layout.pages"] = "ページ一覧",
            ["settings.layout.left"] = "左", ["settings.layout.right"] = "右", ["settings.layout.top_tabs"] = "上部タブ",
            ["settings.bg.title"] = "既定のページ背景", ["settings.bg.subtitle"] = "新しいページに適用されます。",
            ["settings.bg.paper_color"] = "既定の用紙色", ["settings.bg.line_color"] = "既定の罫線・方眼色",
            ["settings.bg.pattern"] = "既定のパターンと間隔", ["settings.bg.custom"] = "カスタム...", ["settings.bg.none"] = "なし",
            ["settings.bg.apply_current"] = "現在のページに適用", ["settings.bg.reset"] = "白紙にリセット",
            ["settings.search.title"] = "検索", ["settings.search.subtitle"] = "検索での手書き認識。",
            ["settings.search.hw_title"] = "手書き文字を検索", ["settings.search.hw_desc"] = "手書きノートを検索結果に含めます。",
            ["settings.gestures.title"] = "ペンジェスチャー", ["settings.gestures.subtitle"] = "描画中のクイック操作。",
            ["settings.gestures.scratch_title"] = "塗りつぶして消去", ["settings.gestures.scratch_desc"] = "インクの上をペンで塗りつぶして消去します。",
            ["settings.gestures.hold_title"] = "長押しで図形を補正", ["settings.gestures.hold_desc"] = "図形を描いて少し止めるときれいに整形されます。",
            ["settings.gestures.axis_title"] = "X / Y 軸スクロール分離", ["settings.gestures.axis_desc"] = "パン操作を水平または垂直に固定します。",
            ["settings.about.title"] = "情報と更新", ["settings.about.subtitle"] = "バージョン情報と GitHub 自動更新チェック。",
            ["settings.about.installed_version"] = "現在のバージョン", ["settings.about.installed_mode"] = "インストール版", ["settings.about.portable_mode"] = "ポータブル版",
            ["settings.about.installed_desc"] = "インストーラー版 — 自動で上書き更新されます。", ["settings.about.portable_desc"] = "ポータブル版 — 最新の実行ファイルをダウンロードします。",
            ["settings.about.repo_label"] = "GitHub リポジトリ", ["settings.about.check_updates"] = "更新を確認", ["settings.about.checking"] = "確認中...",
            ["settings.about.auto_check_title"] = "起動時に更新を確認", ["settings.about.auto_check_desc"] = "起動後にバックグラウンドで確認し、ダウンロード前に確認します。",
            ["widget.todo"] = "To-Do リスト", ["widget.stopwatch"] = "ストップウォッチ", ["widget.start"] = "▶ 開始", ["widget.pause"] = "⏸ 一時停止",
            ["widget.round"] = "+ ラップ", ["widget.reset"] = "↺ リセット", ["widget.save"] = "💾 保存", ["widget.add_task"] = "+ タスクを追加..."
        },

        ["ko"] = new(StringComparer.Ordinal)
        {
            ["tab.home"] = "홈", ["tab.insert"] = "삽입", ["tab.draw"] = "그리기", ["tab.view"] = "보기", ["tab.text"] = "텍스트",
            ["search.page"] = "페이지", ["search.section"] = "섹션", ["search.notebook"] = "노트북",
            ["search.placeholder.page"] = "페이지 검색 (PDF, 텍스트, 필기)...",
            ["search.placeholder.section"] = "섹션 검색...", ["search.placeholder.notebook"] = "노트북 전체 검색...",
            ["status.saved"] = "저장됨", ["status.saving"] = "저장 중...", ["status.synced"] = "동기화됨",
            ["status.loading"] = "불러오는 중...", ["status.ready"] = "준비됨", ["status.readonly"] = "읽기 전용 (업데이트 필요)",
            ["tool.select"] = "선택", ["tool.pan"] = "✋ 이동", ["tool.select_pdf_text"] = "I PDF 텍스트", ["tool.text"] = "T 텍스트",
            ["tool.focus_pdf"] = "PDF 맞추기", ["tool.insert_pdf_quick"] = "+ PDF 삽입", ["tool.insert_pdf"] = "📄 PDF 삽입",
            ["tool.text_note"] = "T 텍스트 메모", ["tool.image"] = "🖼 이미지...", ["tool.equation"] = "∑ 수식", ["tool.link"] = "🔗 링크...",
            ["tool.emoji"] = "😊 이모지", ["tool.snapshot"] = "📷 캡처", ["tool.todo"] = "☑ 할 일 목록", ["tool.stopwatch"] = "⏱ 스톱워치",
            ["tool.add_page_short"] = "+ 페이지", ["tool.add_section_short"] = "+ 섹션", ["tool.add_notebook_short"] = "+ 노트북",
            ["tool.undo"] = "↶ 실행 취소", ["tool.redo"] = "↷ 다시 실행", ["tool.type_text"] = "T 텍스트 입력", ["tool.pen"] = "✎ 펜",
            ["tool.add_page"] = "+ 페이지 추가", ["tool.import"] = "가져오기...", ["tool.export"] = "내보내기...",
            ["tool.full_page"] = "⤢ 전체 페이지", ["tool.toggle_panes"] = "☰ 탐색 창 전환", ["tool.layout"] = "⊞ 레이아웃 ⌄",
            ["tool.format_bg"] = "배경 서식 ⌄", ["tool.zoom_in"] = "확대 (+)", ["tool.zoom_out"] = "축소 (−)", ["tool.reset_view"] = "100% 보기",
            ["nav.open"] = "열기", ["nav.new"] = "+ 새로 만들기", ["nav.new_section"] = "+  새 섹션", ["nav.settings"] = "설정", ["nav.add_page"] = "페이지 추가", ["nav.notebooks"] = "☰ 노트북",
            ["ctx.new_section"] = "새 섹션", ["ctx.change_color"] = "색상 변경...", ["ctx.show_explorer"] = "탐색기에서 보기",
            ["ctx.export_notebook"] = "노트북 내보내기...", ["ctx.rename_notebook"] = "이름 바꾸기", ["ctx.remove_list"] = "목록에서 제거",
            ["ctx.delete_notebook"] = "파일 삭제", ["ctx.new_page"] = "새 페이지", ["ctx.export_section"] = "섹션 내보내기...",
            ["ctx.rename_section"] = "섹션 이름 바꾸기", ["ctx.delete_section"] = "섹션 삭제", ["ctx.rename"] = "이름 바꾸기",
            ["ctx.duplicate"] = "복제", ["ctx.copy"] = "복사", ["ctx.cut"] = "잘라내기", ["ctx.paste"] = "붙여넣기",
            ["ctx.export_page"] = "페이지 내보내기...", ["ctx.delete_page"] = "페이지 삭제", ["ctx.make_subpage"] = "하위 페이지로 만들기", ["ctx.promote_subpage"] = "수준 올리기",
            ["settings.title"] = "설정", ["settings.subtitle"] = "언어, 테마, 기본 배경, 검색, 제스처 및 업데이트.", ["settings.back"] = "← 노트로 돌아가기",
            ["settings.language.title"] = "언어", ["settings.language.subtitle"] = "메뉴, 설정 및 날짜의 표시 언어를 선택합니다.",
            ["settings.language.label"] = "표시 언어", ["settings.language.hint"] = "재시작 없이 즉시 적용됩니다.",
            ["settings.appearance.title"] = "모양", ["settings.appearance.subtitle"] = "테마를 선택하세요.", ["settings.appearance.active"] = "✓ 사용 중",
            ["settings.layout.title"] = "레이아웃", ["settings.layout.subtitle"] = "섹션과 페이지 목록 위치를 개별적으로 배치합니다.",
            ["settings.layout.sections"] = "노트북 및 섹션", ["settings.layout.pages"] = "페이지 목록",
            ["settings.layout.left"] = "왼쪽", ["settings.layout.right"] = "오른쪽", ["settings.layout.top_tabs"] = "상단 탭",
            ["settings.bg.title"] = "기본 페이지 배경", ["settings.bg.subtitle"] = "새 페이지에 적용됩니다.",
            ["settings.bg.paper_color"] = "기본 용지 색상", ["settings.bg.line_color"] = "기본 줄 / 격자 색상",
            ["settings.bg.pattern"] = "기본 패턴 및 간격", ["settings.bg.custom"] = "사용자 지정...", ["settings.bg.none"] = "없음",
            ["settings.bg.apply_current"] = "현재 페이지에 적용", ["settings.bg.reset"] = "순백색으로 초기화",
            ["settings.search.title"] = "검색", ["settings.search.subtitle"] = "검색 시 필기 인식.",
            ["settings.search.hw_title"] = "필기 내용 검색", ["settings.search.hw_desc"] = "검색 결과에 손글씨 메모를 포함합니다.",
            ["settings.gestures.title"] = "펜 제스처", ["settings.gestures.subtitle"] = "그리기 중 빠른 펜 동작.",
            ["settings.gestures.scratch_title"] = "문질러서 지우기", ["settings.gestures.scratch_desc"] = "펜으로 잉크 위를 문질러 지웁니다.",
            ["settings.gestures.hold_title"] = "길게 눌러 도형 맞추기", ["settings.gestures.hold_desc"] = "도형을 그리고 잠시 멈추면 깔끔하게 정리됩니다.",
            ["settings.gestures.axis_title"] = "X / Y 축 스크롤 분리", ["settings.gestures.axis_desc"] = "이동 시 가로 또는 세로 방향으로 고정합니다.",
            ["settings.about.title"] = "정보 및 업데이트", ["settings.about.subtitle"] = "앱 버전 및 GitHub 자동 업데이트 확인.",
            ["settings.about.installed_version"] = "설치된 버전", ["settings.about.installed_mode"] = "설치 버전", ["settings.about.portable_mode"] = "포터블",
            ["settings.about.installed_desc"] = "Windows 설치 프로그램으로 설치됨 — 자동으로 업데이트됩니다.", ["settings.about.portable_desc"] = "포터블 모드 — 최신 포터블 실행 파일을 다운로드합니다.",
            ["settings.about.repo_label"] = "GitHub 저장소", ["settings.about.check_updates"] = "업데이트 확인", ["settings.about.checking"] = "확인 중...",
            ["settings.about.auto_check_title"] = "시작 시 업데이트 확인", ["settings.about.auto_check_desc"] = "시작 후 백그라운드에서 확인하며 다운로드 전 항상 물어봅니다.",
            ["widget.todo"] = "할 일 목록", ["widget.stopwatch"] = "스톱워치", ["widget.start"] = "▶ 시작", ["widget.pause"] = "⏸ 일시정지",
            ["widget.round"] = "+ 랩", ["widget.reset"] = "↺ 초기화", ["widget.save"] = "💾 저장", ["widget.add_task"] = "+ 할 일 추가..."
        }
    };
}
